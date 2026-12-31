using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Encodex.Models;
using Encodex.Resources;
using Encodex.Services;
using Wpf.Ui.Appearance;

namespace Encodex.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly FileScanner _scanner = new();
    private readonly EncodingDetector _detector = new();
    private readonly EncodingConverter _converter = new();
    private readonly AppUpdateService _updateService = new();
    private readonly AppSettingsStore _settingsStore;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _updateCts;
    private List<string> _unmatchedFiles = new();
    private List<string> _skippedDirectories = new();
    private int _hiddenEntryCount;

    // Output folders created inside the source tree (drive-root fallback) are user
    // artifacts, not input: rescanning them would re-convert last run's output. Kept
    // across scans — Reset must not forget them, or the next scan re-ingests them.
    private readonly List<string> _excludedOutputDirs = new();

    /// <summary>Backup folder reported by the converter as soon as it exists, so a
    /// cancelled conversion can still offer "delete backup" in its partial report.</summary>
    private string? _lastBackupDirectory;

    /// <summary>Candidates for manually correcting a file's detected encoding.</summary>
    public string[] AvailableDetectedEncodings { get; } = EncodingDetector.AllDetectedEncodingNames;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    private string _sourceFolderPath = "";

    [ObservableProperty]
    private EncodingOption? _selectedEncoding;

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeIcon))]
    private bool _isLightTheme;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanOutputCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetCommand))]
    [NotifyCanExecuteChangedFor(nameof(UncheckSpecifiedFolderCommand))]
    private bool _isScanning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyPropertyChangedFor(nameof(UpdateButtonText))]
    private bool _isDownloading;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConvertCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanOutputCommand))]
    [NotifyCanExecuteChangedFor(nameof(UncheckSpecifiedFolderCommand))]
    private bool _isConverting;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    private bool _isCheckingUpdates;

    /// <summary>Set when a finished conversion could not re-detect the encodings it
    /// rewrote in place: converting again would decode with a stale encoding and
    /// corrupt the content, so the button locks until a fresh scan.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConvertCommand))]
    private bool _hasConverted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(ProgressPercentText))]
    [NotifyPropertyChangedFor(nameof(ProgressDetailText))]
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    private int _progressValue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(ProgressPercentText))]
    [NotifyPropertyChangedFor(nameof(ProgressDetailText))]
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    private int _progressMaximum = 100;

    [ObservableProperty]
    private string _currentFileName = "";

    [ObservableProperty]
    private string _statusText = Res.VM_SelectFolder;

    /// <summary>In-place conversion: rewrite source files (backed up to %TEMP% first).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentModeText))]
    private bool _isOverwriteInPlace;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PreviewSelectedCommand))]
    private FileConversionItem? _selectedFileItem;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackupDirectoryText))]
    [NotifyPropertyChangedFor(nameof(HasSummary))]
    [NotifyPropertyChangedFor(nameof(HasReportFailures))]
    [NotifyCanExecuteChangedFor(nameof(DeleteBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanOutputCommand))]
    private ConversionSummary? _summary;

    [ObservableProperty]
    private string _fileFilterText = "";

    [ObservableProperty]
    private int _selectedFileFilterIndex;

    private readonly HashSet<FileConversionItem> _subscribedFileItems = new();

    public ObservableCollection<EncodingOption> AvailableEncodings { get; }
    public ObservableCollection<ExtensionOption> ExtensionOptions { get; }
    public ObservableCollection<ExtensionGroup> ExtensionGroups { get; } = new();
    public ObservableCollection<ReportSection> ReportSections { get; } = new();

    /// <summary>Range-addable so a large scan fills the list with one UI notification
    /// instead of one per file.</summary>
    public RangeObservableCollection<FileConversionItem> FileItems { get; } = new();

    /// <summary>SymbolRegular name shown on the theme toggle button: the theme the button switches to.</summary>
    public string ThemeIcon => IsLightTheme ? "WeatherMoon24" : "WeatherSunny24";

    /// <summary>Update button label: turns into a cancel action while a download runs.</summary>
    public string UpdateButtonText => IsDownloading ? Res.Ui_CancelUpdate : Res.Ui_CheckUpdate;

    /// <summary>Header text above the file list ("已扫描 N 个文件").</summary>
    public string ScannedCountText => string.Format(Res.Ui_ScannedCount, FileItems.Count);

    /// <summary>Backup location shown in the report after an in-place conversion.</summary>
    public string? BackupDirectoryText
        => Summary?.BackupDirectory is { Length: > 0 } backup
            ? string.Format(Res.VM_BackupDir, backup)
            : null;

    // --- Presentation-only helpers for the modern shell ---

    public string VersionText => $"v{AppUpdateService.CurrentVersion}";

    public string CurrentModeText => IsOverwriteInPlace ? Res.Ui_ModeInPlaceShort : Res.Ui_ModeNewFolderShort;

    public double ProgressPercent
        => ProgressMaximum > 0 ? Math.Max(0, Math.Min(100, ProgressValue * 100.0 / ProgressMaximum)) : 0;

    public string ProgressPercentText => $"{ProgressPercent:0}%";

    public string ProgressDetailText => $"{ProgressValue} / {ProgressMaximum}";

    public bool IsProgressIndeterminate => ProgressMaximum <= 0;

    public bool HasSummary => Summary != null;

    public bool HasReportFailures => Summary is { Failed: > 0 };

    public bool HasFileItems => FileItems.Count > 0;

    public bool HasNoFileItems => FileItems.Count == 0;

    public string SelectedExtensionCountText
        => string.Format(Res.Ui_SelectedExtCount, ExtensionOptions.Count(o => o.IsSelected), ExtensionOptions.Count);

    public string SelectedFileCountText
        => string.Format(Res.Ui_SelectedFilesCount, FileItems.Count(f => f.IsSelected), FileItems.Count);

    public bool? AllFilesSelected
    {
        get
        {
            if (FileItems.Count == 0)
                return false;
            int selected = FileItems.Count(f => f.IsSelected);
            if (selected == FileItems.Count)
                return true;
            return selected == 0 ? false : null;
        }
    }

    public string[] FileFilterOptions => new[]
    {
        Res.Ui_FilterAll,
        Res.Ui_FilterAttention,
        Res.Ui_FilterFailed
    };

    partial void OnFileFilterTextChanged(string value) => RefreshFileFilter();

    partial void OnSelectedFileFilterIndexChanged(int value) => RefreshFileFilter();

    public MainViewModel()
        : this(new AppSettingsStore())
    {
    }

    internal MainViewModel(AppSettingsStore settingsStore)
    {
        _settingsStore = settingsStore;

        AvailableEncodings = new ObservableCollection<EncodingOption>(EncodingOption.GetDefaultEncodings());
        SelectedEncoding = AvailableEncodings.First();

        // Build the grouped view; ExtensionOptions keeps a flat view of the very
        // same option instances for snapshotting and validation.
        ExtensionOptions = new ObservableCollection<ExtensionOption>();
        string[] groupSymbols = { "Code24", "Globe24", "Database24", "DocumentText24", "Script24" };
        int groupIndex = 0;
        foreach (var (name, extensions) in ExtensionProfile.GetDefaultGroups())
        {
            var options = extensions.Select(e => new ExtensionOption(e)).ToList();
            foreach (var option in options)
            {
                option.PropertyChanged += OnExtensionOptionPropertyChanged;
                ExtensionOptions.Add(option);
            }
            string symbol = groupIndex < groupSymbols.Length ? groupSymbols[groupIndex] : "Tag24";
            groupIndex++;
            ExtensionGroups.Add(new ExtensionGroup(name, options, symbol));
        }

        ExtensionOptions.CollectionChanged += OnExtensionOptionsCollectionChanged;
        FileItems.CollectionChanged += OnFileItemsCollectionChanged;

        RestoreSettings();
    }

    private void OnExtensionOptionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (ExtensionOption option in e.OldItems)
                option.PropertyChanged -= OnExtensionOptionPropertyChanged;
        }
        if (e.NewItems != null)
        {
            foreach (ExtensionOption option in e.NewItems)
                option.PropertyChanged += OnExtensionOptionPropertyChanged;
        }
        OnPropertyChanged(nameof(SelectedExtensionCountText));
    }

    private void OnExtensionOptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExtensionOption.IsSelected))
            OnPropertyChanged(nameof(SelectedExtensionCountText));
    }

    private void OnFileItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // RangeObservableCollection.AddRange raises a single Reset without NewItems,
        // so diff against a tracked set to keep per-item handlers leak-free.
        var current = new HashSet<FileConversionItem>(FileItems);
        foreach (var stale in _subscribedFileItems.Where(i => !current.Contains(i)).ToList())
        {
            stale.PropertyChanged -= OnFileItemPropertyChanged;
            _subscribedFileItems.Remove(stale);
        }
        foreach (var item in FileItems)
        {
            if (_subscribedFileItems.Add(item))
                item.PropertyChanged += OnFileItemPropertyChanged;
        }

        OnPropertyChanged(nameof(ScannedCountText));
        OnPropertyChanged(nameof(SelectedFileCountText));
        OnPropertyChanged(nameof(AllFilesSelected));
        OnPropertyChanged(nameof(HasFileItems));
        OnPropertyChanged(nameof(HasNoFileItems));
        ConvertCommand.NotifyCanExecuteChanged();
        UncheckSpecifiedFolderCommand.NotifyCanExecuteChanged();
    }

    private void OnFileItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileConversionItem.IsSelected))
        {
            OnPropertyChanged(nameof(SelectedFileCountText));
            OnPropertyChanged(nameof(AllFilesSelected));
        }
        else if (e.PropertyName == nameof(FileConversionItem.Status) && SelectedFileFilterIndex == 2)
        {
            RefreshFileFilter();
        }
    }

    private void RefreshFileFilter()
    {
        // Never create/refresh the default CollectionView from a background or test
        // thread: its dispatcher affinity is fixed at creation time. The predicate
        // itself stays active on the view for subsequent add/reset notifications.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || !dispatcher.CheckAccess())
            return;

        var view = CollectionViewSource.GetDefaultView(FileItems);
        view.Filter = obj =>
        {
            if (obj is not FileConversionItem item)
                return false;

            if (SelectedFileFilterIndex == 1 && !(item.IsBinary || string.IsNullOrWhiteSpace(item.DetectedEncoding)))
                return false;
            if (SelectedFileFilterIndex == 2 && item.Status != ConversionStatus.Failed)
                return false;

            string query = FileFilterText?.Trim() ?? "";
            if (query.Length == 0)
                return true;

            return item.RelativePath.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                || (item.DetectedEncoding?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                || (item.TargetEncoding?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                || (item.StatusMessage?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
        };
    }

    /// <summary>Keep the file list's TargetEncoding column aligned with the selected
    /// target encoding even when the user changes it after scanning.</summary>
    partial void OnSelectedEncodingChanged(EncodingOption? value)
    {
        if (value == null)
            return;
        foreach (var item in FileItems)
            item.TargetEncoding = value.DisplayName;
    }

    public bool CanScan => !string.IsNullOrEmpty(SourceFolderPath) && !IsConverting && !IsScanning;
    public bool CanScanOutput
        => !IsConverting && !IsScanning
           && Summary != null
           && !string.IsNullOrWhiteSpace(Summary.OutputPath)
           && Directory.Exists(Summary.OutputPath);
    public bool CanUncheckSpecifiedFolder => FileItems.Count > 0 && !IsConverting && !IsScanning;
    public bool CanConvert => FileItems.Count > 0 && !IsConverting && !HasConverted;
    public bool CanCancel => IsConverting;
    public bool CanReset => !IsScanning && !IsConverting;
    // While a download is running the update button doubles as "cancel download".
    // Converting blocks it too: swapping binaries mid-conversion would leave the
    // process running old assemblies (or restart it halfway through the work).
    public bool CanCheckForUpdates => !IsConverting && (!IsCheckingUpdates || IsDownloading);
    public bool CanPreview => SelectedFileItem != null;

    /// <summary>Restores the persisted folder / encoding / extension selection.</summary>
    private void RestoreSettings()
    {
        var settings = _settingsStore.Load();
        IsLightTheme = settings.IsLightTheme;
        SourceFolderPath = settings.SourceFolderPath ?? "";

        if (settings.SelectedEncoding != null)
        {
            var match = AvailableEncodings.FirstOrDefault(e => e.DisplayName == settings.SelectedEncoding);
            if (match != null)
                SelectedEncoding = match;
        }

        // Re-create persisted custom extensions first so their saved check states
        // (in SelectedExtensions) can match an actual option below.
        var defaults = new HashSet<string>(ExtensionProfile.GetDefaultExtensions());
        if (settings.CustomExtensions.Count > 0)
        {
            var customGroup = new ExtensionGroup(Res.VM_CustomGroup, Array.Empty<ExtensionOption>());
            foreach (var ext in settings.CustomExtensions)
            {
                if (defaults.Contains(ext) || ExtensionOptions.Any(o => o.Extension == ext))
                    continue;
                var option = new ExtensionOption(ext);
                ExtensionOptions.Add(option);
                customGroup.Extensions.Add(option);
            }
            if (customGroup.Extensions.Count > 0)
                ExtensionGroups.Add(customGroup);
        }

        // Only apply the saved selection when it was actually persisted (an empty
        // list means "not saved yet" and must not uncheck everything).
        if (settings.SelectedExtensions.Count > 0)
        {
            foreach (var option in ExtensionOptions)
                option.IsSelected = settings.SelectedExtensions.Contains(option.Extension);
        }
    }

    /// <summary>Persists the current configuration so the next launch restores it.
    /// Public so the window can flush the settings when it closes — a user who picks
    /// a folder or toggles extensions and quits must not lose that configuration.</summary>
    public void SaveSettings()
    {
        // Anything outside the default set came from the user and must survive restarts.
        var defaults = new HashSet<string>(ExtensionProfile.GetDefaultExtensions());
        _settingsStore.Save(new AppSettings
        {
            IsLightTheme = IsLightTheme,
            SourceFolderPath = SourceFolderPath,
            SelectedEncoding = SelectedEncoding?.DisplayName,
            SelectedExtensions = ExtensionOptions.Where(o => o.IsSelected).Select(o => o.Extension).ToList(),
            CustomExtensions = ExtensionOptions.Where(o => !defaults.Contains(o.Extension))
                .Select(o => o.Extension).ToList()
        });
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAsync()
    {
        var path = SourceFolderPath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            StatusText = Res.VM_SelectValidFolder;
            return;
        }

        // An empty profile would match nothing and make the scanner copy the whole
        // folder tree as unmatched files — almost certainly not what the user wants.
        if (!ExtensionOptions.Any(o => o.IsSelected))
        {
            StatusText = Res.VM_SelectExtension;
            return;
        }

        SaveSettings();

        IsScanning = true;
        FileItems.Clear();
        HasConverted = false;
        StatusText = Res.VM_Scanning;

        try
        {
            // Snapshot the profile and encoding before leaving the UI thread: the user
            // can still edit extensions or the target encoding while the scan runs.
            var profile = SnapshotProfile();
            var targetEncodingName = SelectedEncoding!.DisplayName;
            // Snapshot too: the background walk must not read a list the UI thread
            // can still extend while the scan runs.
            var excludedOutputDirs = _excludedOutputDirs.ToList();

            // Scanning and per-file detection are CPU/IO heavy: keep them off the UI
            // thread, and detect concurrently — each call is independent (local state
            // only) and the phase is disk-bound, so it parallelizes like the conversion.
            var scan = await Task.Run(() =>
            {
                var scanned = _scanner.ScanAll(path, profile, excludedOutputDirs);

                var detected = new (FileScanResult File, DetectionResult Result)[scanned.Matched.Count];
                Parallel.For(0, scanned.Matched.Count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, EncodingConverter.MaxConcurrency)
                }, i => detected[i] = (scanned.Matched[i], DetectSafely(scanned.Matched[i].FullPath)));

                // Detected in parallel, assembled in scan order so the list keeps the
                // order the user saw before this change.
                var list = new List<FileConversionItem>(scanned.Matched.Count);
                foreach (var (file, detection) in detected)
                {
                    list.Add(new FileConversionItem
                    {
                        RelativePath = file.RelativePath,
                        FileName = file.FileName,
                        FileSize = file.FileSize,
                        DetectedEncoding = detection.EncodingName,
                        TargetEncoding = targetEncodingName,
                        IsBinary = detection.IsBinary,
                        Status = detection.IsBinary ? ConversionStatus.Skipped : ConversionStatus.Pending,
                        StatusMessage = detection.IsBinary ? Res.VM_Binary : null
                    });
                }
                return (Scanned: scanned, Items: list);
            });

            _unmatchedFiles = scan.Scanned.Unmatched;
            _skippedDirectories = scan.Scanned.SkippedDirectories;
            _hiddenEntryCount = scan.Scanned.HiddenEntryCount;
            // One CollectionChanged notification instead of one per file.
            FileItems.AddRange(scan.Items);

            OnPropertyChanged(nameof(ScannedCountText));
            SelectedTabIndex = 1;
            StatusText = string.Format(Res.VM_Scanned, FileItems.Count);
            ConvertCommand.NotifyCanExecuteChanged();
        }
        catch (Exception ex)
        {
            StatusText = string.Format(Res.VM_ScanFailed, ex.Message);
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>Scans the directory that the last conversion actually wrote to
    /// (Summary.OutputPath), so the user verifies converted results instead of
    /// accidentally re-scanning an untouched source folder after a new-folder run.
    /// Keeps the selected mode and extension profile; fresh detections replace
    /// any stale scan/conversion state.</summary>
    [RelayCommand(CanExecute = nameof(CanScanOutput))]
    private async Task ScanOutputAsync()
    {
        var outputPath = Summary?.OutputPath;
        if (string.IsNullOrWhiteSpace(outputPath) || !Directory.Exists(outputPath))
        {
            StatusText = Res.VM_SelectValidFolder;
            return;
        }

        SourceFolderPath = Path.GetFullPath(outputPath);
        await ScanAsync();
    }

    /// <summary>Detects one file, degrading a file that vanished or turned unreadable
    /// between the scan and this read to "unknown" (it is then copied as-is during
    /// conversion) instead of aborting the whole scan for that one file.</summary>
    private DetectionResult DetectSafely(string fullPath)
    {
        try
        {
            return _detector.Detect(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DetectionResult();
        }
    }

    // Snapshot copy of the extension profile so a background scan never reads the
    // live ObservableCollection concurrently with UI edits. Only checked extensions
    // participate in the scan.
    private ExtensionProfile SnapshotProfile()
    {
        var copy = new ExtensionProfile(loadDefaults: false);
        foreach (var option in ExtensionOptions.Where(o => o.IsSelected))
            copy.AddExtension(option.Extension);
        return copy;
    }

    [RelayCommand(CanExecute = nameof(CanConvert))]
    private async Task ConvertAsync()
    {
        // Snapshots taken before the try: an interrupted round must reason about
        // exactly the inputs it started with (the user can still toggle the mode or
        // pick another folder while it runs), and the catch blocks need them to
        // finish the already-rewritten files safely.
        var overwriteInPlace = IsOverwriteInPlace;
        var sourcePath = SourceFolderPath;
        var selectedItems = new List<FileConversionItem>();

        _lastBackupDirectory = null;
        IsConverting = true;
        _cts = new CancellationTokenSource();
        SelectedTabIndex = 2;
        StatusText = Res.VM_Converting;
        string outputDir = "";

        try
        {
            var sourceFolderName = Path.GetFileName(SourceFolderPath);
            var encodingName = EncodingConverter.GetEncodingFolderName(SelectedEncoding!.Encoding);

            if (overwriteInPlace)
            {
                // In-place mode rewrites the source files; the backup lives in %TEMP%.
                outputDir = SourceFolderPath;
            }
            else
            {
                // A drive root ("C:\", "D:") has no parent directory: GetDirectoryName
                // returns null there, so place the output inside the source folder instead.
                var parentDir = Path.GetDirectoryName(SourceFolderPath);
                if (string.IsNullOrEmpty(parentDir) || string.IsNullOrEmpty(sourceFolderName))
                {
                    var rootName = string.IsNullOrEmpty(sourceFolderName) ? "Encodex" : sourceFolderName;
                    outputDir = Path.Combine(SourceFolderPath, $"{rootName}_{encodingName}");
                }
                else
                {
                    // Handle name collision
                    outputDir = Path.Combine(parentDir, $"{sourceFolderName}_{encodingName}");
                    int suffix = 2;
                    while (Directory.Exists(outputDir))
                    {
                        outputDir = Path.Combine(parentDir, $"{sourceFolderName}_{encodingName}_{suffix}");
                        suffix++;
                    }

                    Directory.CreateDirectory(outputDir);
                }

                // The drive-root fallback puts the output inside the source tree. The
                // next scan must skip it, otherwise last run's output is re-ingested
                // as fresh input (and converted again, one nesting level deeper).
                if (IsInsideDirectory(sourcePath, outputDir))
                    _excludedOutputDirs.Add(Path.GetFullPath(outputDir));
            }

            selectedItems = FileItems.Where(f => f.IsSelected).ToList();
            // In-place mode spends one full pass backing files up before converting,
            // so that work is mirrored in the progress bar too.
            var backupCount = overwriteInPlace ? selectedItems.Count : 0;
            ProgressMaximum = selectedItems.Count + backupCount + (overwriteInPlace ? 0 : _unmatchedFiles.Count);
            ProgressValue = 0;

            // Snapshot inputs used inside the background delegates: the user is not
            // prevented from changing the target encoding or picking a new folder
            // while a conversion runs.
            var encoding = SelectedEncoding!.Encoding;
            var unmatchedFiles = _unmatchedFiles;

            // Progress callbacks are posted asynchronously and can land after the
            // terminal write below. Phases report monotonically increasing values,
            // so taking the running maximum makes the result independent of the
            // order in which callbacks are delivered.
            var progress = new Progress<ConversionProgress>(p =>
            {
                ProgressValue = Math.Max(ProgressValue, p.Processed);
                CurrentFileName = p.CurrentFile;
            });

            // Run on the thread pool: conversion and copying contain synchronous
            // File.Copy/Move calls that would otherwise block the UI thread.
            // Progress<T> was created on the UI thread, so its callbacks still
            // marshal back to the UI thread.
            var summary = await Task.Run(() => _converter.ConvertAsync(
                selectedItems,
                sourcePath,
                outputDir,
                encoding,
                progress,
                _cts.Token,
                overwriteInPlace,
                backupCount,
                dir => _lastBackupDirectory = dir), _cts.Token);

            // Copy unmatched files; progress continues from where conversion stopped.
            // In-place mode has nothing to copy: the unmatched files already live in
            // the source folder.
            UnmatchedCopyResult copyResult = new();
            if (!overwriteInPlace)
            {
                copyResult = await Task.Run(() => _converter.CopyUnmatchedFilesAsync(
                    sourcePath,
                    outputDir,
                    unmatchedFiles,
                    progress,
                    selectedItems.Count,
                    _cts.Token), _cts.Token);
            }

            // Both phases report their own running total; a backup failure shrinks the
            // conversion list and the copy loop reports one short. Snap the bar to full
            // here so it always ends at 100% regardless of what either phase skipped.
            ProgressValue = ProgressMaximum;

            Summary = new ConversionSummary
            {
                Success = summary.Success,
                Skipped = summary.Skipped,
                Failed = summary.Failed + copyResult.Failed,
                Copied = summary.Copied + copyResult.Copied,
                OutputPath = summary.OutputPath,
                BackupDirectory = summary.BackupDirectory
            };
            BuildReportSections(copyResult, overwriteInPlace);

            // In-place conversion rewrote the source files, so the scan-time
            // DetectedEncoding is stale: converting again from it would decode the
            // new bytes with the old encoding and corrupt the content. A failed
            // refresh locks the button, and that reason must survive into the status
            // text instead of being overwritten by the ordinary completion message.
            var refreshFailed = false;
            if (overwriteInPlace)
                refreshFailed = !await RefreshDetectedEncodingsAsync(selectedItems, sourcePath);
            if (refreshFailed)
                HasConverted = true;

            SelectedTabIndex = 3;
            var doneText = string.Format(Res.VM_ConvertDone,
                summary.Success, summary.Skipped, summary.Failed + copyResult.Failed, summary.Copied + copyResult.Copied);
            StatusText = refreshFailed ? $"{doneText} {Res.VM_RefreshFailedShort}" : doneText;
        }
        catch (OperationCanceledException)
        {
            // Finish the safety pass before publishing the report: files already
            // rewritten in place carry new bytes, so their scan-time detection is stale.
            var refreshFailed = await FinishInterruptedConversionAsync(overwriteInPlace, selectedItems, sourcePath);
            StatusText = refreshFailed
                ? $"{Res.VM_ConvertCancelled} {Res.VM_RefreshFailedShort}"
                : Res.VM_ConvertCancelled;
            BuildPartialReport(outputDir, overwriteInPlace);
        }
        catch (Exception ex)
        {
            // Unexpected failure (e.g. I/O error while backing up): surface it here,
            // otherwise the exception vanishes inside the async command and the UI
            // stays stuck on "正在转换" with no report at all.
            var refreshFailed = await FinishInterruptedConversionAsync(overwriteInPlace, selectedItems, sourcePath);
            var failedText = string.Format(Res.VM_ConvertFailed, ex.Message);
            StatusText = refreshFailed ? $"{failedText} {Res.VM_RefreshFailedShort}" : failedText;
            BuildPartialReport(outputDir, overwriteInPlace);
        }
        finally
        {
            IsConverting = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>Safety net for a cancelled or failed in-place round: files already
    /// rewritten must be re-detected, otherwise a later conversion would decode their
    /// new bytes with the stale encoding and corrupt them. A failed refresh locks
    /// conversion until a fresh scan, exactly like the completed path does.</summary>
    /// <returns>True when the refresh failed and conversion is now locked; the caller
    /// must surface that reason in its status text instead of hiding it.</returns>
    private async Task<bool> FinishInterruptedConversionAsync(
        bool overwriteInPlace,
        List<FileConversionItem> selectedItems,
        string sourcePath)
    {
        // Non-in-place runs never touch the source bytes: their output tree holds the
        // conversions, so there is nothing whose detection could have gone stale.
        if (!overwriteInPlace || !selectedItems.Any(i => i.Status == ConversionStatus.Success))
            return false;

        bool refreshed;
        try
        {
            refreshed = await RefreshDetectedEncodingsAsync(selectedItems, sourcePath);
        }
        catch
        {
            // RefreshDetectedEncodingsAsync handles its own I/O failures, but an
            // unexpected one must still lock conversion rather than escape the catch.
            refreshed = false;
        }

        if (!refreshed)
            HasConverted = true;
        return !refreshed;
    }

    /// <summary>True when <paramref name="child"/> lies below <paramref name="parent"/>.
    /// Compares through <see cref="PathHelper.GetRelativePath"/> (case-insensitive,
    /// path string only) instead of a textual prefix: "C:\src2" must not count as a
    /// child of "C:\src", and the output folder need not exist yet.</summary>
    private static bool IsInsideDirectory(string parent, string child)
    {
        var relative = PathHelper.GetRelativePath(parent, child);
        return relative.Length > 0 && !relative.StartsWith("..", StringComparison.Ordinal);
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        _cts?.Cancel();
    }

    /// <summary>Opens the preview window for the selected file: source-decoded text
    /// and what the target encoding would produce, so mistakes surface before
    /// conversion instead of after.</summary>
    [RelayCommand(CanExecute = nameof(CanPreview))]
    private void PreviewSelected()
    {
        var item = SelectedFileItem;
        if (item == null)
            return;

        var window = new PreviewWindow(
            Path.Combine(SourceFolderPath, item.RelativePath),
            item.DetectedEncoding,
            SelectedEncoding!.Encoding)
        {
            Owner = Application.Current.MainWindow
        };
        window.ShowDialog();
    }

    [RelayCommand]
    private void BrowseFolder()
    {
        // .NET Framework has no Microsoft.Win32.OpenFolderDialog (.NET 8+ only),
        // so the WinForms folder browser is used instead.
        var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = Res.VM_FolderDialogDescription
        };

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            SourceFolderPath = dialog.SelectedPath;
            StatusText = string.Format(Res.VM_Selected, SourceFolderPath);
        }
    }

    [RelayCommand]
    private void AddExtension(ExtensionGroup? group)
    {
        if (group == null)
            return;

        var dialog = new AddExtensionDialog { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.ExtensionInput))
            return;

        var input = dialog.ExtensionInput.Trim();
        switch (TryAddExtension(group, input))
        {
            case ExtensionAddResult.Added:
                return;
            case ExtensionAddResult.Duplicate:
                MessageBox.Show(
                    string.Format(Res.VM_DuplicateExtension, input),
                    Res.VM_AddExtensionTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            default:
                MessageBox.Show(
                    string.Format(Res.VM_InvalidExtension, input),
                    Res.VM_AddExtensionTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
        }
    }

    /// <summary>
    /// Validates and appends a user-entered extension. <see cref="ExtensionOptions"/> is
    /// the single authoritative set: validation is a pure call to
    /// <see cref="ExtensionProfile.TryNormalize"/>, so nothing is mutated when the input
    /// turns out to be a duplicate or invalid.
    /// </summary>
    public ExtensionAddResult TryAddExtension(ExtensionGroup group, string input)
    {
        if (!ExtensionProfile.TryNormalize(input, out var normalized))
            return ExtensionAddResult.Invalid;

        if (ExtensionOptions.Any(o => o.Extension == normalized))
            return ExtensionAddResult.Duplicate;

        var option = new ExtensionOption(normalized);
        ExtensionOptions.Add(option);
        group.Extensions.Add(option);
        return ExtensionAddResult.Added;
    }

    /// <summary>Builds the expandable report sections with concrete file lists.
    /// Status semantics match the summary counters: conversion failures are Failed
    /// (never Copied); only true byte-for-byte copies / unmatched-file copies are Copied.
    /// <paramref name="overwriteInPlace"/> is the round's snapshot, not the live
    /// checkbox: the mode can be toggled while a conversion runs, and the report
    /// must describe what actually ran.</summary>
    private void BuildReportSections(UnmatchedCopyResult copyResult, bool overwriteInPlace)
    {
        static string Entry(FileConversionItem item)
            => string.IsNullOrEmpty(item.StatusMessage)
                ? item.RelativePath
                : $"{item.RelativePath}（{item.StatusMessage}）";

        var success = FileItems.Where(i => i.Status == ConversionStatus.Success)
            .Select(Entry).ToList();
        var skipped = FileItems.Where(i => i.Status == ConversionStatus.Skipped)
            .Select(Entry).ToList();
        var failed = FileItems.Where(i => i.Status == ConversionStatus.Failed)
            .Select(Entry)
            .Concat(copyResult.FailedFiles.Select(p => $"{p}{Res.VM_CopyFailed}"))
            .ToList();
        var copied = FileItems.Where(i => i.Status == ConversionStatus.Copied)
            .Select(Entry)
            .Concat(copyResult.CopiedFiles)
            .ToList();

        // Only a copy run can leave input behind: in-place mode rewrites the source
        // files and never copies anything else, so the notice would be misleading.
        var notCopied = new List<string>();
        if (!overwriteInPlace)
        {
            notCopied.AddRange(_skippedDirectories);
            if (_hiddenEntryCount > 0)
                notCopied.Add(string.Format(Res.VM_HiddenFilesSkipped, _hiddenEntryCount));
        }

        ReportSections.Clear();
        ReportSections.Add(new ReportSection("✅", Res.VM_SuccessSection, success));
        ReportSections.Add(new ReportSection("⏭️", Res.VM_SkippedSection, skipped));
        // Auto-expand failures so encoding mismatches are impossible to miss.
        ReportSections.Add(new ReportSection("❌", Res.VM_FailedSection, failed) { IsExpanded = failed.Count > 0 });
        ReportSections.Add(new ReportSection("📄", Res.VM_CopiedSection, copied));
        if (notCopied.Count > 0)
            ReportSections.Add(new ReportSection("🚫", Res.VM_NotCopiedSection, notCopied));
    }

    /// <summary>
    /// Re-detects the encoding of files that were rewritten in place. The scan-time
    /// <see cref="FileConversionItem.DetectedEncoding"/> describes the file's previous
    /// content; converting again from it would decode the new bytes with the old
    /// encoding and produce mojibake. Returns false when the refresh could not
    /// complete, in which case the caller must lock conversion until a fresh scan.
    /// </summary>
    private async Task<bool> RefreshDetectedEncodingsAsync(
        IReadOnlyList<FileConversionItem> items, string sourceDirectory)
    {
        // Only files actually rewritten in place need a refresh: Copied/Skipped/Failed
        // items still hold their original bytes.
        var rewritten = items.Where(i => i.Status == ConversionStatus.Success).ToList();
        if (rewritten.Count == 0)
            return true;

        try
        {
            // Detection is file I/O: keep it off the UI thread and detect concurrently
            // (each call is independent), matching the scan phase's parallelization.
            // Results land in per-index slots so the list keeps the input order.
            var refreshed = await Task.Run(() =>
            {
                var results = new (FileConversionItem Item, string? Encoding)[rewritten.Count];
                Parallel.For(0, rewritten.Count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, EncodingConverter.MaxConcurrency)
                }, i =>
                {
                    var detection = _detector.Detect(Path.Combine(sourceDirectory, rewritten[i].RelativePath));
                    results[i] = (rewritten[i], detection.EncodingName);
                });
                return results;
            });

            // Re-assigned on the UI thread so the property-change notifications keep
            // their current thread affinity.
            foreach (var (item, encoding) in refreshed)
                item.DetectedEncoding = encoding;
            return true;
        }
        catch
        {
            // A file that cannot be re-read after the rewrite must not be converted
            // again: its DetectedEncoding is stale and decoding it would corrupt it.
            StatusText = Res.VM_RefreshFailed;
            return false;
        }
    }

    /// <summary>Builds a best-effort report from files processed before a cancellation,
    /// so partial results are shown instead of being discarded. <paramref name="overwriteInPlace"/>
    /// is the round's snapshot for the same reason as <see cref="BuildReportSections"/>.</summary>
    private void BuildPartialReport(string outputDir, bool overwriteInPlace)
    {
        foreach (var item in FileItems.Where(i => i.Status == ConversionStatus.Pending))
            item.Status = ConversionStatus.Cancelled;

        Summary = new ConversionSummary
        {
            Success = FileItems.Count(i => i.Status == ConversionStatus.Success),
            Skipped = FileItems.Count(i => i.Status == ConversionStatus.Skipped),
            Failed = FileItems.Count(i => i.Status == ConversionStatus.Failed),
            Copied = FileItems.Count(i => i.Status == ConversionStatus.Copied),
            OutputPath = outputDir,
            // A cancellation can leave a partially filled backup folder behind; the
            // converter reports it as soon as it exists so it stays deletable.
            BackupDirectory = _lastBackupDirectory
        };
        BuildReportSections(new UnmatchedCopyResult(), overwriteInPlace);
        SelectedTabIndex = 3;
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        IsLightTheme = !IsLightTheme;
        // Keep Auto backdrop so Mica stays active across theme switches (and falls
        // back gracefully on older Windows versions that lack Mica).
        ApplicationThemeManager.Apply(
            IsLightTheme ? ApplicationTheme.Light : ApplicationTheme.Dark,
            Wpf.Ui.Controls.WindowBackdropType.Auto,
            updateAccent: true);
        SaveSettings();
    }

    [RelayCommand]
    private void SelectAllExtensions()
    {
        foreach (var option in ExtensionOptions)
            option.IsSelected = true;
    }

    [RelayCommand]
    private void ClearExtensions()
    {
        foreach (var option in ExtensionOptions)
            option.IsSelected = false;
    }

    [RelayCommand]
    private void SelectAllFiles()
    {
        foreach (var item in FileItems)
            item.IsSelected = true;
    }

    [RelayCommand]
    private void SelectNoFiles()
    {
        foreach (var item in FileItems)
            item.IsSelected = false;
    }

    // --- Folder-scoped checkbox batch actions (file list toolbar + row context menu) ---

    [RelayCommand]
    private void CheckCurrentFolderFiles(FileConversionItem? anchor)
        => ApplyAnchorFolderSelection(anchor, isSelected: true, includeSubdirectories: false);

    [RelayCommand]
    private void UncheckCurrentFolderFiles(FileConversionItem? anchor)
        => ApplyAnchorFolderSelection(anchor, isSelected: false, includeSubdirectories: false);

    [RelayCommand]
    private void CheckFolderTreeFiles(FileConversionItem? anchor)
        => ApplyAnchorFolderSelection(anchor, isSelected: true, includeSubdirectories: true);

    [RelayCommand]
    private void UncheckFolderTreeFiles(FileConversionItem? anchor)
        => ApplyAnchorFolderSelection(anchor, isSelected: false, includeSubdirectories: true);

    private void ApplyAnchorFolderSelection(FileConversionItem? anchor, bool isSelected, bool includeSubdirectories)
    {
        if (anchor == null)
            return;

        var path = NormalizeRelativeFilePath(anchor.RelativePath);
        int slash = path.LastIndexOf('\\');
        string folder = slash >= 0 ? path.Substring(0, slash) : string.Empty;
        SetRelativeFolderFilesSelected(folder, isSelected, includeSubdirectories);
    }

    /// <summary>Checks or unchecks all scanned items under a folder given as a path
    /// relative to the source root ("" or "." = source root). Matches on directory
    /// segment boundaries (so "src" never touches "src2") and ignores case, as
    /// Windows paths do. Returns the number of matching items.</summary>
    internal int SetRelativeFolderFilesSelected(
        string? relativeFolder, bool isSelected, bool includeSubdirectories)
    {
        if (!TryNormalizeRelativeFolder(relativeFolder, out var folder))
        {
            StatusText = Res.VM_FolderSelectionInvalid;
            return 0;
        }

        string prefix = folder.Length == 0 ? string.Empty : folder + "\\";
        int matched = 0;
        foreach (var item in FileItems)
        {
            var filePath = NormalizeRelativeFilePath(item.RelativePath);
            if (filePath.Length == 0)
                continue;
            if (prefix.Length > 0 && !filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!includeSubdirectories && filePath.IndexOf('\\', prefix.Length) >= 0)
                continue;

            matched++;
            if (item.IsSelected != isSelected)
                item.IsSelected = isSelected;
        }

        string folderLabel = folder.Length == 0 ? Res.VM_RootFolderName : folder;
        string scopeLabel = includeSubdirectories ? Res.VM_FolderScopeRecursive : Res.VM_FolderScopeDirect;
        StatusText = string.Format(
            isSelected ? Res.VM_FolderFilesChecked : Res.VM_FolderFilesUnchecked,
            matched, folderLabel, scopeLabel);
        return matched;
    }

    /// <summary>Converts an absolute folder path to a clean relative directory under
    /// SourceFolderPath. Returns false for paths outside the source folder (including
    /// sibling-prefix lookalikes such as source2 next to source).</summary>
    internal bool TryGetRelativeFolderUnderSource(string? folderFullPath, out string relativeFolder)
    {
        relativeFolder = string.Empty;
        if (string.IsNullOrWhiteSpace(SourceFolderPath) || string.IsNullOrWhiteSpace(folderFullPath))
            return false;

        string rootFull, folderFull;
        try
        {
            rootFull = Path.GetFullPath(SourceFolderPath);
            folderFull = Path.GetFullPath(folderFullPath).TrimEnd('\\');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        string rootTrimmed = rootFull.TrimEnd('\\');
        bool isRoot = string.Equals(rootTrimmed, folderFull, StringComparison.OrdinalIgnoreCase);
        bool isChild = folderFull.StartsWith(rootTrimmed + "\\", StringComparison.OrdinalIgnoreCase);
        if (!isRoot && !isChild)
            return false;

        string relative = isRoot ? string.Empty : PathHelper.GetRelativePath(rootFull, folderFull);
        if (!TryNormalizeRelativeFolder(relative, out var normalized))
            return false;

        relativeFolder = normalized;
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanUncheckSpecifiedFolder))]
    private void UncheckSpecifiedFolder()
    {
        if (string.IsNullOrWhiteSpace(SourceFolderPath) || !Directory.Exists(SourceFolderPath))
        {
            StatusText = Res.VM_SelectValidFolder;
            return;
        }

        string sourceFull;
        try
        {
            sourceFull = Path.GetFullPath(SourceFolderPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            StatusText = Res.VM_SelectValidFolder;
            return;
        }

        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = Res.VM_UncheckFolderDialogDescription,
            SelectedPath = sourceFull,
            ShowNewFolderButton = false
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK ||
            string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;

        if (!TryGetRelativeFolderUnderSource(dialog.SelectedPath, out var relativeFolder))
        {
            MessageBox.Show(
                Res.VM_UncheckFolderOutsideSource,
                Res.Ui_UncheckFolderDialogTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var scopeChoice = MessageBox.Show(
            Res.VM_UncheckFolderScopePrompt,
            Res.Ui_UncheckFolderDialogTitle,
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question,
            MessageBoxResult.Cancel);
        bool includeSubdirectories = scopeChoice switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => false
        };
        if (scopeChoice != MessageBoxResult.Yes && scopeChoice != MessageBoxResult.No)
            return;

        SetRelativeFolderFilesSelected(relativeFolder, isSelected: false, includeSubdirectories);
    }

    private static string NormalizeRelativeFilePath(string? relativePath)
    {
        var path = (relativePath ?? string.Empty).Trim().Replace('/', '\\');
        while (path.StartsWith(".\\", StringComparison.Ordinal))
            path = path.Substring(2);
        return path;
    }

    private static bool TryNormalizeRelativeFolder(string? relativeFolder, out string folder)
    {
        folder = string.Empty;
        if (relativeFolder == null)
            return true;

        var path = relativeFolder.Trim();
        if (path.Length == 0)
            return true;
        path = path.Replace('/', '\\');
        while (path.StartsWith(".\\", StringComparison.Ordinal))
            path = path.Substring(2);
        path = path.TrimEnd('\\');
        if (path.Length == 0 || path == ".")
            return true;

        // Reject rooted paths, drive-relative paths ("C:foo") and ".." escapes.
        if (path[0] == '\\' || (path.Length >= 2 && path[1] == ':'))
            return false;

        var parts = new List<string>();
        foreach (var segment in path.Split('\\'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
                return false;
            parts.Add(segment);
        }

        folder = string.Join("\\", parts);
        return true;
    }

    [RelayCommand]
    private void NavigateTo(string? tabIndex)
    {
        if (int.TryParse(tabIndex, out int index) && index >= 0 && index <= 3)
            SelectedTabIndex = index;
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        if (Summary?.OutputPath != null && Directory.Exists(Summary.OutputPath))
        {
            // Quote the path: explorer.exe splits unquoted arguments on spaces.
            System.Diagnostics.Process.Start("explorer.exe", $"\"{Summary.OutputPath}\"");
        }
    }

    public bool CanDeleteBackup => Summary?.BackupDirectory is { Length: > 0 };

    /// <summary>
    /// Removes the temporary in-place backup. Nothing else ever deletes it, so a few
    /// large conversions would otherwise leave gigabytes behind in %TEMP% until the
    /// user runs a disk cleanup by hand.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDeleteBackup))]
    private void DeleteBackup()
    {
        var backup = Summary?.BackupDirectory;
        if (string.IsNullOrEmpty(backup))
            return;

        try
        {
            Directory.Delete(backup, recursive: true);

            // ConversionSummary has init-only properties, so a fresh instance replaces
            // the old one; clearing BackupDirectory hides the notice and disables the button.
            Summary = new ConversionSummary
            {
                Success = Summary!.Success,
                Skipped = Summary.Skipped,
                Failed = Summary.Failed,
                Copied = Summary.Copied,
                OutputPath = Summary.OutputPath,
                BackupDirectory = null
            };
            StatusText = string.Format(Res.VM_BackupDeleted, backup);
        }
        catch (Exception ex)
        {
            StatusText = string.Format(Res.VM_BackupDeleteFailed, ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanReset))]
    private void Reset()
    {
        FileItems.Clear();
        // A stale unmatched list would be copied into the next conversion run, and a
        // stale in-place flag could rewrite files the user no longer expects: every
        // piece of scan state is dropped, not just the visible list. Excluded output
        // folders survive on purpose — they are previous runs' artifacts, not scan state.
        _unmatchedFiles = new List<string>();
        _skippedDirectories = new List<string>();
        _hiddenEntryCount = 0;
        _lastBackupDirectory = null;
        HasConverted = false;
        IsOverwriteInPlace = false;
        SelectedFileItem = null;
        OnPropertyChanged(nameof(ScannedCountText));
        Summary = null;
        ReportSections.Clear();
        ProgressValue = 0;
        CurrentFileName = "";
        FileFilterText = "";
        SelectedFileFilterIndex = 0;
        SelectedTabIndex = 0;
        StatusText = Res.VM_SelectFolder;
        ConvertCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private async Task CheckForUpdatesAsync()
    {
        // While a download is running the button doubles as "cancel download".
        if (IsDownloading)
        {
            _updateCts?.Cancel();
            return;
        }

        IsCheckingUpdates = true;
        StatusText = Res.VM_CheckingUpdate;
        try
        {
            var update = await _updateService.CheckAsync();
            if (update == null)
            {
                StatusText = string.Format(Res.VM_UpToDate, AppUpdateService.CurrentVersion);
                MessageBox.Show(
                    string.Format(Res.VM_UpToDateBox, AppUpdateService.CurrentVersion),
                    Res.VM_CheckUpdateTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (update.Mandatory)
            {
                // A mandatory update cannot be dismissed: no Yes/No escape hatch.
                MessageBox.Show(
                    string.Format(Res.VM_MandatoryUpdate, update.Version, AppUpdateService.CurrentVersion),
                    Res.VM_NewVersionTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                var notes = string.IsNullOrWhiteSpace(update.Notes)
                    ? ""
                    : "\n\n" + string.Format(Res.VM_UpdateNotes, update.Notes);
                var answer = MessageBox.Show(
                    string.Format(Res.VM_NewVersion, update.Version, AppUpdateService.CurrentVersion, notes),
                    Res.VM_NewVersionTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes)
                {
                    StatusText = Res.VM_UpdateCancelled;
                    return;
                }
            }

            StatusText = Res.VM_Downloading;
            var progress = new Progress<DownloadProgress>(p =>
            {
                var percent = p.TotalBytes is > 0 ? (int)(p.BytesReceived * 100 / p.TotalBytes.Value) : -1;
                StatusText = percent >= 0
                    ? string.Format(Res.VM_DownloadingPercent, percent)
                    : Res.VM_Downloading;
            });

            string zipPath;
            _updateCts = new CancellationTokenSource();
            IsDownloading = true;
            try
            {
                zipPath = await _updateService.DownloadAsync(update, progress, _updateCts.Token);
            }
            catch (OperationCanceledException)
            {
                StatusText = Res.VM_UpdateCancelled;
                return;
            }
            finally
            {
                IsDownloading = false;
                _updateCts?.Dispose();
                _updateCts = null;
            }

            // From here on there is no going back: the updater replaces the files
            // and restarts the app, so warn the user before shutting down.
            var confirm = MessageBox.Show(
                Res.VM_ReadyToUpdate,
                Res.VM_ReadyToUpdateTitle, MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.OK)
            {
                StatusText = Res.VM_UpdateCancelled;
                return;
            }

            StatusText = Res.VM_ApplyingUpdate;
            _updateService.ApplyUpdateAndExit(zipPath, update.Sha256);
        }
        catch (UpdateException ex)
        {
            StatusText = ex.Message;
            MessageBox.Show(ex.Message, Res.VM_CheckUpdateTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            StatusText = string.Format(Res.VM_UpdateFailed, ex.Message);
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }
}
