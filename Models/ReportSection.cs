using CommunityToolkit.Mvvm.ComponentModel;
using Encodex.Resources;

namespace Encodex.Models;

/// <summary>One expandable section of the completion report (e.g. all files
/// that were successfully converted), with the concrete file list inside.</summary>
public partial class ReportSection : ObservableObject
{
    public string Icon { get; }
    public string Symbol { get; }
    public string Kind { get; }
    public string Title { get; }
    public int Count { get; }

    /// <summary>Localized "N 个文件" suffix for the section header.</summary>
    public string CountText => string.Format(Res.Ui_ReportFiles, Count);

    /// <summary>Display entries: relative path, with the status reason appended when present.</summary>
    public IReadOnlyList<string> Files { get; }

    [ObservableProperty]
    private bool _isExpanded;

    public ReportSection(string icon, string title, IReadOnlyList<string> files, string? symbol = null, string? kind = null)
    {
        Icon = icon;
        Title = title;
        Files = files;
        Count = files.Count;
        Symbol = symbol ?? InferSymbol(icon);
        Kind = kind ?? InferKind(icon);
    }

    private static string InferSymbol(string icon) => icon switch
    {
        "✅" => "CheckmarkCircle24",
        "⏭️" => "ArrowForward24",
        "❌" => "DismissCircle24",
        "📄" => "Copy24",
        "🚫" => "Prohibited24",
        _ => "DocumentText24"
    };

    private static string InferKind(string icon) => icon switch
    {
        "✅" => "Success",
        "⏭️" => "Skipped",
        "❌" => "Failed",
        "📄" => "Copied",
        "🚫" => "Warning",
        _ => "Info"
    };
}
