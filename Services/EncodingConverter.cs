using System.IO;
using System.Text;
using Encodex.Models;
using Encodex.Resources;

namespace Encodex.Services;

public class ConversionProgress
{
    public int Processed { get; init; }
    public int Total { get; init; }
    public string CurrentFile { get; init; } = "";
}

public class ConversionSummary
{
    public int Success { get; init; }
    public int Skipped { get; init; }
    public int Failed { get; init; }
    public int Copied { get; init; }
    public string OutputPath { get; init; } = "";

    /// <summary>Set when converting in place: where the originals were backed up.</summary>
    public string? BackupDirectory { get; init; }
}

/// <summary>Per-file outcome of copying unmatched files, for the detailed report.</summary>
public class UnmatchedCopyResult
{
    /// <summary>Relative paths of files copied successfully.</summary>
    public List<string> CopiedFiles { get; } = new();

    /// <summary>Relative paths of files that could not be copied.</summary>
    public List<string> FailedFiles { get; } = new();

    public int Copied => CopiedFiles.Count;
    public int Failed => FailedFiles.Count;
}

public class EncodingConverter
{
    private const int BufferSize = 64 * 1024;

    /// <summary>Extension of the scratch file a conversion is written to before it
    /// replaces its target.</summary>
    private const string TempExtension = ".tmp";

    /// <summary>Extension of the backup ReplaceFile parks the target under for the
    /// duration of a swap. Passing a backup name is what makes a failed swap
    /// recoverable: with a null backup ReplaceFile's ERROR_UNABLE_TO_MOVE_REPLACEMENT
    /// destroys the target and leaves only the scratch file behind.</summary>
    internal const string BackupExtension = ".encx-bak";

    /// <summary>Length of the random infix that keeps scratch file names unique.</summary>
    private const int ScratchIdLength = 8;

    /// <summary>Cap on concurrent file conversions: disk-bound work does not scale
    /// past a handful of parallel streams. Scanning, backing up and copying unmatched
    /// files reuse the same cap so every phase behaves the same on the same disk.</summary>
    internal const int MaxConcurrency = 8;

    /// <summary>Outcome of converting one file, used to aggregate summary counters.</summary>
    private enum ConvertOutcome
    {
        Success,
        Skipped,
        Copied,
        Failed
    }

    /// <param name="onBackupCreated">Invoked with the backup folder right after it is
    /// created, before any file is copied. A cancellation can abort the pass before
    /// it returns a summary, so the caller needs the path early to keep the report's
    /// "delete backup" action usable for a partially written folder.</param>
    public async Task<ConversionSummary> ConvertAsync(
        List<FileConversionItem> items,
        string sourceDirectory,
        string outputDirectory,
        Encoding targetEncoding,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool overwriteInPlace = false,
        int progressOffset = 0,
        Action<string>? onBackupCreated = null)
    {
        var selected = items.Where(i => i.IsSelected).ToList();

        // Every round starts from a clean slate: a previous round's outcome (Failed,
        // Skipped, ...) describes an earlier run, not this file's suitability. Without
        // this reset a file that failed once would be silently excluded forever, and
        // the binary marker had to be smuggled into Status to survive.
        foreach (var item in selected)
        {
            item.Status = ConversionStatus.Pending;
            item.StatusMessage = null;
        }

        // In-place mode: back up every file that may be rewritten before touching any
        // of them, so a partial failure never leaves the originals unrecoverable.
        string? backupDirectory = null;
        var backupFailed = new HashSet<FileConversionItem>();
        if (overwriteInPlace)
        {
            var backup = await BackupFilesAsync(
                selected, sourceDirectory, progress, cancellationToken, onBackupCreated);
            backupDirectory = backup.Directory;
            backupFailed = backup.Failed;
        }

        // Files whose backup failed must never be rewritten in place (the backup is
        // the only recovery path), so they are excluded from the conversion pass.
        // The exclusion is driven by this round's backup outcome, not by Status.
        var convertList = overwriteInPlace
            ? selected.Where(i => !backupFailed.Contains(i)).ToList()
            : selected;

        // Backup failures are failures of this round: their files were not rewritten
        // and their recovery copy is missing. They are excluded from convertList and
        // never touch the conversion counters, so the count must start with them —
        // otherwise the CLI would exit 0 ("success") after a real backup failure.
        int success = 0, skipped = 0, failed = backupFailed.Count, copied = 0, processed = 0;
        using var semaphore = new SemaphoreSlim(Math.Max(1, Math.Min(Environment.ProcessorCount, MaxConcurrency)));
        var tasks = new List<Task>(convertList.Count);

        // Each file is independent (distinct source and output), so files convert in
        // parallel under a concurrency cap. Counter updates are atomic via Interlocked;
        // progress is aggregated as files complete.
        foreach (var item in convertList)
        {
            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    var outcome = await ConvertOneAsync(
                        item, sourceDirectory, outputDirectory, targetEncoding,
                        overwriteInPlace, cancellationToken);
                    switch (outcome)
                    {
                        case ConvertOutcome.Success: Interlocked.Increment(ref success); break;
                        case ConvertOutcome.Skipped: Interlocked.Increment(ref skipped); break;
                        case ConvertOutcome.Copied: Interlocked.Increment(ref copied); break;
                        case ConvertOutcome.Failed: Interlocked.Increment(ref failed); break;
                    }
                }
                finally
                {
                    semaphore.Release();
                }

                var done = Interlocked.Increment(ref processed);
                progress?.Report(new ConversionProgress
                {
                    Processed = progressOffset + done,
                    Total = progressOffset + convertList.Count,
                    CurrentFile = item.RelativePath
                });
            }, cancellationToken));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // TaskCanceledException (canceled tasks) derives from OperationCanceledException;
            // individual files never throw other exceptions (all handled in ConvertOneAsync).
            throw;
        }

        // No terminal report here: the per-file reports already reach
        // progressOffset + convertList.Count, and this method does not know the
        // caller's global maximum (backup phase + unmatched copies). The caller
        // snaps the bar to full once every phase has finished.

        return new ConversionSummary
        {
            Success = success,
            Skipped = skipped,
            Failed = failed,
            Copied = copied,
            OutputPath = overwriteInPlace ? sourceDirectory : outputDirectory,
            BackupDirectory = backupDirectory
        };
    }

    /// <summary>Copies every selected source file that may be rewritten into a fresh
    /// temp backup folder, preserving the relative directory structure. Per-file
    /// failures (locked, unreadable) mark the item Failed for the report and return
    /// the item in the failed set, so the caller can exclude it from the in-place
    /// rewrite instead of aborting the whole backup pass. Only binary items that do
    /// not have a manually corrected encoding are skipped — anything ConvertOneAsync
    /// could rewrite MUST be backed up first (a file misclassified as binary at scan
    /// time and manually given an encoding by the user is one such file).
    /// Progress covers the backup phase (offset 0); the conversion phase continues
    /// from ConvertAsync's progressOffset. Files are copied concurrently: the pass is
    /// disk-bound and a serial walk dominates the total time on large trees.</summary>
    private static async Task<(string Directory, HashSet<FileConversionItem> Failed)> BackupFilesAsync(
        List<FileConversionItem> items,
        string sourceDirectory,
        IProgress<ConversionProgress>? progress,
        CancellationToken cancellationToken,
        Action<string>? onBackupCreated)
    {
        // The timestamp is only second-precise: two conversions started within the
        // same second must not share (and overwrite) one backup folder.
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backupDirectory = Path.Combine(Path.GetTempPath(), $"Encodex-backup-{stamp}");
        for (int suffix = 2; Directory.Exists(backupDirectory); suffix++)
            backupDirectory = Path.Combine(Path.GetTempPath(), $"Encodex-backup-{stamp}-{suffix}");
        Directory.CreateDirectory(backupDirectory);
        // Report the folder before a single copy runs: cancellation may abort the
        // pass entirely, and the caller must still be able to delete what was made.
        onBackupCreated?.Invoke(backupDirectory);

        int processed = 0;
        // FileConversionItem has reference equality, so a plain set is enough; the
        // lock only serializes writes from the concurrent backup workers.
        var failed = new HashSet<FileConversionItem>();
        using var semaphore = new SemaphoreSlim(MaxConcurrency);
        var tasks = new List<Task>(items.Count);

        foreach (var item in items)
        {
            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Pure binary items (no corrected encoding) are never rewritten
                    // in place, so copying them would be wasted IO. Everything else
                    // is backed up, matching ConvertOneAsync's rewrite condition.
                    if (!IsSkippedBinary(item))
                    {
                        var sourcePath = Path.Combine(sourceDirectory, item.RelativePath);
                        var backupPath = Path.Combine(backupDirectory, item.RelativePath);
                        try
                        {
                            // Concurrent CreateDirectory calls on the same path are idempotent.
                            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                            await CopyFileAsync(sourcePath, backupPath, cancellationToken);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // Kept for the report; the caller drops the item from the
                            // rewrite pass because its recovery copy is missing.
                            item.Status = ConversionStatus.Failed;
                            item.StatusMessage = Res.Conv_BackupFailed;
                            lock (failed)
                                failed.Add(item);
                        }
                    }

                    var done = Interlocked.Increment(ref processed);
                    progress?.Report(new ConversionProgress
                    {
                        Processed = done,
                        Total = items.Count,
                        CurrentFile = item.RelativePath
                    });
                }
                finally
                {
                    semaphore.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks);
        return (backupDirectory, failed);
    }

    private static async Task<ConvertOutcome> ConvertOneAsync(
        FileConversionItem item,
        string sourceDirectory,
        string outputDirectory,
        Encoding targetEncoding,
        bool overwriteInPlace,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sourcePath = Path.Combine(sourceDirectory, item.RelativePath);
        var outputPath = overwriteInPlace
            ? sourcePath
            : Path.Combine(outputDirectory, item.RelativePath);

        // Ensure the destination folder exists up front: every branch below
        // (copy-as-is, skip, convert, failure fallback) writes into it.
        if (!overwriteInPlace)
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        string? tempPath = null;
        bool outputIsAsciiOnly = false;
        // Set when a failed swap left the destination missing: the scratch file then
        // holds the only surviving copy of the content and must not be cleaned up.
        var keepTemp = false;
        try
        {
            var sourceEncoding = GetStrictEncodingFromName(item.DetectedEncoding);
            if (sourceEncoding == null)
            {
                // Binary files are copied as-is into a separate output tree so that
                // tree stays complete; skipping the copy would silently drop them.
                // They are reported as Skipped because no encoding rewrite happened.
                if (item.IsBinary)
                {
                    if (!overwriteInPlace)
                        CopyFile(sourcePath, outputPath);
                    item.Status = ConversionStatus.Skipped;
                    item.StatusMessage = Res.VM_Binary;
                    return ConvertOutcome.Skipped;
                }

                // Empty files carry no encoding bytes: copying them is exact in any
                // encoding and must not fail a batch.
                if (new FileInfo(sourcePath).Length == 0)
                {
                    if (!overwriteInPlace)
                        CopyFile(sourcePath, outputPath);
                    item.Status = ConversionStatus.Skipped;
                    item.StatusMessage = Res.Conv_EmptyFile;
                    return ConvertOutcome.Skipped;
                }

                // Non-empty text file whose encoding is unknown: NEVER copy raw
                // legacy bytes into a tree the user expects to be target-encoded,
                // and NEVER report it as an ordinary copy. Report it as Failed so
                // the GUI shows it under failures and the CLI exits non-zero; the
                // source file itself stays untouched (user can fix the encoding in
                // the file list and re-run).
                item.Status = ConversionStatus.Failed;
                item.StatusMessage = Res.Conv_UnknownCopy;
                return ConvertOutcome.Failed;
            }

            var target = GetStrictEncoding(targetEncoding);
            var targetPreamble = targetEncoding.GetPreamble();
            var targetHasBom = targetPreamble.Length > 0;

            // Single open per file: the head bytes answer the BOM question and the
            // same handle then feeds either the straight copy or the conversion.
            // (Previously the BOM check opened the file a second time.)
            // The handle must be released before the temp file can replace the
            // source — in-place mode rewrites the very same path.
            FileStream? sourceStream = null;
            try
            {
                sourceStream = new FileStream(
                    sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufferSize, useAsync: true);
                int bomByteLength = await ReadBomLengthAsync(sourceStream, cancellationToken);
                bool sourceHasBom = bomByteLength > 0;
                sourceStream.Seek(0, SeekOrigin.Begin);

                // Same code page and same BOM intent: copying is exactly what a
                // conversion would produce, so skip the decode/re-encode round-trip —
                // but only after verifying the ENTIRE source really decodes strictly
                // in that encoding. Without verification a file mislabeled "utf-8"
                // that still holds GBK bytes would be copied and called "same encoding".
                if (sourceEncoding.CodePage == target.CodePage && sourceHasBom == targetHasBom)
                {
                    sourceStream.Seek(bomByteLength, SeekOrigin.Begin);
                    bool decodable = await IsStreamDecodableAsync(
                        sourceStream, sourceEncoding, cancellationToken);
                    if (decodable)
                    {
                        sourceStream.Seek(0, SeekOrigin.Begin);
                        if (!overwriteInPlace)
                        {
                            await CopyStreamAsync(sourceStream, outputPath, cancellationToken);
                            PreserveTimestamps(sourcePath, outputPath);
                        }
                        item.Status = ConversionStatus.Skipped;
                        item.StatusMessage = Res.Conv_SameCopy;
                        return ConvertOutcome.Skipped;
                    }
                }

                // Strip the physical BOM bytes from the byte stream before decoding.
                // Decoding a BOM with a mismatched single-byte encoding (e.g. Latin-1
                // on EF BB BF) produces "ï»¿" text that strict decoding never catches.
                sourceStream.Seek(bomByteLength, SeekOrigin.Begin);

                // The source is gone once the temp file replaces it, so its timestamps
                // must be captured before the rewrite — reading them afterwards would
                // return the rewritten file's own (current) timestamps.
                var capturedTimestamps = overwriteInPlace ? TryCaptureTimestamps(sourcePath) : null;

                tempPath = MakeScratchPath(outputPath, TempExtension);
                outputIsAsciiOnly = await ConvertFileCoreAsync(
                    sourceStream, tempPath, sourceEncoding, target, targetPreamble, cancellationToken);

                sourceStream.Dispose();
                sourceStream = null;

                if (!TryReplaceFile(tempPath, outputPath, out var replaceError))
                {
                    // TryReplaceFile restores the original from its backup, so the
                    // destination normally still holds the pre-conversion bytes. Only
                    // when it does not is the scratch file worth keeping.
                    keepTemp = !File.Exists(outputPath);
                    item.Status = ConversionStatus.Failed;
                    item.StatusMessage = keepTemp
                        ? string.Format(Res.Conv_TempKept, tempPath)
                        : string.Format("{0}：{1}", Res.Conv_ReplaceFailed, replaceError!.Message);
                    return ConvertOutcome.Failed;
                }

                tempPath = null;
                if (capturedTimestamps is { } timestamps)
                    ApplyTimestamps(timestamps, outputPath);
                else
                    PreserveTimestamps(sourcePath, outputPath);
            }
            finally
            {
                sourceStream?.Dispose();
            }

            item.Status = ConversionStatus.Success;
            // A BOM-less UTF-8 file made only of ASCII characters is byte-for-byte
            // identical to an ASCII file. EncodingDetector intentionally reports
            // those bytes as "us-ascii" on the next scan, which otherwise looks like
            // the conversion failed. Explain it in the details/report column.
            if (outputIsAsciiOnly && !targetHasBom && target.CodePage == 65001)
                item.StatusMessage = Res.Conv_AsciiIsUtf8NoBom;
            return ConvertOutcome.Success;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DecoderFallbackException)
        {
            // Source bytes that cannot be decoded with the selected encoding.
            // Fail loudly and write nothing: emitting mojibake or silently dropping
            // unconverted legacy bytes into the output tree are both forbidden.
            item.Status = ConversionStatus.Failed;
            item.StatusMessage = Res.Conv_DecodeFailed;
            return ConvertOutcome.Failed;
        }
        catch (EncoderFallbackException)
        {
            // Characters the target encoding cannot represent (e.g. Chinese or °C
            // converting to ASCII): fail instead of writing '?' or raw source bytes.
            item.Status = ConversionStatus.Failed;
            item.StatusMessage = Res.Conv_EncodeFailed;
            return ConvertOutcome.Failed;
        }
        catch (Exception ex)
        {
            item.Status = ConversionStatus.Failed;
            item.StatusMessage = ex.Message;
            return ConvertOutcome.Failed;
        }
        finally
        {
            // Do not leave a half-written scratch file behind (cancellation, decode
            // failure, ...) — unless a failed swap left the destination missing, in
            // which case the scratch file is the only surviving copy of the content.
            if (tempPath != null && !keepTemp)
                TryDeleteQuietly(tempPath);
        }
    }

    public async Task<UnmatchedCopyResult> CopyUnmatchedFilesAsync(
        string sourceDirectory,
        string outputDirectory,
        List<string> unmatchedFiles,
        IProgress<ConversionProgress>? progress = null,
        int progressOffset = 0,
        CancellationToken cancellationToken = default)
    {
        var result = new UnmatchedCopyResult();
        if (unmatchedFiles.Count == 0)
            return result;

        // Unmatched files are typically the bulk of a tree's bytes (images, videos,
        // build artifacts), so they copy concurrently. Outcomes land in per-index
        // slots so the report keeps the input order without any locking.
        var relativePaths = new string[unmatchedFiles.Count];
        var copied = new bool[unmatchedFiles.Count];
        int processed = 0;
        using var semaphore = new SemaphoreSlim(MaxConcurrency);
        var tasks = new List<Task>(unmatchedFiles.Count);

        for (int i = 0; i < unmatchedFiles.Count; i++)
        {
            int index = i;
            var file = unmatchedFiles[index];
            relativePaths[index] = PathHelper.GetRelativePath(sourceDirectory, file);

            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        var outputPath = Path.Combine(outputDirectory, relativePaths[index]);
                        // Concurrent CreateDirectory calls on the same path are idempotent.
                        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                        await CopyFileAsync(file, outputPath, cancellationToken);
                        copied[index] = true;
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancellation is not a per-file failure: propagate it so the
                        // pass stops instead of reporting every remaining file as lost.
                        throw;
                    }
                    catch (Exception)
                    {
                        // One unreadable/locked file must not abort the whole copy pass.
                    }

                    var done = Interlocked.Increment(ref processed);
                    // Reported after the attempt so the last value is exactly
                    // offset + count and the bar never stalls one short.
                    progress?.Report(new ConversionProgress
                    {
                        Processed = progressOffset + done,
                        Total = progressOffset + unmatchedFiles.Count,
                        CurrentFile = file
                    });
                }
                finally
                {
                    semaphore.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks);

        for (int i = 0; i < unmatchedFiles.Count; i++)
        {
            if (copied[i])
                result.CopiedFiles.Add(relativePaths[i]);
            else
                result.FailedFiles.Add(relativePaths[i]);
        }

        return result;
    }

    /// <summary>
    /// Streaming decode → re-encode. Memory use stays constant regardless of file
    /// size. Strict exception fallbacks are used on both sides so that undecodable
    /// source bytes or unrepresentable characters surface as exceptions instead of
    /// silently becoming replacement characters (garbage output). Cancellation is
    /// checked per buffer because .NET Framework's StreamReader.ReadAsync has no
    /// token overload: without it a multi-megabyte file would ignore Cancel until
    /// the whole file was processed. Internal so the cancellation behavior can be
    /// tested without timing-dependent sleeps.
    /// </summary>
    internal static async Task ConvertFileAsync(
        Stream sourceStream,
        string tempPath,
        Encoding sourceEncoding,
        Encoding targetEncoding,
        byte[] targetPreamble,
        CancellationToken cancellationToken)
        => await ConvertFileCoreAsync(
            sourceStream, tempPath, sourceEncoding, targetEncoding, targetPreamble, cancellationToken);

    /// <summary>Runs the streaming decode/re-encode and returns true when the
    /// decoded text contained only ASCII characters (so a BOM-less UTF-8 target
    /// produced pure ASCII bytes).</summary>
    private static async Task<bool> ConvertFileCoreAsync(
        Stream sourceStream,
        string tempPath,
        Encoding sourceEncoding,
        Encoding targetEncoding,
        byte[] targetPreamble,
        CancellationToken cancellationToken)
    {
        // The caller owns the stream (it was opened once for both the BOM check and
        // this conversion), so it must be left open here.
        using var reader = new StreamReader(
            sourceStream,
            sourceEncoding,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: BufferSize,
            leaveOpen: true);

        // StreamReader does not consume the BOM when byte-order-mark detection is
        // disabled, so strip the U+FEFF character manually.
        if (reader.Peek() == '\uFEFF')
            reader.Read();

        using var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        // A cancel request that arrives while the head was being read must not let
        // even the preamble hit the scratch file.
        cancellationToken.ThrowIfCancellationRequested();
        if (targetPreamble.Length > 0)
            await output.WriteAsync(targetPreamble, 0, targetPreamble.Length, cancellationToken);

        // The preamble was written above only when the user asked for one. The strict
        // target instance preserves the original BOM flag, but the writer skips its
        // own preamble once the stream position is past zero; for BOM-less targets the
        // cloned encoding's preamble is empty either way, so nothing extra is emitted.
        using var writer = new StreamWriter(output, targetEncoding, BufferSize, leaveOpen: false);
        var buffer = new char[BufferSize];
        int charsRead;
        bool hasNonAscii = false;
        // StreamReader.ReadAsync has no CancellationToken overload on .NET Framework,
        // so the token is observed before each buffer is re-encoded: a large file
        // then aborts within one buffer instead of after the whole file.
        while ((charsRead = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Embedded NUL bytes in non-UTF-16/32 text usually mean the source was
            // misdetected (e.g. UTF-16 bytes fed to an ASCII-compatible decoder, or
            // binary data) — never emit NUL-poisoned "text" silently.
            if (!IsUtf16Or32(sourceEncoding) && ContainsNullChar(buffer, charsRead))
                throw new DecoderFallbackException();
            if (!hasNonAscii)
            {
                for (int i = 0; i < charsRead; i++)
                {
                    // U+0000 is numerically < 0x80, but Encodex's detector classifies
                    // NUL-containing output as UTF-16/32 or binary, never us-ascii.
                    if (buffer[i] == '\0' || buffer[i] > 0x7F)
                    {
                        hasNonAscii = true;
                        break;
                    }
                }
            }
            await writer.WriteAsync(buffer, 0, charsRead);
        }
        await writer.FlushAsync();
        return !hasNonAscii;
    }

    private static bool ContainsNullChar(char[] buffer, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (buffer[i] == '\0')
                return true;
        }
        return false;
    }

    private static bool IsUtf16Or32(Encoding encoding)
        => encoding.CodePage is 1200 or 1201 or 12000 or 12001;

    /// <summary>True for binary items that have not been given a concrete encoding
    /// by the user. Both the backup pass and ConvertOneAsync use this predicate so
    /// anything that can be rewritten in place is guaranteed to be backed up first.</summary>
    private static bool IsSkippedBinary(FileConversionItem item)
        => item.IsBinary && GetStrictEncodingFromName(item.DetectedEncoding) == null;

    /// <summary>Strictly decodes an entire stream (positioned at the first byte to
    /// decode) with no side effects, used to verify same-encoding skip copies. Also
    /// rejects embedded NUL characters for non-UTF-16/32 encodings.</summary>
    private static async Task<bool> IsStreamDecodableAsync(
        Stream stream, Encoding sourceEncoding, CancellationToken cancellationToken)
    {
        var decoder = sourceEncoding.GetDecoder();
        var byteBuffer = new byte[BufferSize];
        var charBuffer = new char[BufferSize + 4];
        bool checkNulls = !IsUtf16Or32(sourceEncoding);

        try
        {
            int read;
            while ((read = await stream.ReadAsync(byteBuffer, 0, byteBuffer.Length, cancellationToken)) > 0)
            {
                int written = decoder.GetChars(byteBuffer, 0, read, charBuffer, 0, flush: false);
                if (checkNulls && ContainsNullChar(charBuffer, written))
                    return false;
            }
            // flush: true surfaces a truncated trailing multibyte sequence at EOF.
            int tail = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuffer, 0, flush: true);
            return !checkNulls || !ContainsNullChar(charBuffer, tail);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>Folder name for an output directory; distinguishes BOM variants that
    /// share the same WebName (UTF-8 with/without BOM are both "utf-8"). Shared by the
    /// GUI and the CLI so both name their output folders identically.</summary>
    public static string GetEncodingFolderName(Encoding encoding)
        => encoding.GetPreamble().Length > 0 ? encoding.WebName + "-bom" : encoding.WebName;

    /// <summary>Reads the head of an already-open stream and returns the byte length
    /// of its physical BOM (0 when absent). The caller seeks the stream explicitly
    /// afterwards so the same handle serves skip-copy, validation and conversion.</summary>
    private static async Task<int> ReadBomLengthAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4];
        int read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken);
        return EncodingDetector.GetPhysicalBomLength(buffer, read);
    }

    /// <summary>Streams the source straight into the output without decoding, for the
    /// skip path; reuses the already-open handle so the file is only read once.</summary>
    private static async Task CopyStreamAsync(Stream source, string destinationPath, CancellationToken cancellationToken)
    {
        using var destination = new FileStream(
            destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        await source.CopyToAsync(destination, BufferSize, cancellationToken);
    }

    private static Encoding? GetStrictEncodingFromName(string? name)
    {
        var encoding = EncodingDetector.ResolveName(name);
        if (encoding == null)
            return null;
        return GetStrictEncoding(encoding);
    }

    private static Encoding GetStrictEncoding(Encoding encoding)
    {
        // Clone instead of Encoding.GetEncoding(codePage): a code-page lookup
        // loses the BOM flag (GetEncoding(65001) returns a BOM-emitting instance),
        // which would silently add a BOM to "UTF-8 without BOM" conversions.
        // Clone keeps the original BOM intent and returns a writable copy, so the
        // strict fallbacks can be applied to it.
        var strict = (Encoding)encoding.Clone();
        strict.EncoderFallback = EncoderFallback.ExceptionFallback;
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        return strict;
    }

    /// <summary>Token-aware copy used by the backup and unmatched-file phases:
    /// <see cref="File.Copy"/> cannot observe cancellation, so a multi-megabyte
    /// file would keep Cancel inert for its whole duration. The synchronous
    /// <see cref="CopyFile"/> stays for rescue paths (running after a failure),
    /// where finishing the copy matters more than aborting halfway.</summary>
    private static async Task CopyFileAsync(
        string source, string destination, CancellationToken cancellationToken)
    {
        using (var input = new FileStream(
            source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufferSize, useAsync: true))
        using (var output = new FileStream(
            destination, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
        {
            await input.CopyToAsync(output, BufferSize, cancellationToken);
        }
        PreserveTimestamps(source, destination);
    }

    private static void CopyFile(string source, string destination)
    {
        File.Copy(source, destination, overwrite: true);
        PreserveTimestamps(source, destination);
    }

    /// <summary>File.Copy/rewrite reset the destination timestamps; carry the
    /// source timestamps over so backups and converted outputs stay recognizable.</summary>
    private static void PreserveTimestamps(string source, string destination)
    {
        var captured = TryCaptureTimestamps(source);
        if (captured is { } timestamps)
            ApplyTimestamps(timestamps, destination);
    }

    /// <summary>Reads a file's timestamps so they survive an in-place rewrite: once the
    /// file has been replaced, reading it again yields the rewritten file's own values.</summary>
    private static (DateTime CreationUtc, DateTime LastWriteUtc, DateTime LastAccessUtc)? TryCaptureTimestamps(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return (info.CreationTimeUtc, info.LastWriteTimeUtc, info.LastAccessTimeUtc);
        }
        catch
        {
            // Best effort: a locked or exotic file must not fail the conversion.
            return null;
        }
    }

    private static void ApplyTimestamps(
        (DateTime CreationUtc, DateTime LastWriteUtc, DateTime LastAccessUtc) timestamps,
        string destination)
    {
        try
        {
            var destInfo = new FileInfo(destination);
            destInfo.CreationTimeUtc = timestamps.CreationUtc;
            destInfo.LastWriteTimeUtc = timestamps.LastWriteUtc;
            destInfo.LastAccessTimeUtc = timestamps.LastAccessUtc;
        }
        catch
        {
            // Best effort: a locked or exotic file must not fail the conversion.
        }
    }

    /// <summary>Scratch path next to the target: <see cref="File.Replace"/> requires
    /// the swap participants to share a volume, so the files cannot live in %TEMP%.
    /// A random infix keeps the name unique — a fixed name would clobber a real
    /// project file (<c>run.bat.tmp</c> is a perfectly legitimate file) and would
    /// also collide between concurrent conversions.</summary>
    private static string MakeScratchPath(string targetPath, string extension)
        => $"{targetPath}.{Guid.NewGuid().ToString("N").Substring(0, ScratchIdLength)}{extension}";

    /// <summary>
    /// Replaces the destination with the freshly written scratch file, rolling back
    /// from a backup when the swap fails. <see cref="File.Replace"/> is atomic — the
    /// destination is never momentarily absent — but it is only recoverable when a
    /// backup name is passed: ReplaceFile's ERROR_UNABLE_TO_MOVE_REPLACEMENT (1176)
    /// destroys the destination otherwise, leaving only the scratch file behind.
    /// </summary>
    /// <returns>True when the destination now holds the scratch file's content.
    /// False when the swap failed; the destination is then guaranteed to still exist
    /// with its original bytes (restored from the backup, or never touched), so the
    /// caller is safe to discard the scratch file.</returns>
    internal static bool TryReplaceFile(string tempPath, string destination, out Exception? error)
    {
        error = null;
        var backup = MakeScratchPath(destination, BackupExtension);
        try
        {
            if (File.Exists(destination))
            {
                File.Replace(tempPath, destination, backup);
                TryDeleteQuietly(backup);
            }
            else
            {
                File.Move(tempPath, destination);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex;
            TryRestoreBackup(destination, backup);
            return false;
        }
    }

    /// <summary>Undoes half of a failed <see cref="File.Replace"/>. When the
    /// destination is gone the backup is the only copy of the original bytes and is
    /// moved back; when the destination survived, the backup is redundant and must be
    /// dropped — restoring it would clobber the untouched original.</summary>
    /// <returns>True when the destination was restored from the backup.</returns>
    internal static bool TryRestoreBackup(string destination, string backup)
    {
        try
        {
            if (File.Exists(destination) || !File.Exists(backup))
            {
                TryDeleteQuietly(backup);
                return false;
            }
            File.Move(backup, destination);
            return true;
        }
        catch
        {
            // Recovery is best effort: it must never mask the original swap failure.
            return false;
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
