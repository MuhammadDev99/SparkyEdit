namespace SparkyEdit.Features;

using Avalonia.Controls;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System;
using System.Collections.Generic;
using System.Linq;

public enum DockSplitOrientation
{
    Horizontal,
    Vertical,
}

public enum DockDropZone
{
    Center,
    Left,
    Right,
    Top,
    Bottom,
}

/// <summary>
/// One dockable panel. <paramref name="Required"/> panels have no close button and cannot be toggled off. <paramref name="KeepAlive"/>: the control is a single long-lived instance that other code
/// holds on to (events, the timeline), so closing the panel only takes it out of the layout and never disposes it. <paramref name="Group"/>: panels of one group open beside each other
/// (the tool panels of the top bar) instead of beside the viewer.
/// </summary>
public sealed record DockPanelDescriptor(string Id, string Title, Func<Control> CreateControl, bool Required = true, bool KeepAlive = false, string? Group = null);

/// <summary>
/// Binary split / tab-group node for Premiere-style dockable workspaces.
/// Uses an explicit <see cref="Kind"/> discriminator ("Split" or "Tabs") so Newtonsoft.Json serializes cleanly without polymorphic type names.
/// </summary>
public sealed class DockNode
{
    public string Kind { get; set; } = "Tabs";
    public DockSplitOrientation Orientation { get; set; } = DockSplitOrientation.Horizontal;
    public double Ratio { get; set; } = 0.5;
    public DockNode? First { get; set; }
    public DockNode? Second { get; set; }
    public List<string> Panels { get; set; } = [];
    public string? ActivePanel { get; set; }

    public bool IsSplit => string.Equals(Kind, "Split", StringComparison.OrdinalIgnoreCase);

    public static DockNode MakeTabs(string active, params string[] panels)
    {
        var list = panels.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToList();
        if (!string.IsNullOrWhiteSpace(active) && !list.Contains(active, StringComparer.Ordinal))
            list.Insert(0, active);

        return new DockNode
        {
            Kind = "Tabs",
            Panels = list,
            ActivePanel = list.Contains(active, StringComparer.Ordinal) ? active : list.FirstOrDefault(),
        };
    }

    public static DockNode MakeSplit(DockSplitOrientation orientation, double ratio, DockNode first, DockNode second) => new()
    {
        Kind = "Split",
        Orientation = orientation,
        Ratio = Math.Clamp(ratio, DockTreeOps.MinRatio, DockTreeOps.MaxRatio),
        First = first,
        Second = second,
    };
}

public sealed class FloatingDockDto
{
    public double X { get; set; } = 120;
    public double Y { get; set; } = 100;
    public double Width { get; set; } = 960;
    public double Height { get; set; } = 640;
    public DockNode Root { get; set; } = new();
}

public sealed class WorkspaceLayout
{
    public string Name { get; set; } = "Editing";
    public DockNode Root { get; set; } = new();
    public List<FloatingDockDto> Floating { get; set; } = [];

    /// <summary>Where each closed panel was, so toggling it back on puts it there again. A preset starts empty.</summary>
    public Dictionary<string, DockPlacement> Closed { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Where a panel sat before it was closed.</summary>
public sealed class DockPlacement
{
    /// <summary>A panel that shared its tab group, or null.</summary>
    public string? TabWith { get; set; }

    /// <summary>The panels on the other side of the split it was in.</summary>
    public List<string> Beside { get; set; } = [];

    public DockDropZone Zone { get; set; } = DockDropZone.Right;
    public double Share { get; set; } = 0.5;

    /// <summary>Set when the panel was alone in a floating window: that window's bounds.</summary>
    public FloatingDockDto? Window { get; set; }
}

/// <summary>
/// Pure tree operations, normalization, and JSON serialization for <see cref="WorkspaceLayout"/>.
/// </summary>
internal static class DockTreeOps
{
    public const double MinRatio = 0.12;
    public const double MaxRatio = 0.88;

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        Formatting = Formatting.None,
        Converters = { new StringEnumConverter() },
        NullValueHandling = NullValueHandling.Ignore,
    };

    public static DockNode? RemovePanel(DockNode? node, string panelId)
    {
        if (node == null || string.IsNullOrWhiteSpace(panelId))
            return node;

        if (!node.IsSplit)
        {
            node.Panels.RemoveAll(p => string.Equals(p, panelId, StringComparison.Ordinal));
            if (node.Panels.Count == 0)
                return null;

            if (string.IsNullOrEmpty(node.ActivePanel) || !node.Panels.Contains(node.ActivePanel, StringComparer.Ordinal))
                node.ActivePanel = node.Panels[0];
            return node;
        }

        node.First = RemovePanel(node.First, panelId);
        node.Second = RemovePanel(node.Second, panelId);

        if (node.First == null && node.Second == null)
            return null;
        if (node.First == null)
            return node.Second;
        if (node.Second == null)
            return node.First;
        return node;
    }

    /// <summary>Moves a tab within its tab group to <paramref name="targetIndex"/> (clamped). Returns true when the order changed.</summary>
    public static bool ReorderTab(DockNode tabGroup, string panelId, int targetIndex)
    {
        if (tabGroup.IsSplit || string.IsNullOrWhiteSpace(panelId))
            return false;

        int oldIndex = tabGroup.Panels.FindIndex(p => string.Equals(p, panelId, StringComparison.Ordinal));
        if (oldIndex < 0)
            return false;

        targetIndex = Math.Clamp(targetIndex, 0, tabGroup.Panels.Count - 1);
        if (oldIndex == targetIndex)
            return false;

        tabGroup.Panels.RemoveAt(oldIndex);
        tabGroup.Panels.Insert(targetIndex, panelId);
        return true;
    }

    /// <param name="newPanelRatio">For a Left / Right / Top / Bottom drop: the share of the target's space the new panel gets (0.5 = half).</param>
    public static DockNode DockPanel(DockNode root, string targetPanelId, string draggedPanelId, DockDropZone zone, double newPanelRatio = 0.5)
    {
        if (string.IsNullOrWhiteSpace(draggedPanelId))
            return root;
        if (string.Equals(targetPanelId, draggedPanelId, StringComparison.Ordinal))
            return root;

        DockNode? cleaned = RemovePanel(root, draggedPanelId);
        if (cleaned == null)
            return DockNode.MakeTabs(draggedPanelId, draggedPanelId);

        (DockNode updated, bool placed) = InsertIntoTarget(cleaned, targetPanelId, draggedPanelId, zone, newPanelRatio);
        if (!placed)
        {
            DockNode? firstTabs = FindFirstTabs(updated);
            if (firstTabs != null)
            {
                if (!firstTabs.Panels.Contains(draggedPanelId, StringComparer.Ordinal))
                    firstTabs.Panels.Add(draggedPanelId);
                firstTabs.ActivePanel = draggedPanelId;
            }
            else
            {
                return DockNode.MakeTabs(draggedPanelId, draggedPanelId);
            }
        }
        return updated;
    }

    /// <summary>Docks a panel against a whole window edge: the existing layout becomes one side of a new top-level split.</summary>
    /// <param name="share">The share of the window the new panel gets (0.25 = a quarter).</param>
    public static DockNode DockAtRoot(DockNode root, string draggedPanelId, DockDropZone zone, double share = 0.25)
    {
        if (string.IsNullOrWhiteSpace(draggedPanelId) || zone == DockDropZone.Center)
            return root;

        DockNode? rest = RemovePanel(root, draggedPanelId);
        if (rest == null)
            return DockNode.MakeTabs(draggedPanelId, draggedPanelId);

        share = Math.Clamp(share, MinRatio, MaxRatio);
        DockNode dragged = DockNode.MakeTabs(draggedPanelId, draggedPanelId);
        return zone switch
        {
            DockDropZone.Left => DockNode.MakeSplit(DockSplitOrientation.Horizontal, share, dragged, rest),
            DockDropZone.Right => DockNode.MakeSplit(DockSplitOrientation.Horizontal, 1.0 - share, rest, dragged),
            DockDropZone.Top => DockNode.MakeSplit(DockSplitOrientation.Vertical, share, dragged, rest),
            _ => DockNode.MakeSplit(DockSplitOrientation.Vertical, 1.0 - share, rest, dragged),
        };
    }

    private static (DockNode Node, bool Placed) InsertIntoTarget(DockNode node, string targetPanelId, string draggedPanelId, DockDropZone zone, double newPanelRatio)
    {
        if (!node.IsSplit)
        {
            if (!node.Panels.Contains(targetPanelId, StringComparer.Ordinal))
                return (node, false);

            if (zone == DockDropZone.Center)
            {
                if (!node.Panels.Contains(draggedPanelId, StringComparer.Ordinal))
                    node.Panels.Add(draggedPanelId);
                node.ActivePanel = draggedPanelId;
                return (node, true);
            }

            // The ratio of a split is the share of its FIRST child: the new panel is first for Left / Top, second for Right / Bottom
            double share = Math.Clamp(newPanelRatio, MinRatio, MaxRatio);
            DockNode draggedTabs = DockNode.MakeTabs(draggedPanelId, draggedPanelId);
            DockNode split = zone switch
            {
                DockDropZone.Left => DockNode.MakeSplit(DockSplitOrientation.Horizontal, share, draggedTabs, node),
                DockDropZone.Right => DockNode.MakeSplit(DockSplitOrientation.Horizontal, 1.0 - share, node, draggedTabs),
                DockDropZone.Top => DockNode.MakeSplit(DockSplitOrientation.Vertical, share, draggedTabs, node),
                DockDropZone.Bottom => DockNode.MakeSplit(DockSplitOrientation.Vertical, 1.0 - share, node, draggedTabs),
                _ => node,
            };
            return (split, true);
        }

        if (node.First != null)
        {
            (DockNode first, bool placedFirst) = InsertIntoTarget(node.First, targetPanelId, draggedPanelId, zone, newPanelRatio);
            node.First = first;
            if (placedFirst)
                return (node, true);
        }

        if (node.Second != null)
        {
            (DockNode second, bool placedSecond) = InsertIntoTarget(node.Second, targetPanelId, draggedPanelId, zone, newPanelRatio);
            node.Second = second;
            if (placedSecond)
                return (node, true);
        }

        return (node, false);
    }

    public static DockNode? FindTabsForPanel(DockNode? node, string panelId)
    {
        if (node == null)
            return null;
        if (!node.IsSplit)
            return node.Panels.Contains(panelId, StringComparer.Ordinal) ? node : null;

        return FindTabsForPanel(node.First, panelId) ?? FindTabsForPanel(node.Second, panelId);
    }

    public static DockNode? FindFirstTabs(DockNode? node)
    {
        if (node == null)
            return null;
        if (!node.IsSplit)
            return node;
        return FindFirstTabs(node.First) ?? FindFirstTabs(node.Second);
    }

    /// <summary>Describes where a panel sits in a tree (call before removing it). Null when it is not there or is the whole tree.</summary>
    public static DockPlacement? Capture(DockNode root, string panelId)
    {
        if (!root.IsSplit)
        {
            string? mate = root.Panels.FirstOrDefault(p => p != panelId);
            return root.Panels.Contains(panelId) && mate != null ? new DockPlacement { TabWith = mate } : null;
        }
        if (root.First == null || root.Second == null)
            return null;

        bool inFirst = FindTabsForPanel(root.First, panelId) != null;
        DockNode mine = inFirst ? root.First : root.Second;
        DockNode other = inFirst ? root.Second : root.First;
        if (FindTabsForPanel(mine, panelId) == null)
            return null;
        if (mine.IsSplit || mine.Panels.Count > 1)
            return Capture(mine, panelId);

        bool horiz = root.Orientation == DockSplitOrientation.Horizontal;
        return new DockPlacement
        {
            Beside = PanelsInOrder(other),
            Zone = horiz ? (inFirst ? DockDropZone.Left : DockDropZone.Right) : (inFirst ? DockDropZone.Top : DockDropZone.Bottom),
            Share = inFirst ? root.Ratio : 1.0 - root.Ratio,
        };
    }

    /// <summary>Puts a panel back where <see cref="Capture"/> found it. Null when none of its old neighbours is in this tree.</summary>
    public static DockNode? Restore(DockNode root, string panelId, DockPlacement place)
    {
        if (place.TabWith != null)
            return FindTabsForPanel(root, place.TabWith) != null ? DockPanel(root, place.TabWith, panelId, DockDropZone.Center) : null;

        var wanted = PanelsInOrder(root).Where(place.Beside.Contains).ToList();
        if (wanted.Count == 0 || place.Zone == DockDropZone.Center)
            return null;
        return SplitAround(root, wanted, panelId, place);
    }

    /// <summary>Splits the smallest subtree that holds all of <paramref name="wanted"/>.</summary>
    private static DockNode SplitAround(DockNode node, List<string> wanted, string panelId, DockPlacement place)
    {
        if (node.IsSplit && node.First != null && node.Second != null)
        {
            if (wanted.All(PanelsInOrder(node.First).Contains))
            {
                node.First = SplitAround(node.First, wanted, panelId, place);
                return node;
            }
            if (wanted.All(PanelsInOrder(node.Second).Contains))
            {
                node.Second = SplitAround(node.Second, wanted, panelId, place);
                return node;
            }
        }

        double share = Math.Clamp(place.Share, MinRatio, MaxRatio);
        DockNode added = DockNode.MakeTabs(panelId, panelId);
        bool first = place.Zone is DockDropZone.Left or DockDropZone.Top;
        var orientation = place.Zone is DockDropZone.Left or DockDropZone.Right ? DockSplitOrientation.Horizontal : DockSplitOrientation.Vertical;
        return first ? DockNode.MakeSplit(orientation, share, added, node) : DockNode.MakeSplit(orientation, 1.0 - share, node, added);
    }

    /// <summary>Every panel id of a tree, left to right / top to bottom (the order the panels sit on screen).</summary>
    public static List<string> PanelsInOrder(DockNode? node)
    {
        var ids = new List<string>();
        AppendInOrder(node, ids);
        return ids;
    }

    private static void AppendInOrder(DockNode? node, List<string> ids)
    {
        if (node == null)
            return;
        if (!node.IsSplit)
        {
            ids.AddRange(node.Panels);
            return;
        }
        AppendInOrder(node.First, ids);
        AppendInOrder(node.Second, ids);
    }

    /// <summary>
    /// Replaces a panel id everywhere in a layout (main tree and floating windows). Used to migrate saved layouts when a panel id is retired:
    /// if the new id is already in the same tab group the old one is just dropped, so no group ever lists a panel twice.
    /// </summary>
    public static bool RenamePanel(WorkspaceLayout layout, string oldId, string newId)
    {
        bool changed = RenameIn(layout.Root, oldId, newId);
        foreach (FloatingDockDto f in layout.Floating)
            changed |= RenameIn(f.Root, oldId, newId);
        return changed;
    }

    private static bool RenameIn(DockNode? node, string oldId, string newId)
    {
        if (node == null)
            return false;
        if (node.IsSplit)
        {
            bool a = RenameIn(node.First, oldId, newId);
            bool b = RenameIn(node.Second, oldId, newId);
            return a || b;
        }

        int index = node.Panels.FindIndex(p => string.Equals(p, oldId, StringComparison.Ordinal));
        if (index < 0)
            return false;

        if (node.Panels.Contains(newId, StringComparer.Ordinal))
            node.Panels.RemoveAt(index);
        else
            node.Panels[index] = newId;
        if (string.Equals(node.ActivePanel, oldId, StringComparison.Ordinal))
            node.ActivePanel = newId;
        return true;
    }

    public static HashSet<string> CollectPanelIds(WorkspaceLayout layout)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        Collect(layout.Root, ids);
        foreach (FloatingDockDto f in layout.Floating)
            Collect(f.Root, ids);
        return ids;
    }

    private static void Collect(DockNode? node, HashSet<string> ids)
    {
        if (node == null)
            return;
        if (!node.IsSplit)
        {
            foreach (string p in node.Panels)
            {
                if (!string.IsNullOrWhiteSpace(p))
                    ids.Add(p);
            }
            return;
        }
        Collect(node.First, ids);
        Collect(node.Second, ids);
    }

    public static bool Normalize(WorkspaceLayout layout, IReadOnlyList<string> requiredPanels)
    {
        bool changed = false;

        layout.Root = NormalizeNode(layout.Root, ref changed) ?? DockNode.MakeTabs(requiredPanels.FirstOrDefault() ?? DockPresets.ViewerId, requiredPanels.ToArray());

        for (int i = layout.Floating.Count - 1; i >= 0; i--)
        {
            DockNode? cleaned = NormalizeNode(layout.Floating[i].Root, ref changed);
            if (cleaned == null)
            {
                layout.Floating.RemoveAt(i);
                changed = true;
            }
            else
            {
                layout.Floating[i].Root = cleaned;
            }
        }

        HashSet<string> present = CollectPanelIds(layout);
        foreach (string req in requiredPanels)
        {
            if (present.Contains(req))
                continue;

            DockNode? tabs = FindFirstTabs(layout.Root);
            if (tabs == null)
            {
                layout.Root = DockNode.MakeTabs(req, req);
            }
            else
            {
                tabs.Panels.Add(req);
                tabs.ActivePanel ??= req;
            }
            present.Add(req);
            changed = true;
        }

        return changed;
    }

    private static DockNode? NormalizeNode(DockNode? node, ref bool changed)
    {
        if (node == null)
            return null;

        if (!node.IsSplit)
        {
            var deduped = node.Panels.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToList();
            if (deduped.Count != node.Panels.Count)
                changed = true;
            node.Panels = deduped;
            if (node.Panels.Count == 0)
                return null;
            if (string.IsNullOrEmpty(node.ActivePanel) || !node.Panels.Contains(node.ActivePanel, StringComparer.Ordinal))
            {
                node.ActivePanel = node.Panels[0];
                changed = true;
            }
            return node;
        }

        double clamped = double.IsNaN(node.Ratio) ? 0.5 : Math.Clamp(node.Ratio, MinRatio, MaxRatio);
        if (Math.Abs(clamped - node.Ratio) > 1e-6)
        {
            node.Ratio = clamped;
            changed = true;
        }

        node.First = NormalizeNode(node.First, ref changed);
        node.Second = NormalizeNode(node.Second, ref changed);

        if (node.First == null && node.Second == null)
            return null;
        if (node.First == null)
        {
            changed = true;
            return node.Second;
        }
        if (node.Second == null)
        {
            changed = true;
            return node.First;
        }
        return node;
    }

    public static string Serialize(WorkspaceLayout layout) => JsonConvert.SerializeObject(layout, JsonSettings);

    public static WorkspaceLayout? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonConvert.DeserializeObject<WorkspaceLayout>(json, JsonSettings);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal static class DockPresets
{
    /// <summary>The id the single "Tools" panel had before every tool became a panel of its own. Only used to migrate saved layouts (see <see cref="DockWorkspaceManager.LoadFromSettings"/>).</summary>
    public const string LegacyToolsId = "tools";

    public const string ViewerId = "viewer";
    public const string TimelineId = "timeline";
    public const string SceneViewerId = "scene_viewer";
    public const string ExportQueueId = "export_queue";

    /// <summary>The Assets panel: the one tool panel every preset opens (it was the front tab of the old Tools panel).</summary>
    public const string AssetsId = "assets";

    /// <summary>The group of the tool panels of the top bar (see <see cref="DockPanelDescriptor.Group"/>).</summary>
    public const string ToolsGroup = "tools";

    /// <summary>Only the viewer and the timeline are always there: every other panel can be toggled off from the top bar.</summary>
    public static IReadOnlyList<string> RequiredPanels { get; } = [ViewerId, TimelineId];

    /// <summary>Ids of panels that no longer exist. A saved layout that still holds one has it dropped on load (see <see cref="DockWorkspaceManager.LoadFromSettings"/>), so no empty tab is left behind. Currently: "audio_mixer", "color", "scopes".</summary>
    public static IReadOnlyList<string> RetiredPanelIds { get; } = ["audio_mixer", "color", "scopes"];

    public static IReadOnlyList<string> Names { get; } = ["Editing", "Audio", "3D / VFX", "Compact", "Dual Monitor"];

    public static WorkspaceLayout Create(string name) => name switch
    {
        "Audio" => new WorkspaceLayout
        {
            Name = "Audio",
            Root = DockNode.MakeSplit(
                DockSplitOrientation.Vertical,
                0.56,
                DockNode.MakeSplit(
                    DockSplitOrientation.Horizontal,
                    0.34,
                    DockNode.MakeTabs(AssetsId, AssetsId),
                    DockNode.MakeTabs(ViewerId, ViewerId)),
                DockNode.MakeTabs(TimelineId, TimelineId)),
        },
        "3D / VFX" => new WorkspaceLayout
        {
            Name = "3D / VFX",
            Root = DockNode.MakeSplit(
                DockSplitOrientation.Vertical,
                0.60,
                DockNode.MakeSplit(
                    DockSplitOrientation.Horizontal,
                    0.28,
                    DockNode.MakeTabs(AssetsId, AssetsId),
                    DockNode.MakeSplit(
                        DockSplitOrientation.Horizontal,
                        0.50,
                        DockNode.MakeTabs(ViewerId, ViewerId),
                        DockNode.MakeTabs(SceneViewerId, SceneViewerId))),
                DockNode.MakeTabs(TimelineId, TimelineId)),
        },
        "Compact" => new WorkspaceLayout
        {
            Name = "Compact",
            Root = DockNode.MakeSplit(
                DockSplitOrientation.Horizontal,
                0.32,
                DockNode.MakeTabs(AssetsId, AssetsId),
                DockNode.MakeSplit(
                    DockSplitOrientation.Vertical,
                    0.58,
                    DockNode.MakeTabs(ViewerId, ViewerId),
                    DockNode.MakeTabs(TimelineId, TimelineId))),
        },
        "Dual Monitor" => new WorkspaceLayout
        {
            Name = "Dual Monitor",
            Root = DockNode.MakeSplit(
                DockSplitOrientation.Vertical,
                0.55,
                DockNode.MakeTabs(AssetsId, AssetsId),
                DockNode.MakeTabs(TimelineId, TimelineId)),
            Floating =
            [
                new FloatingDockDto
                {
                    X = 140,
                    Y = 90,
                    Width = 1080,
                    Height = 680,
                    Root = DockNode.MakeTabs(ViewerId, ViewerId, SceneViewerId),
                },
            ],
        },
        _ => new WorkspaceLayout
        {
            Name = "Editing",
            Root = DockNode.MakeSplit(
                DockSplitOrientation.Vertical,
                0.60,
                DockNode.MakeSplit(
                    DockSplitOrientation.Horizontal,
                    0.34,
                    DockNode.MakeTabs(AssetsId, AssetsId),
                    DockNode.MakeTabs(ViewerId, ViewerId)),
                DockNode.MakeTabs(TimelineId, TimelineId)),
        },
    };
}
