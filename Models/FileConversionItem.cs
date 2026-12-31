using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Encodex.Resources;

namespace Encodex.Models;

public partial class FileConversionItem : ObservableObject
{
    public string RelativePath { get; init; } = "";
    public string FileName { get; init; } = "";
    public long FileSize { get; init; }

    /// <summary>Human-readable file size (e.g. "12.4 KB") for the grid; FileSize stays raw bytes.</summary>
    public string FileSizeText => FormatFileSize(FileSize);

    // Observable so manual corrections in the DataGrid and post-in-place refreshes
    // immediately update what the UI shows (a stale label misleads the next run).
    [ObservableProperty]
    private string? _detectedEncoding;

    [ObservableProperty]
    private string _targetEncoding = "";

    /// <summary>True when the scan classified the file as binary. This is an input
    /// property of the file, deliberately separate from <see cref="Status"/>: every
    /// conversion round resets Status, so "is binary" must not be inferred from a
    /// previous round's Skipped marker. A binary-marked file that the user manually
    /// gives an encoding to will be rewritten (and backed up first in-place).</summary>
    public bool IsBinary { get; init; }

    [ObservableProperty]
    private bool _isSelected = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private ConversionStatus _status = ConversionStatus.Pending;

    public string StatusText => Status switch
    {
        ConversionStatus.Pending => Res.Ui_StatusPending,
        ConversionStatus.Success => Res.Ui_StatusSuccess,
        ConversionStatus.Failed => Res.Ui_StatusFailed,
        ConversionStatus.Skipped => Res.Ui_StatusSkipped,
        ConversionStatus.Copied => Res.Ui_StatusCopied,
        ConversionStatus.Cancelled => Res.Ui_StatusCancelled,
        _ => Status.ToString()
    };

    [ObservableProperty]
    private string? _statusMessage;

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 0)
            return "";
        if (bytes < 1024)
            return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024)
            return kb.ToString("0.0", CultureInfo.CurrentCulture) + " KB";
        double mb = kb / 1024.0;
        if (mb < 1024)
            return mb.ToString("0.0", CultureInfo.CurrentCulture) + " MB";
        return (mb / 1024.0).ToString("0.00", CultureInfo.CurrentCulture) + " GB";
    }
}
