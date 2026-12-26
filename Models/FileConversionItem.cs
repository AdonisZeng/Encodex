using CommunityToolkit.Mvvm.ComponentModel;

namespace Encodex.Models;

public partial class FileConversionItem : ObservableObject
{
    public string RelativePath { get; init; } = "";
    public string FileName { get; init; } = "";
    public long FileSize { get; init; }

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
    private ConversionStatus _status = ConversionStatus.Pending;

    [ObservableProperty]
    private string? _statusMessage;
}
