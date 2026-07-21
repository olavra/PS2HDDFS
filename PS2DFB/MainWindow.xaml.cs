using Microsoft.Win32;
using PS2DFB.Core.DiskAccess;
using PS2DFB.Core.Formats.Apa;
using PS2DFB.Core.Formats.Pfs;
using PS2DFB.Core.Formats.Ppaa;
using PS2DFB.Core.Models;
using PS2DFB.UI;
using PS2DFB.UI.ViewModels;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PS2DFB;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly MainViewModel _vm = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly DispatcherTimer _notifyTimer;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        ApplySettings();

        // Footer notifications auto-clear after a few seconds.
        _notifyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _notifyTimer.Tick += (_, _) => { _notifyTimer.Stop(); NotificationBar.Text = string.Empty; };

        // Group the content list into section headers (partition header vs filesystem).
        var view = CollectionViewSource.GetDefaultView(_vm.ContentItems);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Ps2FileEntry.Group)));

        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(_vm.StatusText))
                StatusBar.Text = _vm.StatusText;
            if (e.PropertyName == nameof(_vm.IsBusy))
                Spinner.Visibility = _vm.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        };

        _vm.ContentItems.CollectionChanged += (_, ce) =>
        {
            if (ce.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                ResetContentListHorizontalScroll();
        };

        _vm.RefreshDiskList();
        SelectLastUsedDisk();
    }

    // The GridView is wider than the card once all columns show; WPF's BringIntoView
    // (fired on selection) scrolls it to the item's far edge instead of the near one,
    // so every new listing opens scrolled to the right. Reset it to the left each time.
    private void ResetContentListHorizontalScroll()
    {
        if (FindVisualChild<ScrollViewer>(ContentList) is { } sv)
            sv.ScrollToLeftEnd();
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindVisualChild<T>(child) is { } found) return found;
        }
        return null;
    }

    // Re-selects the drive the user had open last session, if it's still present.
    private void SelectLastUsedDisk()
    {
        if (string.IsNullOrEmpty(_settings.LastDrivePath)) return;
        var disk = _vm.AvailableDisks.FirstOrDefault(d => d.DevicePath == _settings.LastDrivePath);
        if (disk is not null) DiskCombo.SelectedItem = disk;
    }

    // ── Window layout persistence ─────────────────────────────────────────────

    private void ApplySettings()
    {
        var s = _settings;
        if (s.Width > 300 && s.Height > 300) { Width = s.Width; Height = s.Height; }
        if (s.TreeColumnWidth   > 80) TreeColumn.Width   = new GridLength(s.TreeColumnWidth);
        if (s.DetailColumnWidth > 80) DetailColumn.Width = new GridLength(s.DetailColumnWidth);

        if (!double.IsNaN(s.Left) && !double.IsNaN(s.Top) && s.Width > 0 && OnScreen(s.Left, s.Top))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = s.Left;
            Top  = s.Top;
        }
        if (s.Maximized) WindowState = WindowState.Maximized;
    }

    private static bool OnScreen(double left, double top)
    {
        double minX = SystemParameters.VirtualScreenLeft;
        double minY = SystemParameters.VirtualScreenTop;
        double maxX = minX + SystemParameters.VirtualScreenWidth;
        double maxY = minY + SystemParameters.VirtualScreenHeight;
        return left >= minX - 100 && top >= minY - 20 && left < maxX - 100 && top < maxY - 40;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var b = WindowState == WindowState.Maximized ? RestoreBounds
                                                     : new Rect(Left, Top, Width, Height);
        _settings.Left      = b.Left;
        _settings.Top       = b.Top;
        _settings.Width     = b.Width;
        _settings.Height    = b.Height;
        _settings.Maximized = WindowState == WindowState.Maximized;
        _settings.TreeColumnWidth   = TreeColumn.ActualWidth;
        _settings.DetailColumnWidth = DetailColumn.ActualWidth;
        _settings.Save();
        base.OnClosing(e);
    }

    private void RefreshDisks_Click(object sender, RoutedEventArgs e)
    {
        DiskCombo.SelectedItem = null;
        _vm.RefreshDiskList();
    }

    private async void DiskCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DiskCombo.SelectedItem is PhysicalDiskInfo disk)
        {
            if (disk.Index != 99)   // don't remember one-off opened image files
            {
                _settings.LastDrivePath = disk.DevicePath;
                _settings.Save();
            }
            await _vm.OpenDiskAsync(disk);
        }
    }

    private async void OpenImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title  = "Open PS2 disk image",
            Filter = "Disk images (*.img;*.bin;*.raw)|*.img;*.bin;*.raw|All files|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var info = new PhysicalDiskInfo(dlg.FileName,
                System.IO.Path.GetFileName(dlg.FileName), 0, 99);
            await _vm.OpenDiskAsync(info);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Error opening image", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PartitionTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is TreeNodeViewModel node)
            await _vm.OnNodeSelectedAsync(node);
    }

    private async void TreeItem_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.Source is TreeViewItem { DataContext: TreeNodeViewModel node })
            await _vm.OnNodeExpandedAsync(node);
    }

    // WPF's TreeView doesn't move selection on a right-click by itself (only left-click
    // does) — without this, the context menu would act on whatever was last left-clicked
    // rather than the item under the cursor. PreviewMouseRightButtonDown *tunnels* from the
    // root down to the click target, and this EventSetter is on every TreeViewItem's style,
    // so it fires once per ancestor on the way down too (disk → group → partition) before it
    // ever reaches the row actually under the mouse. Only act on the innermost TreeViewItem —
    // otherwise an ancestor's handler runs first, selects itself, and marks the event Handled,
    // which stops it from ever tunnelling down to (and selecting) the real target row.
    private void TreeItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TreeViewItem item) return;
        if (FindAncestorTreeViewItem(e.OriginalSource as DependencyObject) != item) return;

        item.IsSelected = true;
        item.Focus();
        e.Handled = true;
    }

    private static TreeViewItem? FindAncestorTreeViewItem(DependencyObject? d)
    {
        while (d != null && d is not TreeViewItem) d = VisualTreeHelper.GetParent(d);
        return d as TreeViewItem;
    }

    private void ContentList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var entry = ContentList.SelectedItem as Ps2FileEntry;
        _vm.ShowEntryDetail(entry);
        UpdateInlinePreview(entry);
        Dispatcher.BeginInvoke(ResetContentListHorizontalScroll, DispatcherPriority.Loaded);
    }

    // Shows an inline preview (3D icon or image) at the top of the detail panel.
    private void UpdateInlinePreview(Ps2FileEntry? entry)
    {
        PreviewHost.Child = null;
        PreviewHost.Visibility = Visibility.Collapsed;
        if (entry is null) return;

        string ext = Path.GetExtension(entry.Name).ToLowerInvariant();
        bool isIcon  = ext is ".ico" or ".icn";
        bool isImage = ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif";
        if (!isIcon && !isImage) return;
        if (_vm.ReadEntryData(entry) is not { } data) return;

        UIElement? element = isIcon
            ? BuildIconPreview(data, FindSiblingIconSys())
            : BuildImageElement(data);

        if (element is null) return;
        PreviewHost.Child = element;
        PreviewHost.Visibility = Visibility.Visible;
    }

    private static UIElement BuildImageElement(byte[] data)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = new MemoryStream(data);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            return new Image { Source = bmp, Stretch = Stretch.Uniform, Margin = new Thickness(8) };
        }
        catch { return new TextBlock { Text = "Cannot render image" }; }
    }

    // Shows a transient message in the right side of the footer (instead of a modal).
    private void Notify(string message, bool isError = false)
    {
        NotificationBar.Text = message;
        NotificationBar.Foreground = ThemeBrush(
            isError ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush",
            isError ? "#E6E6E6" : "#9A9A9A");
        _notifyTimer.Stop();
        _notifyTimer.Start();
    }

    // ── Resource / file actions (PPAA resources and PFS files) ────────────────

    private async void ContentList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ContentList.SelectedItem is not Ps2FileEntry entry) return;

        if (entry.IsUp)                     { await _vm.NavigateUpAsync(); return; }
        if (entry.SourcePartition is { } p) { await _vm.OpenPartitionAsync(p); return; }
        if (entry.IsNavigableDir)           { await _vm.EnterDirectoryAsync(entry); return; }

        byte[]? data = _vm.ReadEntryData(entry);
        if (data is not null) ShowPreview(entry.Name, data);
    }

    private void PreviewResource_Click(object sender, RoutedEventArgs e)
    {
        if (ContentList.SelectedItem is Ps2FileEntry entry && _vm.ReadEntryData(entry) is { } data)
            ShowPreview(entry.Name, data);
        else
            Notify("Select a file (PPAA resource or PFS file) to preview.");
    }

    private void ExtractResource_Click(object sender, RoutedEventArgs e)
    {
        if (ContentList.SelectedItem is not Ps2FileEntry entry || _vm.ReadEntryData(entry) is not { } data)
        {
            Notify("Select a file (PPAA resource or PFS file) to extract.");
            return;
        }

        var dlg = new SaveFileDialog { Title = "Save file", FileName = entry.Name };
        if (dlg.ShowDialog() != true) return;

        try
        {
            File.WriteAllBytes(dlg.FileName, data);
            Notify($"Extracted {entry.Name}  ({data.Length:N0} bytes)");
        }
        catch (Exception ex)
        {
            Notify($"Extract failed: {ex.Message}", isError: true);
        }
    }

    private void ExtractAllResources_Click(object sender, RoutedEventArgs e)
    {
        // Everything extractable in the current view: PPAA resources + PFS/exFAT files.
        var files = _vm.ContentItems.Where(i => i.IsResource || i.IsPfsFile || i.IsExfatFile).ToList();
        if (files.Count == 0)
        {
            Notify("There are no files to extract here.");
            return;
        }

        var dlg = new OpenFolderDialog { Title = "Destination folder" };
        if (dlg.ShowDialog() != true) return;

        int ok = 0, failed = 0;
        foreach (var f in files)
        {
            try
            {
                byte[]? data = _vm.ReadEntryData(f);
                if (data is null) { failed++; continue; }
                File.WriteAllBytes(Path.Combine(dlg.FolderName, f.Name), data);
                ok++;
            }
            catch { failed++; }
        }
        Notify($"Extracted {ok} file(s)" + (failed > 0 ? $", {failed} failed" : "") + $" → {dlg.FolderName}",
               isError: failed > 0);
    }

    // ── Rename / delete (PFS write path — irreversible, real hardware) ─────────

    private void RenameFile_Click(object sender, RoutedEventArgs e) => BeginRename();

    private void ContentList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F2) { BeginRename(); e.Handled = true; }
    }

    private void BeginRename()
    {
        if (ContentList.SelectedItem is not Ps2FileEntry entry || !entry.IsPfsFile)
        {
            Notify("Select a PFS file to rename (folders aren't supported).");
            return;
        }
        entry.IsEditing = true;
    }

    // Inline rename box (swapped in for the name TextBlock via IsEditing, like Explorer):
    // Enter commits, Escape cancels, clicking away (LostFocus) commits — no confirmation
    // dialog, matching how Explorer itself renames.

    private void RenameBox_Loaded(object sender, RoutedEventArgs e)
    {
        var box = (TextBox)sender;
        box.Focus();
        box.SelectAll();
    }

    private async void RenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        var box = (TextBox)sender;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitRenameAsync(box);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (box.DataContext is Ps2FileEntry entry) entry.IsEditing = false;
        }
    }

    private async void RenameBox_LostFocus(object sender, RoutedEventArgs e) => await CommitRenameAsync((TextBox)sender);

    private async Task CommitRenameAsync(TextBox box)
    {
        if (box.DataContext is not Ps2FileEntry entry || !entry.IsEditing) return;
        entry.IsEditing = false; // guard against a re-entrant LostFocus once the box collapses

        string newName = box.Text.Trim();
        if (newName.Length == 0 || newName == entry.Name) return;

        var result = await _vm.RenameFileAsync(entry, newName);
        Notify(result.Status switch
        {
            PfsWriter.RenameStatus.Renamed        => $"Renamed to \"{newName}\".",
            PfsWriter.RenameStatus.NotFound       => "File not found (it may have changed).",
            PfsWriter.RenameStatus.NotAFile       => "Only files can be renamed.",
            PfsWriter.RenameStatus.AlreadyExists  => $"\"{newName}\" already exists here.",
            PfsWriter.RenameStatus.TooFragmented  => "No free space to grow the folder for the new name.",
            PfsWriter.RenameStatus.DirectoryFull  => "Folder is too fragmented to grow further.",
            _                                     => $"Rename failed: {result.Message}",
        }, isError: result.Status != PfsWriter.RenameStatus.Renamed);
    }

    private async void DeleteFile_Click(object sender, RoutedEventArgs e)
    {
        if (ContentList.SelectedItem is not Ps2FileEntry entry || !entry.IsPfsFile)
        {
            Notify("Select a PFS file to delete (folders aren't supported).");
            return;
        }

        var confirm = MessageBox.Show(
            $"Delete \"{entry.Name}\"  ({entry.SizeDisplay})?\n\n" +
            "This writes directly to the real PS2 hard drive. It cannot be undone.",
            "Delete from PS2 hard drive", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var result = await _vm.DeleteFileAsync(entry);
        Notify(result.Status switch
        {
            PfsWriter.DeleteStatus.Deleted       => $"Deleted \"{entry.Name}\".",
            PfsWriter.DeleteStatus.NotFound      => "File not found (it may have changed).",
            PfsWriter.DeleteStatus.NotAFile      => "Only files can be deleted.",
            PfsWriter.DeleteStatus.TooFragmented => "File uses indirect segments — not supported by this app.",
            _                                    => $"Delete failed: {result.Message}",
        }, isError: result.Status != PfsWriter.DeleteStatus.Deleted);
    }

    // ── Delete partition (APA write path — irreversible, real hardware) ────────

    private async void DeletePartitionTree_Click(object sender, RoutedEventArgs e)
    {
        if (PartitionTree.SelectedItem is not TreeNodeViewModel { Kind: NodeKind.Partition, Partition: { } p })
        {
            Notify("Select a partition to delete.");
            return;
        }
        await ConfirmAndDeletePartitionAsync(p);
    }

    private async void DeletePartitionList_Click(object sender, RoutedEventArgs e)
    {
        if (ContentList.SelectedItem is not Ps2FileEntry { SourcePartition: { } p })
        {
            Notify("Select a partition to delete.");
            return;
        }
        await ConfirmAndDeletePartitionAsync(p);
    }

    private async Task ConfirmAndDeletePartitionAsync(Ps2Partition partition)
    {
        if (partition.IsExfat)
        {
            Notify("exFAT partitions aren't part of the APA table and can't be deleted here.");
            return;
        }
        if (partition.IsSub)
        {
            Notify("Sub-partitions are removed together with their main partition — select that one instead.");
            return;
        }

        string subsNote = partition.SubEntries.Count > 0
            ? $"\n\nIncludes {partition.SubEntries.Count} sub-partition(s), which will be removed together with it."
            : "";

        var confirm = MessageBox.Show(
            $"Delete partition \"{partition.DisplayName}\"  ({partition.TypeDisplay}, {partition.SizeDisplay})?\n\n" +
            "This removes it from the APA partition table on the real PS2 hard drive. It cannot be undone." +
            subsNote +
            "\n\nBack up the drive first if you haven't.",
            "Delete partition — PS2 hard drive", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var result = await _vm.DeletePartitionAsync(partition);
        Notify(result.Status switch
        {
            ApaWriter.DeleteStatus.Deleted        => $"Deleted \"{partition.DisplayName}\"" + (result.PartitionsRemoved > 1 ? $" (+{result.PartitionsRemoved - 1} sub-partition(s))." : "."),
            ApaWriter.DeleteStatus.NotFound        => "Partition not found (the table may have changed).",
            ApaWriter.DeleteStatus.Protected       => result.Message ?? "This partition can't be deleted.",
            ApaWriter.DeleteStatus.IsSubPartition  => result.Message ?? "Sub-partitions can't be deleted directly.",
            _                                      => $"Delete failed: {result.Message}",
        }, isError: result.Status != ApaWriter.DeleteStatus.Deleted);
    }

    // ── Drag-drop upload (PFS write path — irreversible, real hardware) ────────

    private void ContentList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _vm.CanUploadHere && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void ContentList_Drop(object sender, DragEventArgs e)
    {
        // In practice this only fires when the app isn't running elevated: Windows (UIPI)
        // blocks OLE drag-drop from a non-elevated source (Explorer) into an elevated
        // window, and this app requires admin for raw disk access. Kept anyway — harmless,
        // and works if the app is ever run without elevation. UploadFiles_Click (a normal
        // file-picker dialog, unaffected by UIPI) is the reliable path.
        if (!_vm.CanUploadHere || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;

        var allPaths = (string[])e.Data.GetData(DataFormats.FileDrop)!;
        var files = allPaths.Where(File.Exists).ToList();
        int skippedFolders = allPaths.Length - files.Count;

        if (files.Count == 0)
        {
            Notify(skippedFolders > 0 ? "Only whole files can be uploaded (no folders)." : "Nothing to upload.");
            return;
        }

        await ConfirmAndUploadAsync(files, skippedFolders);
    }

    private void UploadFiles_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanUploadHere)
        {
            Notify("Open a PFS folder first (partition root or a subfolder) to upload into it.");
            return;
        }

        var dlg = new OpenFileDialog { Title = "Select file(s) to upload", Multiselect = true };
        if (dlg.ShowDialog() != true) return;

        _ = ConfirmAndUploadAsync(dlg.FileNames.ToList(), skippedFolders: 0);
    }

    private async Task ConfirmAndUploadAsync(List<string> files, int skippedFolders)
    {
        long totalBytes = files.Sum(f => new FileInfo(f).Length);
        string fileList = string.Join("\n", files.Take(10).Select(Path.GetFileName));
        if (files.Count > 10) fileList += $"\n… and {files.Count - 10} more";

        string message =
            $"Upload {files.Count} file(s)  ({FormatBytes(totalBytes)}) into this PFS folder?\n\n" +
            fileList +
            (skippedFolders > 0 ? $"\n\n({skippedFolders} folder(s) skipped — not supported.)" : "") +
            "\n\nThis writes directly to the real PS2 hard drive. It cannot be undone.\n" +
            "Back up the drive first if you haven't.";

        var confirm = MessageBox.Show(message, "Upload to PS2 hard drive", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var tally = await _vm.UploadFilesAsync(files);

        var parts = new List<string>();
        if (tally.Created > 0)       parts.Add($"{tally.Created} uploaded");
        if (tally.AlreadyExists > 0) parts.Add($"{tally.AlreadyExists} already existed");
        if (tally.TooFragmented > 0) parts.Add($"{tally.TooFragmented} too fragmented");
        if (tally.DirectoryFull > 0) parts.Add($"{tally.DirectoryFull} directory full");
        if (tally.Failed > 0)        parts.Add($"{tally.Failed} failed");

        Notify(parts.Count > 0 ? string.Join(", ", parts) : "Nothing uploaded.",
               isError: tally.Created == 0);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):0.#} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):0.#} MB";
        if (bytes >= 1L << 10) return $"{bytes / (double)(1L << 10):0.#} KB";
        return $"{bytes} B";
    }

    // ── Preview window (built in code to avoid an extra XAML file) ─────────────

    private void ShowPreview(string name, byte[] data)
    {
        string ext = Path.GetExtension(name).ToLowerInvariant();

        object content;
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif")
            content = BuildStandardImagePreview(data);
        else if (ext is ".ico" or ".icn")
            content = BuildIconPreview(data, FindSiblingIconSys());
        else if (name.Equals("icon.sys", StringComparison.OrdinalIgnoreCase))
            content = BuildTextPreview(IconSys.Parse(data)?.ToDisplayText() ?? AsText(data));
        else if (ext is ".cnf" or ".txt" or ".xml" or ".sys" or ".cht" or ".cfg" or ".lng" or ".yaml" or ".yml")
            content = BuildTextPreview(AsText(data));
        else
            content = BuildTextPreview(HexDump(data, 2048));

        var win = new Window
        {
            Title   = $"Preview — {name}  ({data.Length:N0} bytes)",
            Width   = 520,
            Height  = 560,
            Owner   = this,
            Background = ThemeBrush("ApplicationBackgroundBrush", "#1B1B1B"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = content,
        };
        win.ShowDialog();
    }

    // Resolves a WPF-UI theme brush, falling back to a hex colour if the key is absent.
    private Brush ThemeBrush(string key, string fallbackHex) =>
        TryFindResource(key) as Brush ?? (Brush)new BrushConverter().ConvertFromString(fallbackHex)!;

    private UIElement BuildStandardImagePreview(byte[] data)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = new MemoryStream(data);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();

            var image = new Image
            {
                Source = bmp,
                MaxWidth = 460, MaxHeight = 440,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(16),
            };
            var caption = new TextBlock
            {
                Text = $"{bmp.PixelWidth}×{bmp.PixelHeight}",
                Foreground = ThemeBrush("TextFillColorSecondaryBrush", "#9A9A9A"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 12),
            };
            var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center,
                                         VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(image);
            panel.Children.Add(caption);
            return panel;
        }
        catch (Exception ex)
        {
            return BuildTextPreview($"Could not decode the image: {ex.Message}\n\n" + HexDump(data, 512));
        }
    }

    private IconSysInfo? FindSiblingIconSys()
    {
        var entry = _vm.ContentItems.FirstOrDefault(i => i.Name.Equals("icon.sys", StringComparison.OrdinalIgnoreCase));
        return entry is not null && _vm.ReadEntryData(entry) is { } bytes ? IconSys.Parse(bytes) : null;
    }

    private UIElement BuildIconPreview(byte[] data, IconSysInfo? sys)
    {
        var mesh = Ps2Icon.DecodeMesh(data);
        var tex  = Ps2Icon.Decode(data);

        // Full 3D preview when the geometry parses; otherwise fall back to the flat texture.
        if (mesh is not null)
            return new Icon3DView(mesh, tex, sys);

        if (tex is null)
            return BuildTextPreview("Could not decode the icon.\n" +
                                    "(The resource can still be extracted with \"Extract to file…\".)\n\n" +
                                    HexDump(data, 512));

        var bmp = BitmapSource.Create(tex.Width, tex.Height, 96, 96,
            PixelFormats.Bgra32, null, tex.Bgra, tex.Stride);
        var image = new Image { Source = bmp, Width = 256, Height = 256, Margin = new Thickness(20) };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        var caption = new TextBlock
        {
            Text = "128×128 texture (3D mesh unavailable).",
            Foreground = ThemeBrush("TextFillColorSecondaryBrush", "#9A9A9A"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12),
        };
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center,
                                     VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(image);
        panel.Children.Add(caption);
        return panel;
    }

    private UIElement BuildTextPreview(string text) => new ScrollViewer
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Content = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = ThemeBrush("ApplicationBackgroundBrush", "#1B1B1B"),
            Foreground = ThemeBrush("TextFillColorPrimaryBrush", "#E6E6E6"),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Padding = new Thickness(12),
            TextWrapping = TextWrapping.NoWrap,
        },
    };

    private static string AsText(byte[] d) => Encoding.UTF8.GetString(d).Replace("\0", "");

    private static string HexDump(byte[] d, int max)
    {
        int n = Math.Min(d.Length, max);
        var sb = new StringBuilder();
        for (int row = 0; row < n; row += 16)
        {
            sb.Append($"{row:X4}: ");
            var ascii = new StringBuilder();
            for (int c = 0; c < 16; c++)
            {
                if (row + c < n)
                {
                    byte b = d[row + c];
                    sb.Append($"{b:X2} ");
                    ascii.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
                }
                else sb.Append("   ");
            }
            sb.Append(' ').Append(ascii).Append('\n');
        }
        if (d.Length > max) sb.Append($"\n… ({d.Length - max:N0} more bytes)");
        return sb.ToString();
    }
}
