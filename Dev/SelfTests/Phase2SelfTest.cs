namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// <c>SparkyEdit --phase2-test</c> checks Phase 2 docking tree operations, presets, normalization,
/// and JSON serialization without a window or GPU.
/// </summary>
public static class Phase2SelfTest
{
    public const string Flag = "--phase2-test";

    public static int Run(string[] args)
    {
        try
        {
            TestPresets();
            TestDockAndRemove();
            TestNormalize();
            TestRoundTrip();
            TestRenameAndRatio();
            TestReopenPlacement();
            TestReorderTab();
            Console.WriteLine("Phase2SelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Phase2SelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static void TestPresets()
    {
        foreach (string name in DockPresets.Names)
        {
            WorkspaceLayout layout = DockPresets.Create(name);
            HashSet<string> ids = DockTreeOps.CollectPanelIds(layout);
            foreach (string req in DockPresets.RequiredPanels)
                Check($"preset '{name}' contains '{req}'", ids.Contains(req));

            bool changed = DockTreeOps.Normalize(layout, DockPresets.RequiredPanels);
            Check($"preset '{name}' is already normalized", !changed);
        }
    }

    private static void TestDockAndRemove()
    {
        WorkspaceLayout layout = DockPresets.Create("Editing");

        // Center dock merges into target tab group without duplicating
        DockNode center = DockTreeOps.DockPanel(layout.Root, DockPresets.ViewerId, DockPresets.AssetsId, DockDropZone.Center);
        var centerIds = new HashSet<string>();
        CollectList(center, centerIds);
        Check("center dock keeps all required panels", centerIds.Contains(DockPresets.ViewerId) && centerIds.Contains(DockPresets.AssetsId) && centerIds.Contains(DockPresets.TimelineId));
        DockNode? viewerTabs = DockTreeOps.FindTabsForPanel(center, DockPresets.ViewerId);
        Check("center dock places assets in viewer tab group", viewerTabs != null && viewerTabs.Panels.Contains(DockPresets.AssetsId) && viewerTabs.ActivePanel == DockPresets.AssetsId);

        // Directional splits (Left, Right, Top, Bottom)
        foreach (DockDropZone zone in new[] { DockDropZone.Left, DockDropZone.Right, DockDropZone.Top, DockDropZone.Bottom })
        {
            WorkspaceLayout fresh = DockPresets.Create("Editing");
            DockNode split = DockTreeOps.DockPanel(fresh.Root, DockPresets.ViewerId, DockPresets.SceneViewerId, zone);
            DockNode? svTabs = DockTreeOps.FindTabsForPanel(split, DockPresets.SceneViewerId);
            Check($"directional dock {zone} places scene_viewer", svTabs != null);
        }

        // Remove collapses split cleanly
        DockNode? afterRemove = DockTreeOps.RemovePanel(center, DockPresets.AssetsId);
        Check("remove returns non-null", afterRemove != null);
        Check("assets removed", DockTreeOps.FindTabsForPanel(afterRemove, DockPresets.AssetsId) == null);
    }

    private static void TestNormalize()
    {
        var broken = new WorkspaceLayout
        {
            Name = "Custom",
            Root = DockNode.MakeSplit(
                DockSplitOrientation.Horizontal,
                99.0, // invalid ratio
                DockNode.MakeTabs(DockPresets.AssetsId, DockPresets.AssetsId),
                DockNode.MakeTabs("missing_active", DockPresets.ViewerId)),
            Floating = [new FloatingDockDto { Root = new DockNode { Kind = "Tabs", Panels = [] } }],
        };
        broken.Root.Ratio = 99.0;

        bool changed = DockTreeOps.Normalize(broken, DockPresets.RequiredPanels);
        Check("normalize reports changes", changed);
        Check("ratio clamped to MaxRatio", Math.Abs(broken.Root.Ratio - DockTreeOps.MaxRatio) < 1e-6);
        Check("empty floating window removed", broken.Floating.Count == 0);
        HashSet<string> ids = DockTreeOps.CollectPanelIds(broken);
        Check("missing required timeline panel restored", ids.Contains(DockPresets.TimelineId));
    }

    private static void TestRoundTrip()
    {
        WorkspaceLayout dual = DockPresets.Create("Dual Monitor");
        string json = DockTreeOps.Serialize(dual);
        WorkspaceLayout? back = DockTreeOps.Deserialize(json);
        Check("round-trip non-null", back != null);
        Check("round-trip name", back!.Name == "Dual Monitor");
        Check("round-trip floating count", back.Floating.Count == 1);
        Check("round-trip floating panels", back.Floating[0].Root.Panels.SequenceEqual([DockPresets.ViewerId, DockPresets.SceneViewerId]));
    }

    private static void TestRenameAndRatio()
    {
        // A layout saved with the old single Tools panel migrates to Assets
        var old = new WorkspaceLayout { Root = DockNode.MakeTabs(DockPresets.LegacyToolsId, DockPresets.LegacyToolsId) };
        Check("rename reports a change", DockTreeOps.RenamePanel(old, DockPresets.LegacyToolsId, DockPresets.AssetsId));
        Check("rename replaces the id and the active panel", old.Root.Panels.SequenceEqual([DockPresets.AssetsId]) && old.Root.ActivePanel == DockPresets.AssetsId);

        var both = new WorkspaceLayout { Root = DockNode.MakeTabs(DockPresets.LegacyToolsId, DockPresets.LegacyToolsId, DockPresets.AssetsId) };
        DockTreeOps.RenamePanel(both, DockPresets.LegacyToolsId, DockPresets.AssetsId);
        Check("rename never lists a panel twice", both.Root.Panels.SequenceEqual([DockPresets.AssetsId]));

        // The ratio of a split is the share of its first child
        DockNode left = DockTreeOps.DockPanel(DockNode.MakeTabs(DockPresets.ViewerId, DockPresets.ViewerId), DockPresets.ViewerId, DockPresets.AssetsId, DockDropZone.Left, 0.34);
        Check("left dock takes the given share", Math.Abs(left.Ratio - 0.34) < 1e-6);
        DockNode right = DockTreeOps.DockPanel(DockNode.MakeTabs(DockPresets.ViewerId, DockPresets.ViewerId), DockPresets.ViewerId, DockPresets.AssetsId, DockDropZone.Right, 0.34);
        Check("right dock takes the given share", Math.Abs(right.Ratio - 0.66) < 1e-6);
    }

    private static void TestReopenPlacement()
    {
        // Close any panel of any preset and put it back: the tree must come out as it was (tab order aside)
        foreach (string name in DockPresets.Names)
        {
            foreach (string id in DockTreeOps.PanelsInOrder(DockPresets.Create(name).Root))
            {
                DockNode root = DockPresets.Create(name).Root;
                DockPlacement? place = DockTreeOps.Capture(root, id);
                DockNode? rest = DockTreeOps.RemovePanel(root, id);
                if (place == null || rest == null)
                    continue;
                DockNode? back = DockTreeOps.Restore(rest, id, place);
                Check($"'{name}': '{id}' can be restored", back != null);
                Check($"'{name}': '{id}' returns to its place", Shape(back!) == Shape(DockPresets.Create(name).Root));
            }
        }
    }

    private static void TestReorderTab()
    {
        DockNode tabs = DockNode.MakeTabs("a", "a", "b", "c", "d");

        Check("reorder right moves tab", DockTreeOps.ReorderTab(tabs, "a", 2));
        Check("reorder right order", tabs.Panels.SequenceEqual(["b", "c", "a", "d"]));

        Check("reorder left moves tab", DockTreeOps.ReorderTab(tabs, "a", 0));
        Check("reorder left order", tabs.Panels.SequenceEqual(["a", "b", "c", "d"]));

        Check("reorder clamps high index", DockTreeOps.ReorderTab(tabs, "a", 99));
        Check("reorder high order", tabs.Panels.SequenceEqual(["b", "c", "d", "a"]));

        Check("reorder clamps low index", DockTreeOps.ReorderTab(tabs, "a", -5));
        Check("reorder low order", tabs.Panels.SequenceEqual(["a", "b", "c", "d"]));

        Check("reorder same index is no-op", !DockTreeOps.ReorderTab(tabs, "b", 1));
        Check("reorder missing panel returns false", !DockTreeOps.ReorderTab(tabs, "missing", 0));

        DockNode split = DockNode.MakeSplit(DockSplitOrientation.Horizontal, 0.5, tabs, DockNode.MakeTabs("x", "x"));
        Check("reorder on split node returns false", !DockTreeOps.ReorderTab(split, "a", 1));
    }

    private static string Shape(DockNode n) => n.IsSplit
        ? $"{n.Orientation}:{n.Ratio:F3}({Shape(n.First!)},{Shape(n.Second!)})"
        : string.Join("+", n.Panels.OrderBy(p => p, StringComparer.Ordinal));

    private static void CollectList(DockNode? n, HashSet<string> ids)
    {
        if (n == null)
            return;
        if (!n.IsSplit)
        {
            foreach (string p in n.Panels)
                ids.Add(p);
            return;
        }
        CollectList(n.First, ids);
        CollectList(n.Second, ids);
    }
}
