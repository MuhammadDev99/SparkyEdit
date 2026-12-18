namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.AssetPanel;
using SparkyEdit.Themes;
using SparkyEdit.Helpers;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The "Shared transform" section of Effect Controls: the movement of the group a selected clip belongs to, built from the SAME section and row views as any effect
/// (stopwatch, previous / next key, diamond, reset, graph, collapse, trash) so it behaves like one. What differs is where the values live: in the group
/// (<see cref="SharedTransformAsset"/>), not in the selected clips, and its keys are measured in frames of the TIMELINE, not clip-local time. This class is the
/// <see cref="IParamEditor"/> the rows talk to and the builder of the section model; the lane canvas gets the keys shifted to the panel's local time (see <see cref="BuildModel"/>).
/// Every edit is ONE undo step through <see cref="SharedTransforms"/>; a drag shows the value live and records one step when released.
/// </summary>
internal sealed class SharedTransformSection : IParamEditor
{
    /// <summary>Id of the section: the collapse state and open graphs are remembered under it, and a lane key whose effect has this id belongs to the group.</summary>
    public const string SectionId = "sharedtransform";

    /// <summary>The effect reference every row and lane of this section carries.</summary>
    public static EffectRef GroupRef { get; } = new(SectionId);

    private static readonly string[] Keys = ["position", "rotation", "scale", "anchor"];

    private readonly Func<int> _frame;
    private readonly Func<IReadOnlyList<Clip>> _targets;
    private readonly Action<EffectRef, string> _setActive;

    private ClipEffects? _basis; // the group's movement before the drag that is running
    private string? _scrubKey;
    private Components _scrubMask;

    public SharedTransformAsset Asset { get; }
    public EffectDef Def { get; }
    public EffectSectionView View { get; }

    /// <param name="frame">The playhead as a frame of the TIMELINE.</param>
    /// <param name="targets">The clips the panel shows (the trash button takes them out of the group).</param>
    /// <param name="setActive">Marks the row the pointer works on (the panel highlights it in the rows and the lanes).</param>
    public SharedTransformSection(SharedTransformAsset asset, Func<int> frame, Func<IReadOnlyList<Clip>> targets, Action<EffectRef, string> setActive)
    {
        Asset = asset;
        _frame = frame;
        _targets = targets;
        _setActive = setActive;

        Def = new EffectDef(
            SectionId,
            "Shared Transform",
            EffectRegistry.Transform.AppliesTo,
            [.. Keys.Select(k => EffectRegistry.Transform.FindParam(k) ?? throw new InvalidOperationException("The Transform effect has no " + k))]
        )
        {
            Description = "The movement every clip of the group shares: how far it has moved, how it is turned and scaled, and the pivot it turns around. Edit it here or from any member.",
        };
        View = new EffectSectionView(Def, this, onRemove: () => SharedTransforms.Remove(_targets()), showPower: true, topRow: BuildPivotModeRow());
    }

    private TextBlock? _modeText;

    /// <summary>The "Pivot" dropdown: Median Point (one shared pivot) or Individual Origins (each member around its own centre).</summary>
    private Control BuildPivotModeRow()
    {
        _modeText = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[14], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        var arrow = new TextBlock { Text = "\u25BE", FontSize = 10, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        var inner = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(arrow, 1);
        inner.Children.Add(_modeText);
        inner.Children.Add(arrow);
        var pick = new Border
        {
            Height = 22,
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = inner,
        };
        ToolTip.SetTip(pick, "Median Point: the clips turn and scale together around one pivot (the Pivot row). Individual Origins: each clip turns and scales around its own centre while still moving together.");
        pick.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(pick).Properties.IsLeftButtonPressed)
                return;
            var menu = new ContextMenu();
            foreach ((SharedPivotMode mode, string text) in new[] { (SharedPivotMode.Median, "Median Point"), (SharedPivotMode.Individual, "Individual Origins") })
            {
                var item = new MenuItem { Header = text, IsChecked = Asset.PivotMode == mode };
                item.Click += (_, _) => SharedTransforms.SetPivotMode(Asset, mode);
                menu.Items.Add(item);
            }
            menu.Open(pick);
            e.Handled = true;
        };

        var grid = new Grid { Margin = new Thickness(0, 2, 0, 4), ColumnDefinitions = new ColumnDefinitions("110,*") };
        var label = new TextBlock { Text = "Pivot Mode", FontSize = 12, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(22, 0, 0, 0) };
        Grid.SetColumn(pick, 1);
        grid.Children.Add(label);
        grid.Children.Add(pick);
        RefreshModeText();
        return grid;
    }

    private void RefreshModeText()
    {
        if (_modeText != null)
            _modeText.Text = Asset.PivotMode == SharedPivotMode.Individual ? "Individual Origins" : "Median Point";
    }

    /// <summary>
    /// The section model at the playhead. <paramref name="laneStart"/> = the timeline frame of local time 0 on the reference clip: the lanes draw LOCAL time, so the keys are
    /// handed over shifted by it (a key at timeline frame 90 on a clip starting at 60 sits at local 30, under the same playhead as the clip's own keys).
    /// </summary>
    public SectionModel BuildModel(int laneStart)
    {
        int frame = Math.Max(0, _frame());
        EffectRef t = EffectRegistry.Transform.Ref;
        ClipEffects? fx = Asset.Effects;

        var rows = new List<RowModel>(Keys.Length);
        foreach (string key in Keys)
        {
            ParamDef param = Def.FindParam(key)!;
            bool animated = ClipEffects.IsAnimated(fx, t, key);
            bool dormant = ClipEffects.HasDormantKeys(fx, t, key);

            IReadOnlyList<Keyframe> keys = animated || dormant ? ClipEffects.KeysOf(fx, t, key).Select(k => k with { Frame = k.Frame - laneStart }).ToList() : [];
            bool hasPrev = false;
            bool hasNext = false;
            if (animated)
            {
                ClipEffects.NeighbourKeys(fx, t, key, frame, out int? previous, out int? next);
                hasPrev = previous != null;
                hasNext = next != null;
            }

            rows.Add(new RowModel(
                param,
                ClipEffects.Get(fx, t, key, frame),
                Components.None,
                ClipEffects.IsOverridden(fx, t, key),
                true,
                animated,
                animated && ClipEffects.HasKeyAt(fx, t, key, frame),
                hasPrev,
                hasNext,
                keys,
                dormant,
                animated,
                true,
                SharedTransforms.ShownComponents(Asset, key, frame) // flat group: X / Y of position, pivot and scale + the Z roll; one 3D member brings every axis back (same rule as a clip's own Transform)
            ));
        }

        RefreshModeText();
        return new SectionModel(Def, GroupRef, SharedTransforms.IsEnabled(Asset) ? ToggleState.On : ToggleState.Off, ClipEffects.IsEffectModified(fx, t), rows, ClipEffects.HasAnyKeys(fx, t));
    }

    // ---- keys the lanes report (LOCAL time: shift by laneStart to get timeline frames) ----

    public void MoveKeys(IReadOnlyList<KeyRef> keys, int delta, int laneStart)
    {
        foreach (IGrouping<string, KeyRef> row in keys.GroupBy(k => k.Key))
            SharedTransforms.MoveKeys(Asset, row.Key, [.. row.Select(k => k.Frame + laneStart)], delta);
    }

    public void DeleteKeys(IReadOnlyList<KeyRef> keys, int laneStart)
    {
        foreach (IGrouping<string, KeyRef> row in keys.GroupBy(k => k.Key))
            SharedTransforms.DeleteKeys(Asset, row.Key, [.. row.Select(k => k.Frame + laneStart)]);
    }

    public void SetInterpolation(IReadOnlyList<KeyRef> keys, Interpolation interpolation, int laneStart)
    {
        foreach (IGrouping<string, KeyRef> row in keys.GroupBy(k => k.Key))
            SharedTransforms.SetKeyInterpolation(Asset, row.Key, [.. row.Select(k => k.Frame + laneStart)], interpolation);
    }

    public void SetSpeedCurve(IReadOnlyList<KeyRef> keys, SpeedCurve? curve, int laneStart)
    {
        foreach (IGrouping<string, KeyRef> row in keys.GroupBy(k => k.Key))
            SharedTransforms.SetKeySpeedCurve(Asset, row.Key, [.. row.Select(k => k.Frame + laneStart)], curve);
    }

    public void EditKey(KeyRef key, ParamValue value, Components mask, int delta, int laneStart)
    {
        int frame = key.Frame + laneStart;
        // Value first (at the key's current frame), then the move: one undo step each, like a clip's EditKey records them together
        if (mask != Components.None)
            SharedTransforms.SetKeyValue(Asset, key.Key, frame, value, mask);
        if (delta != 0)
            SharedTransforms.MoveKeys(Asset, key.Key, [frame], delta);
    }

    // ---- IParamEditor: what the rows ask for ----

    void IParamEditor.Commit(EffectRef fx, string key, ParamValue value, Components mask) =>
        SharedTransforms.SetParam(Asset, key, value, mask, _frame());

    void IParamEditor.CommitMany(EffectRef fx, IReadOnlyList<(string Key, ParamValue Value, Components Mask)> values, string label) =>
        SharedTransforms.SetParams(Asset, label, [.. values.Select(v => new SharedTransforms.ParamChange(v.Key, v.Value, v.Mask))], _frame());

    void IParamEditor.BeginScrub(EffectRef fx, string key)
    {
        _basis = Asset.Effects;
        _scrubKey = key;
        _scrubMask = Components.None;
    }

    void IParamEditor.Scrub(ParamValue value, Components mask)
    {
        if (_scrubKey == null)
            return;
        _scrubMask = mask;
        SharedTransforms.PreviewParam(Asset, _basis, _scrubKey, value, mask, _frame());
    }

    void IParamEditor.EndScrub(bool commit)
    {
        if (_scrubKey == null)
            return;
        string key = _scrubKey;
        Components mask = _scrubMask;
        ClipEffects? basis = _basis;
        _scrubKey = null;
        _basis = null;

        // The value the drag ended on is what the preview left in the group
        ParamValue last = SharedTransforms.GetParamFrom(Asset.Effects, key, _frame());
        SharedTransforms.EndPreview(Asset, basis);
        if (commit && mask != Components.None)
            SharedTransforms.SetParam(Asset, key, last, mask, _frame());
    }

    void IParamEditor.ResetParam(EffectRef fx, string key) => SharedTransforms.ResetParam(Asset, key, _frame());

    void IParamEditor.ResetEffect(EffectRef fx) => SharedTransforms.ResetAll(Asset, _frame());

    void IParamEditor.ClearKeyframes(EffectRef fx, string? key) => SharedTransforms.ClearKeys(Asset, key, _frame());

    void IParamEditor.SetSectionEnabled(EffectRef fx, bool enabled) => SharedTransforms.SetEnabled(Asset, enabled);

    void IParamEditor.RemoveEffect(EffectRef fx) => SharedTransforms.Remove(_targets());

    void IParamEditor.MoveEffect(EffectRef fx, int delta)
    {
        // A group is not in the effect list: nothing to reorder
    }

    void IParamEditor.SetActive(EffectRef fx, string key) => _setActive(fx, key);

    void IParamEditor.SetAnimated(EffectRef fx, string key, bool animated) => SharedTransforms.SetAnimated(Asset, key, animated, _frame());

    void IParamEditor.ToggleKeyframe(EffectRef fx, string key) => SharedTransforms.ToggleKey(Asset, key, _frame());

    void IParamEditor.GoToKeyframe(EffectRef fx, string key, bool forward)
    {
        if (SharedTransforms.NeighbourKey(Asset, key, _frame(), forward) is { } frame)
            SparkyEdit.TimelinePanel.PlaybackManager.Instance.SetPlayheadFrame(Math.Max(0, frame));
    }
}
