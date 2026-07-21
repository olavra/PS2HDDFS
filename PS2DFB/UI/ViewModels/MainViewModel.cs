using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PS2DFB.Core.DiskAccess;
using PS2DFB.Core.Formats.Apa;
using PS2DFB.Core.Formats.Exfat;
using PS2DFB.Core.Formats.Mbr;
using PS2DFB.Core.Formats.Pfs;
using PS2DFB.Core.Formats.Ppaa;
using PS2DFB.Core.Models;
using System.Collections.ObjectModel;

namespace PS2DFB.UI.ViewModels;

public partial class MainViewModel : ObservableObject
{
    [ObservableProperty] private string _statusText = "Select a drive to begin.";
    [ObservableProperty] private bool   _isBusy;
    [ObservableProperty] private string _detailText = string.Empty;

    public ObservableCollection<PhysicalDiskInfo>  AvailableDisks { get; } = new();
    public ObservableCollection<TreeNodeViewModel>  TreeNodes     { get; } = new();
    public RangeObservableCollection<Ps2FileEntry>  ContentItems  { get; } = new();

    private IDiskReader? _disk;
    private ApaReader?   _apa;
    private Ps2Disk?     _currentDisk;
    private PhysicalDiskInfo? _currentDiskInfo;

    // ── Filesystem navigation state ────────────────────────────────────────────
    private Ps2Partition? _currentPartition;
    private PfsVolume?    _pfs;                                   // mounted volume (if PFS)
    private ExfatVolume?  _exfat;                                 // mounted volume (if exFAT, APA-Jail)
    private readonly List<Ps2FileEntry> _ppaaCache = new();      // PPAA resources of current partition
    private readonly List<Ps2FileEntry> _navStack = new();       // current directory path (PFS or exFAT)
    private string _partitionDetailText = string.Empty;         // detail shown when no entry is selected
    private string _exfatScanDiag = string.Empty;               // APA-Jail MBR/exFAT scan trace (shown in disk detail)
    private bool   _syncingTree;                                 // guards tree<->content selection feedback
    private CancellationTokenSource? _navCts;                   // cancels the in-flight directory read on a new navigation

    /// <summary>
    /// Cancels any directory read still running and returns a fresh token for the new
    /// navigation. The heavy disk work runs on a background thread; superseded reads throw
    /// <see cref="OperationCanceledException"/> and never touch the UI or _navStack.
    /// </summary>
    private CancellationToken BeginNavigation()
    {
        _navCts?.Cancel();
        _navCts?.Dispose();
        _navCts = new CancellationTokenSource();
        return _navCts.Token;
    }

    // ── Disk enumeration ──────────────────────────────────────────────────────

    public void RefreshDiskList()
    {
        AvailableDisks.Clear();
        foreach (var d in DiskEnumerator.GetPhysicalDisks())
            AvailableDisks.Add(d);
    }

    // ── Open disk ────────────────────────────────────────────────────────────

    [RelayCommand]
    public async Task OpenDiskAsync(PhysicalDiskInfo diskInfo)
    {
        if (diskInfo is null) return;
        IsBusy = true;
        StatusText = $"Opening {diskInfo.FriendlyName}…";
        TreeNodes.Clear();
        ContentItems.Clear();
        DetailText = string.Empty;
        _currentDiskInfo = diskInfo;

        try
        {
            _disk?.Dispose();
            _disk = await Task.Run(() => RawDiskReader.Open(diskInfo.DevicePath));
            _apa  = new ApaReader(_disk);

            _currentDisk = new Ps2Disk
            {
                PhysicalPath = diskInfo.DevicePath,
                DisplayName  = $"Drive {diskInfo.Index} – {diskInfo.FriendlyName} ({DiskEnumerator.FormatSize(diskInfo.SizeBytes)})",
                TotalBytes   = diskInfo.SizeBytes,
            };

            StatusText = "Reading APA partition table…";
            List<Ps2Partition> partitions = await Task.Run(() => _apa.ReadPartitionTable());

            _currentDisk.IsApaFormatted = partitions.Any(p => p.Name == "__mbr");

            if (!_currentDisk.IsApaFormatted)
            {
                StatusText = "⚠️ No APA (PS2) format detected on this disk.";
                IsBusy = false;
                return;
            }

            // Read HDL game headers
            await Task.Run(() =>
            {
                foreach (var p in partitions.Where(p => p.Type == ApaConstants.TypeHdl && !p.IsSub))
                {
                    try
                    {
                        var hdl = _apa.TryReadHdlHeader(p);
                        if (hdl is null) continue;
                        p.GameTitle   = hdl.Value.GetGameName();
                        p.GameStartup = hdl.Value.GetStartup();
                        p.DiscType    = hdl.Value.DiscType switch
                        {
                            0x10 => "PS2 CD",
                            0x14 => "PS2 DVD",
                            0x15 => "PS2 DVD Dual-Layer",
                            _    => $"0x{hdl.Value.DiscType:X2}",
                        };
                    }
                    catch { }
                }
            });

            // APA-Jail: surface the exFAT filesystem partition(s) from the MBR table
            // alongside the APA partitions (PSBBN Definitive Project layout).
            StatusText = "Scanning for exFAT (APA-Jail)…";
            List<Ps2Partition> exfatParts = await Task.Run(() => DetectExfatPartitions());
            partitions.AddRange(exfatParts);

            _currentDisk.Partitions.AddRange(partitions);

            // Build tree: HDD → { APA table, exFAT table } → partitions.
            // The two groups mirror the APA-Jail duality (APA partition table vs MBR/exFAT).
            var diskNode = new TreeNodeViewModel(_currentDisk);

            var apaPartitions = partitions.Where(p => !p.IsSub && !p.IsExfat)
                                          .OrderBy(p => UnderscoreFirst(p.DisplayName))
                                          .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                                          .ToList();
            var exfatPartitions = partitions.Where(p => p.IsExfat)
                                            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                                            .ToList();

            static TreeNodeViewModel BuildPartitionNode(Ps2Partition p)
            {
                var node = new TreeNodeViewModel(p);
                if (p.IsExfat || p.Type is ApaConstants.TypePfs or ApaConstants.TypeHdl)
                    node.Children.Add(TreeNodeViewModel.Dummy());
                return node;
            }

            if (apaPartitions.Count > 0)
            {
                var apaGroup = new TreeNodeViewModel("APA", "🗄️", NodeKind.Group);
                foreach (var p in apaPartitions) apaGroup.Children.Add(BuildPartitionNode(p));
                apaGroup.IsExpanded = false;
                diskNode.Children.Add(apaGroup);
            }
            if (exfatPartitions.Count > 0)
            {
                var exGroup = new TreeNodeViewModel("exFAT", "📦", NodeKind.Group);
                foreach (var p in exfatPartitions) exGroup.Children.Add(BuildPartitionNode(p));
                exGroup.IsExpanded = false;
                diskNode.Children.Add(exGroup);
            }

            diskNode.IsExpanded = true;
            TreeNodes.Add(diskNode);

            int gameCount  = partitions.Count(p => p.Category == PartitionCategory.Game && !p.IsSub);
            int exfatCount = partitions.Count(p => p.IsExfat);
            StatusText = $"{partitions.Count(p => !p.IsSub)} partitions · {gameCount} games"
                       + (exfatCount > 0 ? $" · {exfatCount} exFAT" : "");
        }
        catch (Exception ex)
        {
            StatusText = $"Error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ── Tree node selected ───────────────────────────────────────────────────

    public async Task OnNodeSelectedAsync(TreeNodeViewModel node)
    {
        if (_syncingTree) return;   // selection driven programmatically by tree sync

        ContentItems.Clear();
        DetailText = string.Empty;

        switch (node.Kind)
        {
            case NodeKind.Disk when node.Disk is { } disk:
                ShowDiskContent(disk);
                break;

            case NodeKind.Group:
                ShowGroupContent(node);
                break;

            case NodeKind.Partition when node.Partition is { } partition:
                await ShowPartitionContentAsync(partition);
                break;

            case NodeKind.Directory when node.Directory is { } dir:
                if (node.OwnerPartition is { } owner && dir.IsNavigableDir)
                    await OpenDirectoryFromTreeAsync(owner, node);
                else
                    StatusText = dir.Name;
                break;
        }
    }

    public Task OnNodeExpandedAsync(TreeNodeViewModel node) => LoadTreeChildrenAsync(node);

    /// <summary>Opens a partition row double-clicked in the file browser (disk/group view) and syncs the tree.</summary>
    public async Task OpenPartitionAsync(Ps2Partition partition)
    {
        await ShowPartitionContentAsync(partition);
        await SyncTreeToCurrentAsync();
    }

    /// <summary>Lazily loads the sub-directories of a partition or directory tree node.</summary>
    private async Task LoadTreeChildrenAsync(TreeNodeViewModel node)
    {
        if (node.Kind is not (NodeKind.Partition or NodeKind.Directory)) return;
        if (!node.HasDummyChild) return;                       // already loaded (or leaf)
        if ((node.Partition ?? node.OwnerPartition) is not { } partition) return;

        node.IsLoading = true;
        try
        {
            List<(Ps2FileEntry Entry, bool HasSubdirs)> dirs = await Task.Run(() =>
            {
                List<Ps2FileEntry> entries;
                Func<Ps2FileEntry, bool> hasSubdirs;
                if (partition.IsExfat)
                {
                    var vol = new ExfatVolume(_disk!, partition);
                    if (!vol.Mount()) return new List<(Ps2FileEntry, bool)>();
                    entries = node.Kind == NodeKind.Partition
                        ? vol.ListRoot()
                        : vol.ListDirectory(node.Directory!.InodeBlock, node.Directory!.ExfatContiguous, node.Directory!.Size);
                    hasSubdirs = d => vol.ListDirectory(d.InodeBlock, d.ExfatContiguous, d.Size).Any(x => x.IsDirectory);
                }
                else
                {
                    var pfs = new PfsVolume(_disk!, partition);
                    if (!pfs.Mount()) return new List<(Ps2FileEntry, bool)>();
                    entries = node.Kind == NodeKind.Partition
                        ? pfs.ListRoot()
                        : pfs.ListDirectory(node.Directory!.SubPart, node.Directory!.InodeBlock);
                    hasSubdirs = d => pfs.ListDirectory(d.SubPart, d.InodeBlock).Any(x => x.IsDirectory);
                }
                return entries.Where(e => e.IsDirectory)
                              .OrderBy(e => UnderscoreFirst(e.Name))
                              .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                              .Select(e => (e, hasSubdirs(e)))
                              .ToList();
            });

            node.Children.Clear();
            foreach (var (e, hasSubdirs) in dirs)
            {
                var child = new TreeNodeViewModel(e) { OwnerPartition = partition, Parent = node };
                if (hasSubdirs)
                    child.Children.Add(TreeNodeViewModel.Dummy());   // allow deeper expansion
                node.Children.Add(child);
            }
        }
        catch (Exception ex)
        {
            node.Children.Clear();
            node.Children.Add(new TreeNodeViewModel(new Ps2FileEntry { Name = $"(error: {ex.Message})" }));
        }
        finally
        {
            node.IsLoading = false;
        }
    }

    /// <summary>Expands the tree along the current PFS path and selects the open folder.</summary>
    private async Task SyncTreeToCurrentAsync()
    {
        if (_currentPartition is null || TreeNodes.Count == 0) return;
        // Partitions live under the APA/exFAT group nodes (fall back to direct children).
        var group = TreeNodes[0].Children.FirstOrDefault(n =>
            n.Kind == NodeKind.Group && n.Children.Any(c => ReferenceEquals(c.Partition, _currentPartition)));
        var partNode = (group?.Children ?? TreeNodes[0].Children)
            .FirstOrDefault(n => ReferenceEquals(n.Partition, _currentPartition));
        if (partNode is null) return;
        if (group is not null) group.IsExpanded = true;   // reveal it when opened from the file browser

        _syncingTree = true;
        try
        {
            await LoadTreeChildrenAsync(partNode);
            var cursor = partNode;

            foreach (var step in _navStack)
            {
                var child = cursor.Children.FirstOrDefault(c =>
                    c.Directory is { } d && d.SubPart == step.SubPart && d.InodeBlock == step.InodeBlock);
                if (child is null) break;
                cursor.IsExpanded = true;
                await LoadTreeChildrenAsync(child);
                cursor = child;
            }

            // Select the opened node itself, but don't expand it — selecting must not
            // auto-expand a folder's own children (only its ancestors, above).
            cursor.IsSelected = true;
        }
        finally
        {
            _syncingTree = false;
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Lists the partitions belonging to an APA/exFAT group node.</summary>
    private void ShowGroupContent(TreeNodeViewModel group)
    {
        ContentItems.Clear();
        int count = 0;
        foreach (var child in group.Children)
        {
            if (child.Partition is not { } p) continue;
            ContentItems.Add(new Ps2FileEntry
            {
                Name        = $"{p.DisplayName}  ({p.TypeDisplay})",
                IsDirectory = true,
                Size        = p.SizeBytes,
                SourcePartition = p,
            });
            count++;
        }
        DetailText = _partitionDetailText =
            $"Group:      {group.Header}\nPartitions: {count}\n\n" +
            "A partition table on this disk. Expand it in the tree to browse its partitions.";
        StatusText = $"{group.Header}  ·  {count} partition(s)";
    }

    private void ShowDiskContent(Ps2Disk disk)
    {
        foreach (var p in disk.Partitions.Where(p => !p.IsSub))
        {
            ContentItems.Add(new Ps2FileEntry
            {
                Name        = p.DisplayName,
                IsDirectory = true,
                Size        = p.SizeBytes,
                SourcePartition = p,
            });
        }
        string detail = BuildDiskDetail(disk);
        if (!string.IsNullOrEmpty(_exfatScanDiag))
            detail += "\n── APA-Jail / exFAT scan ──\n" + _exfatScanDiag;
        DetailText = _partitionDetailText = detail;
        StatusText = $"{disk.Partitions.Count(p => !p.IsSub)} partitions  ·  {DiskEnumerator.FormatSize(disk.TotalBytes)}";
    }

    private async Task ShowPartitionContentAsync(Ps2Partition partition)
    {
        var ct = BeginNavigation();
        IsBusy = true;
        StatusText = $"Reading {partition.Name}…";

        try
        {
            _currentPartition = partition;
            _navStack.Clear();
            _ppaaCache.Clear();
            _pfs = null;
            _exfat = null;
            DetailText = BuildPartitionDetail(partition);

            if (partition.IsExfat)
            {
                // APA-Jail exFAT partition: no PPAA / no PFS — mount exFAT directly.
                _exfat = new ExfatVolume(_disk!, partition);
                bool exOk = await Task.Run(() => _exfat.Mount(), ct);
                if (exOk)
                    DetailText += "\n── File system (exFAT) ──\n" + _exfat.DiagnosticInfo;
                else
                    _exfat = null;

                _partitionDetailText = DetailText;
                await RenderPathAsync(new List<Ps2FileEntry>(), ct);
                return;
            }

            // PPAA ("res") icon/resource area — independent of the filesystem.
            var (resources, ppaaDiag) = await Task.Run(() => ReadPpaa(partition), ct);
            foreach (var r in resources)
                _ppaaCache.Add(new Ps2FileEntry { Name = r.Name, Size = r.Size, ResourceData = r.Data });
            if (resources.Count > 0)
                DetailText += "\n── Partition Header (PPAA) ──\n" + ppaaDiag;

            // Mount PFS if this partition has one (any type; mount fails cleanly otherwise).
            _pfs = new PfsVolume(_disk!, partition);
            bool mounted = await Task.Run(() => _pfs.Mount(), ct);
            if (mounted)
                DetailText += "\n── File system (PFS) ──\n" + _pfs.DiagnosticInfo;
            else
                _pfs = null;

            _partitionDetailText = DetailText;   // restored when no entry is selected
            await RenderPathAsync(new List<Ps2FileEntry>(), ct);
        }
        catch (OperationCanceledException) { /* superseded by a newer navigation */ }
        catch (Exception ex)
        {
            StatusText = $"Error: {ex.Message}";
            DetailText += $"\n\nError: {ex.Message}";
        }
        finally
        {
            if (!ct.IsCancellationRequested) IsBusy = false;
        }
    }

    // ── PFS navigation ─────────────────────────────────────────────────────────

    /// <summary>True while browsing a mounted PFS directory (root or subfolder) — the drag-drop upload drop target.</summary>
    public bool CanUploadHere => _pfs is not null;

    public readonly record struct UploadTally(int Created, int AlreadyExists, int TooFragmented, int DirectoryFull, int Failed);

    /// <summary>
    /// Uploads local files into the currently browsed PFS directory (drag-drop). Bounded,
    /// safety-first write path — see <see cref="PfsWriter"/>. Refreshes the current
    /// directory listing on completion so newly-created files appear.
    /// </summary>
    public async Task<UploadTally> UploadFilesAsync(IEnumerable<string> localPaths)
    {
        if (_pfs is null) return default;

        var (targetSub, targetInode) = CurrentPfsDir();

        int created = 0, existed = 0, tooFragmented = 0, dirFull = 0, failed = 0;
        IsBusy = true;
        try
        {
            foreach (var path in localPaths)
            {
                try
                {
                    byte[] bytes = await Task.Run(() => System.IO.File.ReadAllBytes(path));
                    string name = System.IO.Path.GetFileName(path);
                    var pfs = _pfs;
                    var result = await Task.Run(() => pfs!.TryCreateFile(targetSub, targetInode, name, bytes));
                    switch (result.Status)
                    {
                        case PfsWriter.UploadStatus.Created:        created++;       break;
                        case PfsWriter.UploadStatus.AlreadyExists:  existed++;       break;
                        case PfsWriter.UploadStatus.TooFragmented:  tooFragmented++; break;
                        case PfsWriter.UploadStatus.DirectoryFull:  dirFull++;       break;
                        default:                                   failed++;        break;
                    }
                }
                catch { failed++; }
            }

            if (created > 0)
                await RenderPathAsync(new List<Ps2FileEntry>(_navStack), CancellationToken.None);
        }
        finally { IsBusy = false; }

        return new UploadTally(created, existed, tooFragmented, dirFull, failed);
    }

    private (byte Sub, uint Inode) CurrentPfsDir() =>
        _navStack.Count == 0 ? (_pfs!.RootSubpart, _pfs!.RootInode) : (_navStack[^1].SubPart, _navStack[^1].InodeBlock);

    /// <summary>Deletes a PFS file (not a folder) from the currently browsed directory. Refreshes the view on success.</summary>
    internal async Task<PfsWriter.DeleteResult> DeleteFileAsync(Ps2FileEntry entry)
    {
        if (_pfs is null || !entry.IsPfsFile)
            return new PfsWriter.DeleteResult(PfsWriter.DeleteStatus.Error, "Not a PFS file.");

        var (sub, inode) = CurrentPfsDir();
        IsBusy = true;
        try
        {
            var pfs = _pfs;
            var result = await Task.Run(() => pfs!.TryDeleteFile(sub, inode, entry.Name));
            if (result.Status == PfsWriter.DeleteStatus.Deleted)
                await RenderPathAsync(new List<Ps2FileEntry>(_navStack), CancellationToken.None);
            return result;
        }
        finally { IsBusy = false; }
    }

    /// <summary>Renames a PFS file (not a folder) in the currently browsed directory. Refreshes the view on success.</summary>
    internal async Task<PfsWriter.RenameResult> RenameFileAsync(Ps2FileEntry entry, string newName)
    {
        if (_pfs is null || !entry.IsPfsFile)
            return new PfsWriter.RenameResult(PfsWriter.RenameStatus.Error, "Not a PFS file.");

        var (sub, inode) = CurrentPfsDir();
        IsBusy = true;
        try
        {
            var pfs = _pfs;
            var result = await Task.Run(() => pfs!.TryRenameFile(sub, inode, entry.Name, newName));
            if (result.Status == PfsWriter.RenameStatus.Renamed)
                await RenderPathAsync(new List<Ps2FileEntry>(_navStack), CancellationToken.None);
            return result;
        }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// Deletes a partition from the APA table (unlink from the doubly-linked list, relink
    /// neighbours, recompute checksums — see <see cref="ApaWriter"/>). exFAT partitions
    /// (APA-Jail) aren't APA table entries and aren't supported here. On success, the whole
    /// disk is re-opened so the tree/content reflect the new table instead of a stale copy.
    /// </summary>
    internal async Task<ApaWriter.DeleteResult> DeletePartitionAsync(Ps2Partition partition)
    {
        if (partition.IsExfat)
            return new ApaWriter.DeleteResult(ApaWriter.DeleteStatus.Error, Message: "exFAT partitions aren't part of the APA table and can't be deleted here.");
        if (_disk is null)
            return new ApaWriter.DeleteResult(ApaWriter.DeleteStatus.Error, Message: "No disk open.");
        if (_disk is not IDiskWriter writer)
            return new ApaWriter.DeleteResult(ApaWriter.DeleteStatus.Error, Message: "Disk was not opened for writing.");

        IsBusy = true;
        try
        {
            var disk = _disk;
            var result = await Task.Run(() => new ApaWriter(disk, writer).DeletePartition(partition));
            if (result.Status == ApaWriter.DeleteStatus.Deleted && _currentDiskInfo is not null)
                await OpenDiskAsync(_currentDiskInfo);   // table changed on disk — reload from scratch
            return result;
        }
        finally { IsBusy = false; }
    }

    /// <summary>Reads the raw bytes behind an entry — a PPAA resource, a PFS file or an exFAT file.</summary>
    public byte[]? ReadEntryData(Ps2FileEntry e)
    {
        if (e.IsResource) return e.ResourceData;
        if (e.IsExfatFile && _exfat is not null) return _exfat.ReadFile(e.InodeBlock, e.ExfatContiguous, e.Size);
        if (e.IsPfsFile && _pfs is not null) return _pfs.ReadFile(e.SubPart, e.InodeBlock);
        return null;
    }

    /// <summary>Enters a sub-directory (from a double-click on a directory row).</summary>
    public async Task EnterDirectoryAsync(Ps2FileEntry dir)
    {
        if ((_pfs is null && _exfat is null) || !dir.IsNavigableDir) return;
        // Ignore a repeat of the folder we are already in (e.g. a deferred tree-selection echo).
        if (_navStack.Count > 0 &&
            _navStack[^1].SubPart == dir.SubPart && _navStack[^1].InodeBlock == dir.InodeBlock)
            return;

        await NavigateToAsync(new List<Ps2FileEntry>(_navStack) { dir });
    }

    /// <summary>Opens a directory selected in the left tree, at its absolute path.</summary>
    public async Task OpenDirectoryFromTreeAsync(Ps2Partition partition, TreeNodeViewModel dirNode)
    {
        if (dirNode.Directory is not { IsNavigableDir: true }) return;
        if (!ReferenceEquals(_currentPartition, partition))
            await ShowPartitionContentAsync(partition);   // mounts + shows root
        // A tree node has a fixed absolute path — rebuild it instead of appending to the
        // current directory, otherwise clicking sibling folders keeps stacking the path.
        // Don't re-sync the tree: the node is already selected, and syncing would force it
        // to expand — selecting a node in the outliner must not auto-expand it.
        await NavigateToAsync(BuildNavPath(dirNode), syncTree: false);
    }

    /// <summary>Goes up one level in the PFS tree (from the ".." row).</summary>
    public async Task NavigateUpAsync()
    {
        if (_navStack.Count == 0) return;
        await NavigateToAsync(_navStack.Take(_navStack.Count - 1).ToList());
    }

    /// <summary>
    /// Renders an absolute navigation path, cancelling any in-flight read. When
    /// <paramref name="syncTree"/> is set (navigation started from the file browser), the
    /// tree is expanded and selected to reveal the target; a tree-driven navigation passes
    /// false so that merely selecting a node does not auto-expand it.
    /// </summary>
    private async Task NavigateToAsync(List<Ps2FileEntry> target, bool syncTree = true)
    {
        var ct = BeginNavigation();
        IsBusy = true;
        try
        {
            await RenderPathAsync(target, ct);   // commits _navStack + content only on success
            if (syncTree) await SyncTreeToCurrentAsync();
        }
        catch (OperationCanceledException) { /* superseded by a newer navigation */ }
        finally { if (!ct.IsCancellationRequested) IsBusy = false; }
    }

    /// <summary>Walks a directory node up to its partition, yielding the root→node path.</summary>
    private static List<Ps2FileEntry> BuildNavPath(TreeNodeViewModel dirNode)
    {
        var path = new List<Ps2FileEntry>();
        for (var n = dirNode; n is { Kind: NodeKind.Directory, Directory: { } d }; n = n.Parent)
            path.Add(d);
        path.Reverse();
        return path;
    }

    /// <summary>
    /// Shows metadata for the selected content entry in the detail panel, or restores
    /// the partition/disk detail when nothing selectable is selected.
    /// </summary>
    public void ShowEntryDetail(Ps2FileEntry? e)
    {
        if (e is null || e.IsUp || (!e.IsResource && !e.IsPfsFile && !e.IsExfatFile && !e.IsNavigableDir))
        {
            DetailText = _partitionDetailText;
            return;
        }

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Name:      {e.Name}");
        sb.AppendLine($"Type:      {e.TypeDisplay}");
        if (!e.IsDirectory)
            sb.AppendLine($"Size:      {e.SizeDisplay}  ({e.Size:N0} bytes)");
        if (e.Modified != DateTime.MinValue)
            sb.AppendLine($"Modified:  {e.Modified:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();
        if (e.IsResource)
            sb.AppendLine("Source:    Partition header (PPAA) resource");
        else if (e.IsExfatEntry)
            sb.AppendLine($"Source:    exFAT (first cluster {e.InodeBlock})");
        else if (e.InodeBlock != 0)
            sb.AppendLine($"Source:    PFS inode {e.InodeBlock} (subpart {e.SubPart})");

        if (!e.IsDirectory && PlainTextExtensions.Contains(System.IO.Path.GetExtension(e.Name)) &&
            ReadEntryData(e) is { } data)
        {
            sb.AppendLine();
            sb.AppendLine("── Content ──");
            sb.Append(System.Text.Encoding.UTF8.GetString(data).Replace("\0", ""));
        }

        DetailText = sb.ToString();
    }

    private static readonly HashSet<string> PlainTextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".cnf", ".txt", ".xml", ".sys", ".cht", ".cfg", ".lng", ".yaml", ".yml" };

    // Section header labels used for grouping in the content list.
    private const string GroupHeader = "🏷  Partition Header (PPAA)";
    private const string GroupGame   = "🎮  Game information (HDL)";

    /// <summary>
    /// Reads the directory rows for the given navigation path on a background thread,
    /// then commits them (path + content list) to the UI in one batch. The disk read
    /// is cancellable: if <paramref name="ct"/> fires (the user navigated elsewhere), it
    /// throws <see cref="OperationCanceledException"/> and nothing is committed, so a
    /// superseded read never overwrites the newer view or corrupts <c>_navStack</c>.
    /// </summary>
    private async Task RenderPathAsync(List<Ps2FileEntry> nav, CancellationToken ct)
    {
        var partition = _currentPartition;
        if (partition is null) { CommitView(nav, Array.Empty<Ps2FileEntry>(), null); return; }

        // Build the full row set off the bound collection, then commit it in a single
        // batch (one Reset). Adding rows one-by-one would re-group the ListView on every
        // insert, blocking the UI thread — and freezing the loading spinner — on large dirs.
        var items  = new List<Ps2FileEntry>();
        string status;

        // ── exFAT partition (APA-Jail): its own tree, no PPAA/PFS ──────────────────
        if (partition.IsExfat)
        {
            if (nav.Count == 0)
            {
                string exRootGroup = $"📦  {partition.Name}";
                if (_exfat is not null)
                {
                    var rootEntries = await Task.Run(() => _exfat.ListRoot(ct), ct);
                    AddEntries(items, rootEntries, exRootGroup, "(exFAT empty or unreadable)");
                }
                else
                {
                    items.Add(new Ps2FileEntry { Name = "(exFAT could not be mounted)", Group = exRootGroup });
                }
                status = $"{partition.Name}  ·  exFAT  ·  {partition.SizeDisplay}";
            }
            else
            {
                var exTop      = nav[^1];
                string exPath  = string.Join("/", nav.Select(n => n.Name));
                string exGroup = $"📦  {partition.Name} / {exPath}";
                items.Add(new Ps2FileEntry { Name = "..", IsDirectory = true, IsUp = true, Group = exGroup });
                var exEntries = await Task.Run(() =>
                    _exfat!.ListDirectory(exTop.InodeBlock, exTop.ExfatContiguous, exTop.Size, ct), ct);
                AddEntries(items, exEntries, exGroup, "(empty folder)");
                status = $"{partition.Name}/{exPath}  ·  {exEntries.Count} item(s)";
            }
        }
        // ── At partition root: PPAA header resources + PFS root (+ HDL/other info) ──
        else if (nav.Count == 0)
        {
            string pfsRootGroup = $"📂  {partition.Name}";
            foreach (var r in _ppaaCache)
            {
                r.Group = GroupHeader;
                items.Add(r);
            }

            if (_pfs is not null)
            {
                var entries = await Task.Run(() => _pfs.ListRoot(ct), ct);
                AddEntries(items, entries, pfsRootGroup, "(PFS empty or unreadable)");
            }
            else if (partition.Type == ApaConstants.TypeHdl)
            {
                items.Add(new Ps2FileEntry { Name = partition.GameTitle ?? partition.Name, Size = partition.SizeBytes, Group = GroupGame });
                if (!string.IsNullOrEmpty(partition.GameStartup))
                    items.Add(new Ps2FileEntry { Name = $"Startup: {partition.GameStartup}", Group = GroupGame });
                if (!string.IsNullOrEmpty(partition.DiscType))
                    items.Add(new Ps2FileEntry { Name = $"Media: {partition.DiscType}", Group = GroupGame });
            }
            else if (_ppaaCache.Count == 0)
            {
                items.Add(new Ps2FileEntry { Name = $"({partition.FilesystemHint} – no browsable filesystem)", Group = pfsRootGroup });
            }

            status = $"{partition.Name}  ·  {partition.TypeDisplay}  ·  {partition.SizeDisplay}";
        }
        // ── Inside a PFS directory ────────────────────────────────────────────────
        else
        {
            var top          = nav[^1];
            string path      = string.Join("/", nav.Select(n => n.Name));
            string dirGroup  = $"📂  {partition.Name} / {path}";

            items.Add(new Ps2FileEntry { Name = "..", IsDirectory = true, IsUp = true, Group = dirGroup });

            var dirEntries = await Task.Run(() => _pfs!.ListDirectory(top.SubPart, top.InodeBlock, ct), ct);
            AddEntries(items, dirEntries, dirGroup, "(empty folder)");
            status = $"{partition.Name}/{path}  ·  {dirEntries.Count} item(s)";
        }

        // The read finished; bail out if a newer navigation superseded us before committing.
        ct.ThrowIfCancellationRequested();
        CommitView(nav, items, status);
    }

    /// <summary>Atomically applies a completed read: the navigation path, the content rows and the status.</summary>
    private void CommitView(List<Ps2FileEntry> nav, IReadOnlyList<Ps2FileEntry> items, string? status)
    {
        _navStack.Clear();
        _navStack.AddRange(nav);
        ContentItems.ReplaceAll(items);
        if (status is not null) StatusText = status;
    }

    private static void AddEntries(List<Ps2FileEntry> target, List<Ps2FileEntry> entries, string group, string emptyMessage)
    {
        if (entries.Count == 0)
        {
            target.Add(new Ps2FileEntry { Name = emptyMessage, IsDirectory = true, Group = group });
            return;
        }
        // Directories first, then files; within each, "_" names first, then alphabetical.
        foreach (var e in entries.OrderByDescending(e => e.IsDirectory)
                                 .ThenBy(e => UnderscoreFirst(e.Name))
                                 .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            e.Group = group;
            target.Add(e);
        }
    }

    // Sort key so names starting with '_' (system/special) come before the rest.
    private static int UnderscoreFirst(string name) => name.StartsWith('_') ? 0 : 1;

    private (List<PpaaResource> resources, string diag) ReadPpaa(Ps2Partition partition)
    {
        if (_disk is null) return (new(), "No disk open");
        var reader = new PpaaReader(_disk);
        var list   = reader.Read(partition.StartLba);
        return (list, reader.DiagnosticInfo);
    }

    /// <summary>
    /// Finds non-APA filesystem partitions (exFAT) via the MBR table — the APA-Jail
    /// hybrid layout (PSBBN Definitive Project). Only entries whose first sector carries
    /// a valid exFAT boot signature are returned; protective/hidden entries are ignored.
    /// </summary>
    private List<Ps2Partition> DetectExfatPartitions()
    {
        var result = new List<Ps2Partition>();
        var diag = new System.Text.StringBuilder();
        if (_disk is null) { _exfatScanDiag = string.Empty; return result; }

        var entries = new MbrReader(_disk).ReadPartitions();
        diag.AppendLine($"MBR entries: {entries.Count}");

        foreach (var e in entries)
        {
            diag.AppendLine($"  [{e.Index}] type=0x{e.Type:X2} start={e.StartLba} sectors={e.SectorCount}");
            if (e.StartLba == 0 || e.SectorCount == 0) continue;

            var part = new Ps2Partition
            {
                Name          = "exFAT",
                StartLba      = e.StartLba,
                LengthSectors = e.SectorCount,
                HeaderLba     = e.StartLba,
                Type          = e.Type,
                IsExfat       = true,
                Category      = PartitionCategory.ExFat,
            };

            ExfatVolume vol;
            try
            {
                vol = new ExfatVolume(_disk, part);
                if (!vol.Mount())          // empty/hidden entry — not an exFAT volume
                {
                    diag.AppendLine($"      → not exFAT: {vol.DiagnosticInfo}");
                    continue;
                }
            }
            catch (Exception ex)
            {
                diag.AppendLine($"      → error: {ex.Message}");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(vol.VolumeLabel)) part.Name = vol.VolumeLabel;
            diag.AppendLine($"      → exFAT '{part.Name}' mounted ✓");
            result.Add(part);
        }

        _exfatScanDiag = diag.ToString();
        return result;
    }

    private static string BuildPartitionDetail(Ps2Partition p)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Name:         {p.Name}");
        sb.AppendLine($"APA type:     {p.TypeDisplay}");
        sb.AppendLine($"Filesystem:   {p.FilesystemHint}");
        sb.AppendLine($"Start LBA:    0x{p.StartLba:X8}");
        sb.AppendLine($"Size:         {p.SizeDisplay}  ({p.LengthSectors:N0} sectors)");
        if (p.Created != DateTime.MinValue)
            sb.AppendLine($"Created:      {p.Created:yyyy-MM-dd HH:mm:ss}");
        if (p.SubEntries.Count > 0)
            sb.AppendLine($"Sub-parts:    {p.SubEntries.Count}");
        if (p.GameTitle is { Length: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine($"Game:         {p.GameTitle}");
            sb.AppendLine($"Startup:      {p.GameStartup}");
            sb.AppendLine($"Media:        {p.DiscType}");
        }
        return sb.ToString();
    }

    private static string BuildDiskDetail(Ps2Disk d)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Disk:    {d.DisplayName}");
        sb.AppendLine($"Size:    {DiskEnumerator.FormatSize(d.TotalBytes)}");
        sb.AppendLine($"Format:  {(d.IsApaFormatted ? "APA (PS2)" : "Unknown")}");
        sb.AppendLine();
        sb.AppendLine($"Partitions: {d.Partitions.Count(p => !p.IsSub)}");
        int games = d.Partitions.Count(p => p.Category == PartitionCategory.Game && !p.IsSub);
        int sys   = d.Partitions.Count(p => p.Category == PartitionCategory.System && !p.IsSub);
        int linux = d.Partitions.Count(p => p.Category == PartitionCategory.Linux && !p.IsSub);
        int exfat = d.Partitions.Count(p => p.IsExfat);
        sb.AppendLine($"  Games:  {games}");
        sb.AppendLine($"  System: {sys}");
        sb.AppendLine($"  Linux:  {linux}");
        if (exfat > 0) sb.AppendLine($"  exFAT:  {exfat}");
        return sb.ToString();
    }
}
