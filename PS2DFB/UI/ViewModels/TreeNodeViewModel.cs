using CommunityToolkit.Mvvm.ComponentModel;
using PS2DFB.Core.Models;
using System.Collections.ObjectModel;

namespace PS2DFB.UI.ViewModels;

public enum NodeKind { Disk, Group, Partition, Directory }

public partial class TreeNodeViewModel : ObservableObject
{
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isLoading;

    public string Header        { get; }
    public string? TypeLabel    { get; }
    public string Icon          { get; }
    public NodeKind Kind        { get; }
    public Ps2Disk?      Disk      { get; }
    public Ps2Partition? Partition { get; }
    public Ps2FileEntry? Directory { get; }

    /// <summary>For directory nodes: the partition this directory belongs to.</summary>
    public Ps2Partition? OwnerPartition { get; set; }

    /// <summary>The node this one hangs from (null for the root disk node). Lets a
    /// directory node reconstruct its absolute path back to the partition.</summary>
    public TreeNodeViewModel? Parent { get; set; }

    public ObservableCollection<TreeNodeViewModel> Children { get; } = new();

    // Lazy-load sentinel: one dummy child so the expander arrow shows
    public bool HasDummyChild => Children.Count == 1 && Children[0].Kind == NodeKind.Directory
                                  && Children[0].Header == "...";

    public TreeNodeViewModel(Ps2Disk disk)
    {
        Kind = NodeKind.Disk;
        Disk = disk;
        Header = disk.DisplayName;
        Icon = "💿";
    }

    /// <summary>A container node grouping partitions by their table (APA vs exFAT).</summary>
    public TreeNodeViewModel(string header, string icon, NodeKind kind)
    {
        Kind = kind;
        Header = header;
        Icon = icon;
    }

    public TreeNodeViewModel(Ps2Partition partition)
    {
        Kind = NodeKind.Partition;
        Partition = partition;
        Header = partition.DisplayName;
        TypeLabel = partition.TypeDisplay.ToUpperInvariant();
        Icon = PickPartitionIcon(partition);
    }

    public TreeNodeViewModel(Ps2FileEntry dir, string icon = "📁")
    {
        Kind = NodeKind.Directory;
        Directory = dir;
        Header = dir.Name;
        Icon = icon;
    }

    public static TreeNodeViewModel Dummy() =>
        new(new Ps2FileEntry { Name = "..." });

    private static string PickPartitionIcon(Ps2Partition p) => p.Category switch
    {
        PartitionCategory.Game     => "🎮",
        PartitionCategory.Linux    => "🐧",
        PartitionCategory.Homebrew => "💾",
        PartitionCategory.ExFat    => "📦",
        _                          => "🗂️",
    };
}
