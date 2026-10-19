namespace SparkyEdit.EffectControlsPanel;

using Avalonia.Input;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>What the keyboard can do in the Effect Controls panel. They act on the ACTIVE parameter (the row last hovered or clicked).</summary>
public enum EffectShortcutAction
{
    ZoomIn, // keyframe lanes
    ZoomOut,
    ZoomToFit,
    DeleteKeyframes, // the selected keys; none selected = the key at the playhead of the active parameter
    ToggleKeyframe, // add / remove a key at the playhead
    InsertKeyframe, // S: add a key at the playhead for the active parameter (never removes one)
    InsertKeyframesAll, // W: add a key at the playhead for every parameter that has keyframing on
    DeleteKeyframesAtPlayhead, // Shift+R: remove every key at the playhead, on every parameter
    ToggleAnimation, // the stopwatch
    PreviousKeyframe, // of the active parameter (J / L)
    NextKeyframe,
    PreviousAnyKeyframe, // of every parameter (Up / Down)
    NextAnyKeyframe,
    CopyKeyframes,
    CutKeyframes,
    PasteKeyframes,
    ResetParam,
    ResetEffect,
}

/// <summary>What the shortcuts need from the keyframe lanes (the panel forwards to its canvas).</summary>
public interface IEffectLaneActions
{
    void ZoomBy(double factor);
    void ZoomToFit();

    /// <summary>false = no key was selected.</summary>
    bool DeleteSelectedKeys();

    IReadOnlyList<KeyRef> GetSelectedKeys();

    /// <summary>Replaces the selection (empty = clear it).</summary>
    void SelectKeys(IEnumerable<KeyRef> keys);

    /// <summary>The speed curve editor has the keyboard (it is showing AND focused): the panel's own shortcuts are not offered.</summary>
    bool IsCurveEditorOpen { get; }
}

/// <summary>
/// Shortcuts of the Effect Controls panel (the same keys as the timeline where the meaning matches: A / D zoom, R / Delete delete,
/// Up / Down walk the edit points, which here are the keyframes of ALL parameters; J / L walk those of the active one;
/// Ctrl+C / X / V copy, cut and paste keyframes; K toggles a key of the active parameter, S inserts one there, W inserts one on every
/// parameter whose keyframing is on). Only asked while <see cref="SparkyContext.FocusedPanel"/> is Effects (see
/// <see cref="PanelShortcuts"/>), so none of these keys exist for the timeline and the timeline's keys (S = split, C = nest ...)
/// do not exist here. Transport keys (Space, arrows, Home / End, Ctrl+Z) stay global: the ShortcutManager lets them through.
/// </summary>
public sealed class EffectShortcutManager : IPanelShortcutHandler
{
    public static readonly Dictionary<KeyGesture, EffectShortcutAction> KeyMap = new()
    {
        [new KeyGesture(Key.A)] = EffectShortcutAction.ZoomIn,
        [new KeyGesture(Key.D)] = EffectShortcutAction.ZoomOut,
        [new KeyGesture(Key.OemBackslash)] = EffectShortcutAction.ZoomToFit,
        [new KeyGesture(Key.R)] = EffectShortcutAction.DeleteKeyframes,
        [new KeyGesture(Key.Delete)] = EffectShortcutAction.DeleteKeyframes,
        [new KeyGesture(Key.Back)] = EffectShortcutAction.DeleteKeyframes,
        [new KeyGesture(Key.Up)] = EffectShortcutAction.NextAnyKeyframe, // Up: left to right
        [new KeyGesture(Key.Down)] = EffectShortcutAction.PreviousAnyKeyframe, // Down: right to left
        [new KeyGesture(Key.C, KeyModifiers.Control)] = EffectShortcutAction.CopyKeyframes,
        [new KeyGesture(Key.X, KeyModifiers.Control)] = EffectShortcutAction.CutKeyframes,
        [new KeyGesture(Key.V, KeyModifiers.Control)] = EffectShortcutAction.PasteKeyframes,
        [new KeyGesture(Key.K)] = EffectShortcutAction.ToggleKeyframe,
        [new KeyGesture(Key.S)] = EffectShortcutAction.InsertKeyframe,
        [new KeyGesture(Key.W)] = EffectShortcutAction.InsertKeyframesAll,
        [new KeyGesture(Key.R, KeyModifiers.Shift)] = EffectShortcutAction.DeleteKeyframesAtPlayhead,
        [new KeyGesture(Key.K, KeyModifiers.Shift)] = EffectShortcutAction.ToggleAnimation,
        [new KeyGesture(Key.J)] = EffectShortcutAction.PreviousKeyframe,
        [new KeyGesture(Key.L)] = EffectShortcutAction.NextKeyframe,
        [new KeyGesture(Key.Back, KeyModifiers.Control)] = EffectShortcutAction.ResetParam,
        [new KeyGesture(Key.Back, KeyModifiers.Control | KeyModifiers.Shift)] = EffectShortcutAction.ResetEffect,
    };

    /// <summary>The copied keys (their values and interpolation, local times). Shared by all panels, survives a selection change.</summary>
    private static IReadOnlyList<KeyCopy> _keyClipboard = [];

    private readonly IEffectCommands _commands;
    private readonly Func<(EffectRef Fx, string Key)?> _activeParam;
    private readonly IEffectLaneActions _lanes;

    public AppPanel Panel => AppPanel.Effects;

    public static event Action<EffectShortcutAction>? ShortcutExecuted;

    public EffectShortcutManager(IEffectCommands commands, Func<(EffectRef Fx, string Key)?> activeParam, IEffectLaneActions lanes)
    {
        _lanes = lanes;
        _commands = commands;
        _activeParam = activeParam;
    }

    public bool TryHandle(KeyEventArgs e)
    {
        if (_lanes.IsCurveEditorOpen)
            return false; // S / W / K / Delete must not act on keyframes while a curve is being shaped

        foreach ((KeyGesture gesture, EffectShortcutAction action) in KeyMap)
        {
            if (!gesture.Matches(e))
                continue;

            Execute(action);
            ShortcutExecuted?.Invoke(action);
            return true; // a key of this panel is consumed even when there is nothing to act on
        }
        return false;
    }

    private void Execute(EffectShortcutAction action)
    {
        // Lane view: no clip needed
        switch (action)
        {
            case EffectShortcutAction.ZoomIn:
                _lanes.ZoomBy(1.25);
                return;
            case EffectShortcutAction.ZoomOut:
                _lanes.ZoomBy(1 / 1.25);
                return;
            case EffectShortcutAction.ZoomToFit:
                _lanes.ZoomToFit();
                return;
        }

        IReadOnlyList<Clip> targets = _commands.GetTargets();
        if (targets.Count == 0)
            return;

        (EffectRef Fx, string Key)? active = _activeParam();

        switch (action)
        {
            case EffectShortcutAction.DeleteKeyframes:
                if (!_lanes.DeleteSelectedKeys() && active is { } a && TargetKeyAtPlayhead(targets, a.Fx, a.Key) is { } key)
                    _commands.DeleteKeys(targets, [key]);
                return;

            // Up / Down: the previous / next keyframe of ANY parameter, wherever the pointer is
            case EffectShortcutAction.PreviousAnyKeyframe:
            case EffectShortcutAction.NextAnyKeyframe:
                GoToAnyKeyframe(targets, action == EffectShortcutAction.NextAnyKeyframe);
                return;

            // J / L: the previous / next keyframe of the active parameter (the row last hovered or clicked); with none, of any of them
            case EffectShortcutAction.PreviousKeyframe:
            case EffectShortcutAction.NextKeyframe:
            {
                bool forward = action == EffectShortcutAction.NextKeyframe;
                if (active is { } p)
                    _commands.GoToKeyframe(targets, p.Fx, p.Key, forward);
                else
                    GoToAnyKeyframe(targets, forward);
                return;
            }

            // W: every parameter that has keyframing on, wherever the pointer is
            case EffectShortcutAction.InsertKeyframesAll:
                _commands.AddKeyframesToAnimated(targets);
                return;

            // Shift+R: every key at the playhead, on every parameter, wherever the pointer is
            case EffectShortcutAction.DeleteKeyframesAtPlayhead:
                _commands.DeleteKeyframesAtPlayhead(targets);
                return;

            case EffectShortcutAction.CopyKeyframes:
                CopyKeys(targets, active, cut: false);
                return;

            case EffectShortcutAction.CutKeyframes:
                CopyKeys(targets, active, cut: true);
                return;

            case EffectShortcutAction.PasteKeyframes:
                PasteKeys(targets);
                return;
        }

        if (active is not { } act)
            return;

        switch (action)
        {
            case EffectShortcutAction.ToggleKeyframe:
                _commands.ToggleKeyframe(targets, act.Fx, act.Key);
                break;

            case EffectShortcutAction.InsertKeyframe:
                _commands.AddKeyframe(targets, act.Fx, act.Key);
                break;

            case EffectShortcutAction.ToggleAnimation:
                // Some clips animated, some not: the shortcut switches ALL on (like the stopwatch); only when all are animated does it switch them off
                bool animated = KeyAggregation.AllAnimated(targets, act.Fx, act.Key);
                _commands.SetAnimated(targets, act.Fx, act.Key, !animated);
                break;

            case EffectShortcutAction.ResetParam:
                _commands.ResetParam(targets, act.Fx, act.Key);
                break;

            case EffectShortcutAction.ResetEffect:
                _commands.ResetEffect(targets, act.Fx);
                break;
        }
    }

    /// <summary>The selected keys (local times); with none selected, the key at the playhead of the active parameter (same rule as Delete).</summary>
    private IReadOnlyList<KeyRef> KeysToCopy(IReadOnlyList<Clip> targets, (EffectRef Fx, string Key)? active)
    {
        IReadOnlyList<KeyRef> selected = _lanes.GetSelectedKeys();
        if (selected.Count > 0)
            return selected;
        if (active is { } a && TargetKeyAtPlayhead(targets, a.Fx, a.Key) is { } key)
            return [key];
        return [];
    }

    private void CopyKeys(IReadOnlyList<Clip> targets, (EffectRef Fx, string Key)? active, bool cut)
    {
        IReadOnlyList<KeyRef> keys = KeysToCopy(targets, active);
        if (keys.Count == 0)
            return;

        IReadOnlyList<KeyCopy> copies = _commands.CopyKeys(targets, keys);
        if (copies.Count == 0)
            return;
        _keyClipboard = copies;

        if (cut)
        {
            _commands.DeleteKeys(targets, keys);
            _lanes.SelectKeys([]);
        }
    }

    /// <summary>Pastes at the playhead's local time: the earliest copied key lands on it, the others keep their distance. Every selected clip gets the keys that fall inside it. Needs the playhead inside at least one clip.</summary>
    private void PasteKeys(IReadOnlyList<Clip> targets)
    {
        if (_keyClipboard.Count == 0)
            return;

        int playhead = _commands.LocalPlayhead(targets); // local time: the earliest copied key lands on it in EVERY clip
        if (!AnyCovers(targets, playhead))
            return;

        int earliest = int.MaxValue;
        foreach (KeyCopy c in _keyClipboard)
            earliest = Math.Min(earliest, c.Key.Frame);
        int shift = playhead - earliest;

        _commands.PasteKeys(targets, _keyClipboard, shift);

        // The pasted keys become the selection (keys that did not fit in any clip are not selected: they were not pasted)
        var pasted = new List<KeyRef>(_keyClipboard.Count);
        foreach (KeyCopy c in _keyClipboard)
        {
            int frame = c.Key.Frame + shift;
            if (AnyCovers(targets, frame))
                pasted.Add(new KeyRef(c.Fx, c.Param, frame));
        }
        _lanes.SelectKeys(pasted);
    }

    private static bool AnyCovers(IReadOnlyList<Clip> targets, int frame)
    {
        foreach (Clip clip in targets)
        {
            if (KeyAggregation.Covers(clip, frame))
                return true;
        }
        return false;
    }

    /// <summary>The key of the parameter exactly at the playhead (local time), when any clip has one there.</summary>
    private KeyRef? TargetKeyAtPlayhead(IReadOnlyList<Clip> targets, EffectRef fx, string key)
    {
        int playhead = _commands.LocalPlayhead(targets);
        return KeyAggregation.AnyKeyAt(targets, fx, key, playhead) ? new KeyRef(fx, key, playhead) : null;
    }

    /// <summary>The nearest shown keyframe of ANY parameter of the targets, before / after the playhead.</summary>
    private void GoToAnyKeyframe(IReadOnlyList<Clip> targets, bool forward)
    {
        int playhead = _commands.LocalPlayhead(targets);
        int? best = null;
        foreach (EffectDef def in EffectRegistry.All)
        {
            foreach (ParamDef param in def.Params)
            {
                if (KeyAggregation.NearestKey(targets, def.Ref, param.Key, playhead, forward) is not { } frame)
                    continue;
                if (best == null || (forward ? frame < best : frame > best))
                    best = frame;
            }
        }

        if (best is { } target)
            _commands.SetLocalPlayhead(targets, target);
    }
}
