using System.IO;
using Encodex.Models;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Encodex.Resources;
using Encodex.Services;
using Encodex.ViewModels;
using Wpf.Ui.Controls;

namespace Encodex
{
    public partial class MainWindow : FluentWindow
    {
        public MainWindow()
        {
            InitializeComponent();
            // WPF's button-specific PreviewMouseRightButtonDownEvent is a Direct (non-routing)
            // event raised on the leaf element only. Listen to the tunneling PreviewMouseDown
            // and filter for Right; handledEventsToo bypasses inner ButtonBase handling.
            FilesGrid.AddHandler(
                Mouse.PreviewMouseDownEvent,
                new MouseButtonEventHandler(FilesGrid_PreviewMouseRightButtonDown),
                handledEventsToo: true);
            DataContext = new MainViewModel();

            // Flush the configuration on close: a user who picked a folder, changed the
            // target encoding or toggled extensions and quit must find those choices
            // restored on the next launch. (Previously settings were only saved on scan.)
            Closing += (_, _) => (DataContext as MainViewModel)?.SaveSettings();

            // Surface a failed previous update (updater died mid-replacement) once,
            // after the window is visible, so the user knows why the version is stale.
            var failedUpdate = AppUpdateService.DetectFailedUpdate();
            if (failedUpdate != null)
                Loaded += (_, _) => System.Windows.MessageBox.Show(
                    failedUpdate, Res.Upd_DialogTitle, System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }

        private static string? ExtractDroppedFolder(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
                e.Data.GetData(DataFormats.FileDrop) is not string[] paths ||
                paths.Length == 0)
                return null;

            if (Directory.Exists(paths[0]))
                return paths[0];
            if (File.Exists(paths[0]))
                return Path.GetDirectoryName(paths[0]);
            return null;
        }

        private void Window_DragEnter(object sender, DragEventArgs e)
        {
            bool canDrop = e.Data.GetDataPresent(DataFormats.FileDrop);
            DropOverlay.Visibility = canDrop ? Visibility.Visible : Visibility.Collapsed;
            e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            bool canDrop = e.Data.GetDataPresent(DataFormats.FileDrop);
            DropOverlay.Visibility = canDrop ? Visibility.Visible : Visibility.Collapsed;
            e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Window_DragLeave(object sender, DragEventArgs e)
        {
            // Only hide when the cursor actually leaves the window (not when moving
            // between child controls, which also raises DragLeave on the old child).
            var pos = e.GetPosition(this);
            if (pos.X < 0 || pos.Y < 0 || pos.X > ActualWidth || pos.Y > ActualHeight)
                DropOverlay.Visibility = Visibility.Collapsed;
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            string? droppedFolder = ExtractDroppedFolder(e);

            if (droppedFolder != null && DataContext is MainViewModel vm)
            {
                vm.SourceFolderPath = droppedFolder;
                vm.StatusText = string.Format(Res.VM_Selected, droppedFolder);
                vm.SelectedTabIndex = 0;
            }

            e.Effects = droppedFolder != null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void HeaderSelectAll_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is MainViewModel vm)
            {
                if (vm.AllFilesSelected != true)
                    vm.SelectAllFilesCommand.Execute(null);
                else
                    vm.SelectNoFilesCommand.Execute(null);
            }
            e.Handled = true;
        }

        private void CopySectionPaths_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not ReportSection section || section.Files.Count == 0)
                return;

            try
            {
                Clipboard.SetDataObject(string.Join(Environment.NewLine, section.Files), true);
                if (DataContext is MainViewModel vm)
                    vm.StatusText = string.Format(Res.VM_PathsCopied, section.Files.Count);
            }
            catch
            {
                // Clipboard contention with another process is non-fatal.
            }
            e.Handled = true;
        }

        /// <summary>Double-clicking a row previews its decoded text, except when the
        /// user is interacting with an inline editor (encoding combo or checkbox).</summary>
        private void FilesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is not DependencyObject source)
                return;

            bool onRow = false;
            var current = source;
            while (current != null)
            {
                if (current is ComboBox || current is ButtonBase)
                    return;
                if (current is DataGridRow)
                {
                    onRow = true;
                    break;
                }
                if (current is System.Windows.Controls.DataGrid)
                    break;

                current = current is Visual visual
                    ? VisualTreeHelper.GetParent(visual)
                    : LogicalTreeHelper.GetParent(current);
            }

            if (onRow && DataContext is MainViewModel vm && vm.PreviewSelectedCommand.CanExecute(null))
            {
                vm.PreviewSelectedCommand.Execute(null);
                e.Handled = true;
            }
        }

        /// <summary>Right-clicking a row selects that row before its context menu opens,
        /// so the highlighted row and the menu's target folder are always the same.</summary>
        private void FilesGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Right)
                return;

            var current = e.OriginalSource as DependencyObject;
            while (current != null)
            {
                if (current is DataGridRow row)
                {
                    row.Focus();
                    row.IsSelected = true;
                    if (DataContext is MainViewModel vm && row.Item is FileConversionItem item)
                        vm.SelectedFileItem = item;
                    return;
                }
                if (current is System.Windows.Controls.DataGrid)
                    return;

                current = current is Visual visual
                    ? VisualTreeHelper.GetParent(visual)
                    : LogicalTreeHelper.GetParent(current);
            }
        }
    }
}
