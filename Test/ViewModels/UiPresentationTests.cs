using System.Globalization;
using System.IO;
using Encodex.Models;
using Encodex.Services;
using Encodex.ViewModels;
using Xunit;

namespace Encodex.Tests.ViewModels;

public class UiPresentationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), "encodex-ui-tests-" + Guid.NewGuid().ToString("N"));

    public UiPresentationTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    private MainViewModel CreateViewModel()
        => new(new AppSettingsStore(Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + ".json")));

    [Fact]
    public void FileSizeText_FormatsHumanReadableUnits()
    {
        string sep = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;

        Assert.Equal("0 B", new FileConversionItem { FileSize = 0 }.FileSizeText);
        Assert.Equal("512 B", new FileConversionItem { FileSize = 512 }.FileSizeText);
        Assert.Equal($"2{sep}0 KB", new FileConversionItem { FileSize = 2048 }.FileSizeText);
        Assert.Equal($"5{sep}0 MB", new FileConversionItem { FileSize = 5 * 1024 * 1024 }.FileSizeText);
    }

    [Fact]
    public void ExtensionGroup_SelectedCountText_TracksChildSelection()
    {
        var a = new ExtensionOption(".cs");
        var b = new ExtensionOption(".py");
        var group = new ExtensionGroup("测试组", new[] { a, b }, "Code24");

        Assert.Equal("2/2", group.SelectedCountText);

        a.IsSelected = false;
        Assert.Equal("1/2", group.SelectedCountText);

        group.Extensions.Add(new ExtensionOption(".json"));
        Assert.Equal("2/3", group.SelectedCountText);
    }

    [Fact]
    public void SelectAllAndClearExtensions_UpdateGlobalCountText()
    {
        var vm = CreateViewModel();
        vm.ClearExtensionsCommand.Execute(null);

        Assert.All(vm.ExtensionOptions, o => Assert.False(o.IsSelected));
        Assert.Equal($"已选 0 / {vm.ExtensionOptions.Count} 项", vm.SelectedExtensionCountText);

        vm.SelectAllExtensionsCommand.Execute(null);
        Assert.All(vm.ExtensionOptions, o => Assert.True(o.IsSelected));
        Assert.Equal($"已选 {vm.ExtensionOptions.Count} / {vm.ExtensionOptions.Count} 项", vm.SelectedExtensionCountText);
    }

    [Fact]
    public void FileSelectionCommands_UpdateAllFilesSelectedTriState()
    {
        var vm = CreateViewModel();
        vm.FileItems.Add(new FileConversionItem { RelativePath = "a.cs" });
        vm.FileItems.Add(new FileConversionItem { RelativePath = "b.cs" });

        Assert.True(vm.AllFilesSelected == true);

        vm.SelectNoFilesCommand.Execute(null);
        Assert.True(vm.AllFilesSelected == false);
        Assert.True(vm.CanConvert); // CanConvert depends on item count, not checkbox state

        vm.FileItems[0].IsSelected = true;
        Assert.True(vm.AllFilesSelected == null);

        vm.SelectAllFilesCommand.Execute(null);
        Assert.True(vm.AllFilesSelected == true);
    }

    [Fact]
    public void NavigateToCommand_SwitchesOnlyValidPageIndices()
    {
        var vm = CreateViewModel();

        vm.NavigateToCommand.Execute("2");
        Assert.Equal(2, vm.SelectedTabIndex);

        vm.NavigateToCommand.Execute("not-a-number");
        Assert.Equal(2, vm.SelectedTabIndex);

        vm.NavigateToCommand.Execute("9");
        Assert.Equal(2, vm.SelectedTabIndex);
    }

    [Fact]
    public void ProgressPercent_ComputesClampedPercentage()
    {
        var vm = CreateViewModel();
        vm.ProgressMaximum = 200;
        vm.ProgressValue = 50;

        Assert.Equal(25, vm.ProgressPercent);
        Assert.Equal("25%", vm.ProgressPercentText);
        Assert.Equal("50 / 200", vm.ProgressDetailText);
        Assert.False(vm.IsProgressIndeterminate);

        vm.ProgressValue = 500;
        Assert.Equal(100, vm.ProgressPercent);

        vm.ProgressMaximum = 0;
        Assert.Equal(0, vm.ProgressPercent);
        Assert.True(vm.IsProgressIndeterminate);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Temp cleanup best-effort
        }
    }
}
