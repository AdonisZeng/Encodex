using System.IO;
using System.Text;
using Encodex.Models;
using Encodex.Resources;
using Encodex.Services;
using Xunit;

namespace Encodex.Tests.Services;

/// <summary>
/// Regression suite for anti-mojibake guarantees across the full pipeline
/// (detection → conversion → preview/CLI reporting). The canonical incident:
/// a GBK file containing "TSNS_TEMP = %ld °C\r\n" (° = A1 E3 in GBK) was detected
/// by Ude as IBM866, decoded to Cyrillic "бу" and re-encoded to UTF-8 as D0 B1 D1 83,
/// which displays as "斜褍" in a GBK editor.
/// </summary>
public class AntiMojibakeRegressionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _sourceDir;
    private readonly string _outputDir;

    public AntiMojibakeRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "EncodexMojibakeTests_" + Guid.NewGuid().ToString("N"));
        _sourceDir = Path.Combine(_tempDir, "src");
        _outputDir = Path.Combine(_tempDir, "out");
        Directory.CreateDirectory(_sourceDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private string WriteSource(string name, byte[] bytes)
    {
        var path = Path.Combine(_sourceDir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void UserCase_GBKDegreeSymbol_DetectedAsChineseEncodingAndConvertedExactly()
    {
        const string expected = "TSNS_TEMP = %ld °C\r\n";
        var gbk = Encoding.GetEncoding(936);
        var bytes = gbk.GetBytes(expected);
        Assert.Contains((byte)0xA1, bytes); // precondition: GBK ° is A1 E3

        var detector = new EncodingDetector();
        var det = detector.Detect(bytes);

        Assert.False(det.IsBinary);
        Assert.NotNull(det.EncodingName);
        Assert.True(det.EncodingName == "GBK" || det.EncodingName == "GB18030",
            $"Expected GBK/GB18030 but got {det.EncodingName}");

        var strict = (Encoding)det.Encoding!.Clone();
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        Assert.Equal(expected, strict.GetString(bytes));
    }

    [Fact]
    public async Task UserCase_FullPipeline_ToUtf8ProducesDegreeSymbolNeverXiefu()
    {
        const string expected = "TSNS_TEMP = %ld °C\r\n";
        WriteSource("tsns.c", Encoding.GetEncoding(936).GetBytes(expected));

        var item = new FileConversionItem
        {
            RelativePath = "tsns.c",
            FileName = "tsns.c",
            IsSelected = true
        };
        item.DetectedEncoding = new EncodingDetector()
            .Detect(Path.Combine(_sourceDir, "tsns.c")).EncodingName;

        var summary = await new EncodingConverter().ConvertAsync(
            new List<FileConversionItem> { item }, _sourceDir, _outputDir, new UTF8Encoding(false));

        Assert.Equal(ConversionStatus.Success, item.Status);
        Assert.Equal(1, summary.Success);
        var outBytes = File.ReadAllBytes(Path.Combine(_outputDir, "tsns.c"));
        // Must be exact UTF-8 of "°" (C2 B0) and never D0 B1 D1 83 ("бу" / GBK "斜褍").
        Assert.Equal(new UTF8Encoding(false).GetBytes(expected), outBytes);
        Assert.Equal(expected, new UTF8Encoding(false, true).GetString(outBytes));
    }

    [Theory]
    [InlineData("TSNS_TEMP = %ld ℃\r\n")]
    [InlineData("// 中文\r\n")]
    [InlineData("// 温度\r\n")]
    [InlineData("温度: °C")]
    [InlineData("中文")]
    [InlineData("你好")]
    [InlineData("压力")]
    [InlineData("温度偏差 ±2°C\r\n")]
    [InlineData("误差 ±0.5% 范围 0~100 ℃\r\n")]
    [InlineData("// 温度传感器返回值\r\nint main(void) { return 0; }\r\n")]
    [InlineData("printf(\"温度 = %d ℃\\n\");\r\n")]
    public async Task ShortGbkCommentsAndSymbols_AllConvertWithoutMojibake(string text)
    {
        var gbk = Encoding.GetEncoding(936);
        WriteSource("case.c", gbk.GetBytes(text));
        var path = Path.Combine(_sourceDir, "case.c");

        var det = new EncodingDetector().Detect(path);
        Assert.False(det.IsBinary, $"GBK text wrongly flagged binary: {text}");
        Assert.NotNull(det.EncodingName);

        var item = new FileConversionItem { RelativePath = "case.c", FileName = "case.c", IsSelected = true };
        item.DetectedEncoding = det.EncodingName;

        await new EncodingConverter().ConvertAsync(
            new List<FileConversionItem> { item }, _sourceDir, _outputDir, new UTF8Encoding(false));

        Assert.True(item.Status == ConversionStatus.Success,
            $"Conversion failed for '{text}' (detected {det.EncodingName}): {item.Status} {item.StatusMessage}");
        Assert.Equal(text, File.ReadAllText(Path.Combine(_outputDir, "case.c"), new UTF8Encoding(false)));
    }

    [Theory]
    [InlineData("中")]
    [InlineData("温度")]
    [InlineData("中文")]
    [InlineData("TSNS_TEMP = %ld °C\r\n")]
    [InlineData("café")]
    [InlineData("naïve café résumé")]
    [InlineData("±5%")]
    public async Task ShortUtf8Strings_WithoutBom_AreDetectedAsUtf8(string text)
    {
        var utf8 = new UTF8Encoding(false);
        WriteSource("u.txt", utf8.GetBytes(text));

        var det = new EncodingDetector().Detect(Path.Combine(_sourceDir, "u.txt"));
        Assert.False(det.IsBinary);
        Assert.Equal(EncodingDetector.Utf8NoBomName, det.EncodingName);

        // Convert to GBK where representable (strictly!), otherwise UTF-8 round trip.
        var target = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        try { target.GetBytes(text); } catch (EncoderFallbackException) { target = utf8; }

        var item = new FileConversionItem { RelativePath = "u.txt", FileName = "u.txt", IsSelected = true };
        item.DetectedEncoding = det.EncodingName;
        await new EncodingConverter().ConvertAsync(new List<FileConversionItem> { item }, _sourceDir, _outputDir, target);

        Assert.True(item.Status is ConversionStatus.Success or ConversionStatus.Skipped,
            $"Expected Success or Skipped, got {item.Status}: {item.StatusMessage}");
        Assert.Equal(text, File.ReadAllText(Path.Combine(_outputDir, "u.txt"), target));
    }

    [Fact]
    public void PureAscii_DetectsAsUsAscii_AndRoundTripsCleanly()
    {
        var bytes = Encoding.ASCII.GetBytes("TSNS_TEMP = %ld C\r\nint x = 42;\r\n");
        var det = new EncodingDetector().Detect(bytes);

        Assert.False(det.IsBinary);
        Assert.Equal(EncodingDetector.AsciiName, det.EncodingName);
        Assert.NotNull(det.Encoding);
        Assert.Equal(20127, det.Encoding!.CodePage);
    }

    [Fact]
    public async Task Latin1DegreeSymbol_DetectsWesternEncoding_NotBig5()
    {
        const string expected = "TSNS_TEMP = %ld °C\r\n";
        var latin1 = Encoding.GetEncoding("ISO-8859-1");
        WriteSource("latin.c", latin1.GetBytes(expected));

        var det = new EncodingDetector().Detect(Path.Combine(_sourceDir, "latin.c"));
        Assert.False(det.IsBinary);
        Assert.True(det.EncodingName == "windows-1252" || det.EncodingName == "iso-8859-1",
            $"Expected Western single-byte encoding, got {det.EncodingName}");

        var item = new FileConversionItem { RelativePath = "latin.c", FileName = "latin.c", IsSelected = true };
        item.DetectedEncoding = det.EncodingName;
        await new EncodingConverter().ConvertAsync(
            new List<FileConversionItem> { item }, _sourceDir, _outputDir, new UTF8Encoding(false));

        Assert.Equal(ConversionStatus.Success, item.Status);
        Assert.Equal(expected, File.ReadAllText(Path.Combine(_outputDir, "latin.c"), new UTF8Encoding(false)));
    }

    [Fact]
    public async Task AsciiHeadBeyond64KB_GbkTail_EndToEndDetectsAndConvertsFullFile()
    {
        var prefix = new string('A', 70 * 1024) + "\r\n// ";
        const string tailText = "温度注释 °C 中文测试\r\n";
        var expected = prefix + tailText;
        var bytes = Encoding.GetEncoding(936).GetBytes(expected);
        WriteSource("big.c", bytes);

        var det = new EncodingDetector().Detect(Path.Combine(_sourceDir, "big.c"));
        Assert.False(det.IsBinary);
        Assert.NotEqual(EncodingDetector.AsciiName, det.EncodingName);

        var item = new FileConversionItem { RelativePath = "big.c", FileName = "big.c", IsSelected = true };
        item.DetectedEncoding = det.EncodingName;
        var summary = await new EncodingConverter().ConvertAsync(
            new List<FileConversionItem> { item }, _sourceDir, _outputDir, new UTF8Encoding(false));

        Assert.Equal(1, summary.Success);
        Assert.Equal(expected, File.ReadAllText(Path.Combine(_outputDir, "big.c"), new UTF8Encoding(false)));
    }

    [Fact]
    public async Task DetectedAsAscii_ButBodyHasNonAsciiAfterSample_FailsLoudlyInsteadOfMixingEncodings()
    {
        // User's literal scenario: file marked ASCII, later holds non-ASCII GBK bytes.
        // Conversion must FAIL (not emit mojibake and not silently copy GBK bytes into
        // a UTF-8 output tree while claiming exit code 0).
        var bytes = new byte[70 * 1024 + 10];
        for (int i = 0; i < 70 * 1024; i++) bytes[i] = (byte)'A';
        bytes[70 * 1024] = 0xA1;
        bytes[70 * 1024 + 1] = 0xE3;
        WriteSource("late.c", bytes);

        var item = new FileConversionItem
        {
            RelativePath = "late.c",
            FileName = "late.c",
            IsSelected = true,
            DetectedEncoding = EncodingDetector.AsciiName
        };

        var summary = await new EncodingConverter().ConvertAsync(
            new List<FileConversionItem> { item }, _sourceDir, _outputDir, new UTF8Encoding(false));

        Assert.Equal(ConversionStatus.Failed, item.Status);
        Assert.Equal(Res.Conv_DecodeFailed, item.StatusMessage);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(0, summary.Success);
        Assert.Equal(0, summary.Copied);
        Assert.False(File.Exists(Path.Combine(_outputDir, "late.c")));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(_sourceDir, "late.c")));
    }

    [Fact]
    public async Task SameEncodingSkip_ValidatesContent_DoesNotSkipCorruptedSource()
    {
        // Mislabeled "utf-8" file actually holding invalid UTF-8 GBK bytes, target UTF-8:
        // must not take the blind same-codepage copy path.
        var gbkBytes = new byte[] { 0xC3, 0x28, 0xA1, 0xE3, 0xFF, 0xFE };
        WriteSource("fake.c", gbkBytes);

        var item = new FileConversionItem
        {
            RelativePath = "fake.c",
            FileName = "fake.c",
            IsSelected = true,
            DetectedEncoding = "utf-8"
        };

        var summary = await new EncodingConverter().ConvertAsync(
            new List<FileConversionItem> { item }, _sourceDir, _outputDir, new UTF8Encoding(false));

        Assert.Equal(ConversionStatus.Failed, item.Status);
        Assert.NotEqual(ConversionStatus.Skipped, item.Status);
        Assert.Equal(1, summary.Failed);
        Assert.False(File.Exists(Path.Combine(_outputDir, "fake.c")));
        Assert.Equal(gbkBytes, File.ReadAllBytes(Path.Combine(_sourceDir, "fake.c")));
    }

    [Fact]
    public async Task MismatchedManualEncodingOnUtf8BomFile_DoesNotEmitLatin1InvertedQuestionMarkGarbage()
    {
        // UTF-8 file with BOM containing ASCII "Hello", user manually sets source to
        // iso-8859-1: BOM must still be stripped at byte level so "ï»¿" never appears.
        var bytes = new UTF8Encoding(true).GetPreamble()
            .Concat(Encoding.ASCII.GetBytes("Hello")).ToArray();
        WriteSource("bom.c", bytes);

        var item = new FileConversionItem
        {
            RelativePath = "bom.c",
            FileName = "bom.c",
            IsSelected = true,
            DetectedEncoding = "iso-8859-1"
        };

        var summary = await new EncodingConverter().ConvertAsync(
            new List<FileConversionItem> { item }, _sourceDir, _outputDir, Encoding.GetEncoding("GBK"));

        Assert.Equal(ConversionStatus.Success, item.Status);
        Assert.Equal(1, summary.Success);
        Assert.Equal("Hello", Encoding.GetEncoding("GBK").GetString(
            File.ReadAllBytes(Path.Combine(_outputDir, "bom.c"))));
    }

    [Fact]
    public async Task BinaryFlaggedFile_UserCorrectsEncoding_IsBackedUpBeforeInPlaceRewrite()
    {
        var gbkBytes = Encoding.GetEncoding(936).GetBytes("中文温度测试");
        WriteSource("mis.bin", gbkBytes);

        var item = new FileConversionItem
        {
            RelativePath = "mis.bin",
            FileName = "mis.bin",
            IsSelected = true,
            IsBinary = true // misclassified as binary at scan time, user fixed encoding below
        };
        item.DetectedEncoding = "GBK";

        var summary = await new EncodingConverter().ConvertAsync(
            new List<FileConversionItem> { item }, _sourceDir, _sourceDir,
            new UTF8Encoding(false), overwriteInPlace: true);

        Assert.Equal(ConversionStatus.Success, item.Status);
        Assert.NotNull(summary.BackupDirectory);
        var backupFile = Path.Combine(summary.BackupDirectory!, "mis.bin");
        Assert.True(File.Exists(backupFile), "Manual correction of a binary-flagged item must still be backed up.");
        Assert.Equal(gbkBytes, File.ReadAllBytes(backupFile));
        Assert.Equal("中文温度测试", File.ReadAllText(Path.Combine(_sourceDir, "mis.bin"), new UTF8Encoding(false)));

        try { Directory.Delete(summary.BackupDirectory!, recursive: true); } catch { }
    }

    [Fact]
    public async Task EmptyNonBinaryFile_IsSkippedCleanlyNotFailed()
    {
        WriteSource("empty.txt", Array.Empty<byte>());
        var item = new FileConversionItem { RelativePath = "empty.txt", FileName = "empty.txt", IsSelected = true };
        item.DetectedEncoding = null;

        var summary = await new EncodingConverter().ConvertAsync(
            new List<FileConversionItem> { item }, _sourceDir, _outputDir, new UTF8Encoding(false));

        Assert.Equal(ConversionStatus.Skipped, item.Status);
        Assert.Equal(Res.Conv_EmptyFile, item.StatusMessage);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(0, summary.Success);
        Assert.True(File.Exists(Path.Combine(_outputDir, "empty.txt")));
    }

    [Fact]
    public void DetectorEmittedNames_AreAllInManualCorrectionCandidates_AndResolvable()
    {
        var vmNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Verify via MainViewModel's static-backed property without instantiating UI.
        var vm = new Encodex.ViewModels.MainViewModel(new AppSettingsStore(Path.Combine(_tempDir, "s.json")));
        foreach (string n in vm.AvailableDetectedEncodings)
        {
            vmNames.Add(n);
            Assert.NotNull(EncodingDetector.ResolveName(n));
        }

        var detector = new EncodingDetector();
        var samples = new List<byte[]>
        {
            Encoding.GetEncoding(936).GetBytes("温度 ±5 °C\r\n中文测试文本"),
            Encoding.UTF8.GetBytes("这是一段 UTF-8 编码的中文文本"),
            Encoding.ASCII.GetBytes("pure ascii text"),
            Encoding.GetEncoding(950).GetBytes("繁體中文測試文本，用於編碼檢測。"),
            Encoding.GetEncoding(932).GetBytes("これは日本語のテストテキストです。"),
            Encoding.GetEncoding(1252).GetBytes("Café naïve °C ±5")
        };
        // Add longer Russian Windows-1251 text so Cyrillic extra candidate path is exercised.
        samples.Add(Encoding.GetEncoding(1251).GetBytes(
            "Это довольно длинный русский текст, который должен правильно определяться анализатором кодировки. Проверка работы."));

        foreach (var s in samples)
        {
            var det = detector.Detect(s);
            if (det.EncodingName != null)
            {
                Assert.Contains(det.EncodingName, vmNames);
                Assert.NotNull(EncodingDetector.ResolveName(det.EncodingName));
            }
        }
    }

    [Fact]
    public void Cli_UserGbkCase_ConvertsToRealUtf8WithExitCodeZero()
    {
        var gbkDir = Path.Combine(_tempDir, "cli-gbk");
        Directory.CreateDirectory(gbkDir);
        File.WriteAllBytes(Path.Combine(gbkDir, "tsns.c"),
            Encoding.GetEncoding(936).GetBytes("TSNS_TEMP = %ld °C\r\n"));

        var output = new StringWriter();
        int code = CliRunner.Run(new[] { "--src", gbkDir, "--target", "utf-8", "--ext", ".c" }, output);

        Assert.True(code == 0, $"CLI failed with exit {code}: {output}");
        var result = File.ReadAllBytes(Path.Combine(_tempDir, "cli-gbk_utf-8", "tsns.c"));
        Assert.Equal("TSNS_TEMP = %ld °C\r\n", new UTF8Encoding(false, true).GetString(result));
    }

    [Fact]
    public void Cli_UnrepresentableOrUnknownFile_ReturnsExitCodeOneAndNamesFile()
    {
        var dir = Path.Combine(_tempDir, "cli-ascii-target");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "cn.c"),
            Encoding.GetEncoding(936).GetBytes("温度传感器中文内容测试，用于确保转 ASCII 时无法表示。"));
        File.WriteAllText(Path.Combine(dir, "ok.c"), "int ok = 1;\r\n");

        var output = new StringWriter();
        int code = CliRunner.Run(
            new[] { "--src", dir, "--target", "ascii", "--ext", ".c", "--out", Path.Combine(_tempDir, "cli-ascii-out") },
            output);

        Assert.Equal(1, code);
        string text = output.ToString();
        Assert.Contains("cn.c", text);
        // Source file must be untouched; unconverted source must not be placed as if converted.
        Assert.True(File.Exists(Path.Combine(dir, "cn.c")));
        Assert.False(File.Exists(Path.Combine(_tempDir, "cli-ascii-out", "cn.c")));
    }

    [Fact]
    public async Task FileConversionItem_DetectedEncoding_RaisesPropertyChanged()
    {
        var item = new FileConversionItem();
        string? raised = null;
        item.PropertyChanged += (_, e) => raised = e.PropertyName;

        item.DetectedEncoding = "GBK";
        Assert.Equal(nameof(FileConversionItem.DetectedEncoding), raised);
        await Task.CompletedTask;
    }

    // ---- Review regressions: slice boundaries, Korean, short UTF-8 symbols, unknown fallback ----

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task AsciiHeadThenLongBody_SliceBoundariesNeverCutGbkOrUtf8IntoMojibake(int pad)
    {
        // Head is pure ASCII (64 KB); body sits past the prefix and is long enough
        // that the mid/tail slices start and end in the middle of multibyte chars.
        // Joining raw slices would break those sequences; Detect must decode each
        // slice independently instead of misclassifying the file as windows-1252.
        string text = "// 温度传感器中文注释 TSNS_TEMP = %ld °C\r\n";
        string bodyText = string.Concat(Enumerable.Repeat(text, 1800));
        byte[] head = Encoding.ASCII.GetBytes(new string('A', 64 * 1024));
        byte[] padBytes = Encoding.ASCII.GetBytes(new string(' ', pad));

        foreach (var (enc, expectedName) in new (Encoding, string)[]
        {
            (Encoding.GetEncoding(936), "GBK"),
            (new UTF8Encoding(false), EncodingDetector.Utf8NoBomName)
        })
        {
            byte[] body = enc.GetBytes(bodyText);
            byte[] all = head.Concat(padBytes).Concat(body).ToArray();
            string fileName = $"slice_{enc.CodePage}_{pad}.c";
            string path = Path.Combine(_sourceDir, fileName);
            File.WriteAllBytes(path, all);

            var detector = new EncodingDetector();
            var fromBytes = detector.Detect(all);
            var fromPath = detector.Detect(path);

            Assert.False(fromBytes.IsBinary);
            Assert.Equal(expectedName, fromBytes.EncodingName);
            Assert.Equal(fromBytes.EncodingName, fromPath.EncodingName);

            var item = new FileConversionItem { RelativePath = fileName, FileName = fileName, IsSelected = true };
            item.DetectedEncoding = fromBytes.EncodingName;
            var summary = await new EncodingConverter().ConvertAsync(
                new List<FileConversionItem> { item }, _sourceDir, _outputDir, new UTF8Encoding(false));

            Assert.Equal(0, summary.Failed);
            Assert.True(item.Status is ConversionStatus.Success or ConversionStatus.Skipped,
                $"Unexpected status {item.Status}: {item.StatusMessage}");
            var outBytes = File.ReadAllBytes(Path.Combine(_outputDir, fileName));
            Assert.Equal(Encoding.UTF8.GetBytes(new string('A', 64 * 1024) + new string(' ', pad) + bodyText), outBytes);
        }
    }

    [Theory]
    [InlineData("안녕하세요")]
    [InlineData("테스트")]
    [InlineData("한국어")]
    [InlineData("온도 센서")]
    [InlineData("문장입니다")]
    [InlineData("// 온도 센서\r\n")]
    [InlineData("이것은 인코딩 감지기가 한국어 텍스트를 인식하기 위한 충분히 긴 한국어 테스트 문장입니다.")]
    public async Task KoreanEucKr_IsNotMisclassifiedAsGbk_AndConvertsExactly(string text)
    {
        var euckr = Encoding.GetEncoding(51949);
        byte[] bytes = euckr.GetBytes(text);
        string fileName = "kr.c";
        File.WriteAllBytes(Path.Combine(_sourceDir, fileName), bytes);

        var det = new EncodingDetector().Detect(Path.Combine(_sourceDir, fileName));
        Assert.False(det.IsBinary);
        Assert.Equal("euc-kr", det.EncodingName);

        var item = new FileConversionItem { RelativePath = fileName, FileName = fileName, IsSelected = true };
        item.DetectedEncoding = det.EncodingName;
        await new EncodingConverter().ConvertAsync(
            new List<FileConversionItem> { item }, _sourceDir, _outputDir, new UTF8Encoding(false));

        Assert.Equal(ConversionStatus.Success, item.Status);
        Assert.Equal(text, new UTF8Encoding(false, true).GetString(File.ReadAllBytes(Path.Combine(_outputDir, fileName))));
    }

    [Theory]
    [InlineData("// © 2024 Company")]
    [InlineData("£5")]
    [InlineData("€100")]
    [InlineData("· item")]
    [InlineData("é")]
    [InlineData("©")]
    [InlineData("®")]
    [InlineData("“quoted”")]
    [InlineData("— dash")]
    [InlineData("…")]
    [InlineData("½")]
    [InlineData("«»")]
    [InlineData("×÷")]
    [InlineData("§")]
    [InlineData("Ω")]
    [InlineData("naïve café résumé")]
    public void ShortUtf8SymbolsAndSkewedLatin_AreDetectedAsUtf8_NotGbkOrShiftJis(string text)
    {
        var det = new EncodingDetector().Detect(new UTF8Encoding(false).GetBytes(text));

        Assert.False(det.IsBinary);
        Assert.Equal(EncodingDetector.Utf8NoBomName, det.EncodingName);
    }

    [Theory]
    [InlineData("专")]
    [InlineData("准")]
    [InlineData("包")]
    [InlineData("Ω")]
    public void GbkCharsThatCollideWithOtherEncodings_StayGbk(string text)
    {
        // "专" (D7 A8) / "准" (D7 BC) are valid UTF-8 Hebrew letters; "包" (B0 FC)
        // is a common Hangul syllable in EUC-KR; "Ω" (A6 B8) is Big5 "次".
        var det = new EncodingDetector().Detect(Encoding.GetEncoding(936).GetBytes(text));

        Assert.False(det.IsBinary);
        Assert.Equal("GBK", det.EncodingName);
    }

    [Theory]
    [InlineData("windows-1251", "Привет")]
    [InlineData("windows-1251", "Ошибка")]
    [InlineData("windows-1251", "Значение")]
    [InlineData("windows-1251", "Температура")]
    [InlineData("koi8-r", "Привет")]
    [InlineData("cp866", "Температура")]
    [InlineData("iso-8859-5", "Привет")]
    [InlineData("windows-1255", "זהו טקסט עברי ארוך מספיק כדי שזיהוי הקידוד יעבוד נכון על ידי המערכת.")]
    [InlineData("windows-1253", "Αυτό είναι ένα αρκετά μεγάλο ελληνικό κείμενο για να αναγνωριστεί σωστά η κωδικοποίηση του.")]
    public void ShortCyrillicHebrewGreek_DetectedWithoutMojibake(string encodingName, string text)
    {
        var enc = Encoding.GetEncoding(encodingName);
        byte[] bytes = enc.GetBytes(text);
        var det = new EncodingDetector().Detect(bytes);

        Assert.False(det.IsBinary);
        Assert.NotNull(det.Encoding);
        var strict = (Encoding)det.Encoding!.Clone();
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        Assert.Equal(text, strict.GetString(bytes));
    }

    [Fact]
    public async Task UnsupportedSingleByteEncoding_ThaiOrArabic_FallsBackToUnknownAndFailsSafely()
    {
        var cases = new (string Name, Encoding Enc, string Text)[]
        {
            ("thai.txt", Encoding.GetEncoding(874),
                "นี่คือข้อความภาษาไทยที่ยาวพอสำหรับการตรวจจับการเข้ารหัส ระบบตรวจวัดอุณหภูมิและแรงดันไฟฟ้า"),
            ("arabic.txt", Encoding.GetEncoding(1256),
                "هذا نص عربي طويل بما فيه الكفاية ليتم التعرف على ترميزه بشكل صحيح من قبل المحلل.")
        };

        foreach (var (name, enc, text) in cases)
        {
            byte[] bytes = enc.GetBytes(text);
            File.WriteAllBytes(Path.Combine(_sourceDir, name), bytes);

            var det = new EncodingDetector().Detect(bytes);
            Assert.False(det.IsBinary);
            Assert.Null(det.EncodingName);

            var item = new FileConversionItem { RelativePath = name, FileName = name, IsSelected = true };
            item.DetectedEncoding = det.EncodingName;
            var summary = await new EncodingConverter().ConvertAsync(
                new List<FileConversionItem> { item }, _sourceDir, _outputDir, new UTF8Encoding(false));

            Assert.Equal(ConversionStatus.Failed, item.Status);
            Assert.Equal(Res.Conv_UnknownCopy, item.StatusMessage);
            Assert.Equal(1, summary.Failed);
            Assert.False(File.Exists(Path.Combine(_outputDir, name)));
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(_sourceDir, name)));
        }
    }

    [Fact]
    public void RandomHighBytesWithoutNulls_NotSilentlyDetectedAsTextEncoding()
    {
        // Unsupported single-byte data must not be rewritten as mojibake: unknown
        // (EncodingName == null) or binary is acceptable, a concrete wrong encoding is not.
        var random = new Random(4242);
        var bytes = new byte[4096];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)random.Next(0x80, 0x100);

        var det = new EncodingDetector().Detect(bytes);
        if (!det.IsBinary)
            Assert.Null(det.EncodingName);
    }
}
