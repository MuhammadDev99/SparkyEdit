namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Generic;

/// <summary>
/// Track header. Layout comes from <see cref="TrackHeaderViewBlueprint"/> (TrackHeaderViewBlueprint.axaml):
/// this class instantiates it, clears the mockup colours and mounts the real controls into the named slots.
/// Slot names it expects: Root, ResizeHandle, HeaderButtons, TargetButton, RightSideButtons, SyncLockButton, LockButton, EnabledButton.
/// </summary>
public class TrackViewHeader : Border
{
    public Track Model { get; }
    public TrackViewState ViewState { get; }

    private readonly TargetButton _target;
    private readonly IconToggleButton _syncLock;
    private readonly IconToggleButton _lock;
    private readonly IconToggleButton _enabled;

    public TrackViewHeader(
        TrackViewState viewState,
        TimelineViewState timelineState,
        Action heightsChanged
    )
    {
        ViewState = viewState;
        Model = viewState.Model;

        Height = viewState.Height;
        Background = ThemeColors.Neutral[2];
        BorderBrush = ThemeColors.Neutral[4];
        BorderThickness = new Thickness(0, 0, 1, 1);

        var blueprint = new TrackHeaderViewBlueprint();

        // The blueprint's sizes/colours are for the design-time preview. At runtime the host Border
        // (and Config.Min/MaxTrackHeight) own the size, and the mockup colours must not show.
        var root = Slot<Grid>(blueprint, "Root");
        root.Background = null;
        root.Width = double.NaN;
        root.MinHeight = 0;
        root.MaxHeight = double.PositiveInfinity;

        // null (not Transparent) so these containers never swallow pointer events meant for the handle.
        var buttons = Slot<Grid>(blueprint, "HeaderButtons");
        buttons.Background = null;
        buttons.VerticalAlignment = VerticalAlignment.Center;
        Slot<Grid>(blueprint, "RightSideButtons").Background = null;

        // Control sizes come from the blueprint: icon buttons fill their slot width, the target button
        // takes the height of the button row.
        _target = new TargetButton(Model.Label, Model.IsTargeted, buttons.Height);
        Mount(Slot<Border>(blueprint, "TargetButton"), _target);

        _syncLock = MountIcon(blueprint, "SyncLockButton");
        _lock = MountIcon(blueprint, "LockButton");
        _enabled = MountIcon(blueprint, "EnabledButton");

        // Shift+click applies the clicked track's new state to EVERY track
        _target.Click += () => Toggle(_target.ClickModifiers, Model.IsTargeted, TimelineEditor.Tracks.SetTargeted);
        _syncLock.Click += () => Toggle(_syncLock.ClickModifiers, Model.IsSyncLocked, TimelineEditor.Tracks.SetSyncLocked);
        _lock.Click += () => Toggle(_lock.ClickModifiers, Model.IsLocked, TimelineEditor.Tracks.SetLocked);
        _enabled.Click += () => Toggle(_enabled.ClickModifiers, Model.IsEnabled, TimelineEditor.Tracks.SetEnabled);

        // The handle is taller than the blueprint's 3px strip, so lift it above the button row.
        var handleSlot = Slot<Border>(blueprint, "ResizeHandle");
        Mount(handleSlot, new TrackResizeHandle(viewState, timelineState, heightsChanged));
        handleSlot.ZIndex = 10;

        Child = blueprint;

        Refresh();
    }

    /// <summary>Re-reads the model flags. Called when the engine reports the track changed.</summary>
    public void Refresh()
    {
        _target.IsTargeted = Model.IsTargeted;
        _target.Label = Model.Label;

        Set(_syncLock, Model.IsSyncLocked ? BarsIcon.Enabled : BarsIcon.Disabled, Model.IsSyncLocked ? On : Off);
        Set(_lock, Model.IsLocked ? LockIcon.Locked : LockIcon.Unlocked, Model.IsLocked ? ThemeColors.Warning[8] : On);
        Set(_enabled, Model.IsEnabled ? EnabledIcon.On : EnabledIcon.Off, Model.IsEnabled ? On : Off);
    }

    public void SyncHeight() => Height = ViewState.Height;

    private static IBrush On => ThemeColors.Neutral[13];
    private static IBrush Off => ThemeColors.Neutral[8];

    /// <summary>Flips this track's flag; with Shift held the same new value goes to every track on the timeline.</summary>
    private void Toggle(KeyModifiers modifiers, bool current, Action<IReadOnlyList<Track>, bool> set)
    {
        IReadOnlyList<Track> targets = modifiers.HasFlag(KeyModifiers.Shift) ? TimelineContext.Instance.ActiveTimeline!.Tracks : [Model];
        set(targets, !current);
    }

    private static void Set(IconToggleButton button, IconDrawAction icon, IBrush color)
    {
        button.IconDraw = icon;
        button.IconColor = color;
    }

    // ---- blueprint helpers ----

    /// <summary>Finds a named blueprint element. Throws if missing so a rename in the AXAML fails loudly.</summary>
    private static T Slot<T>(TrackHeaderViewBlueprint blueprint, string name) where T : Control =>
        blueprint.FindControl<T>(name)
        ?? throw new InvalidOperationException($"TrackHeaderViewBlueprint has no {typeof(T).Name} named '{name}'.");

    private static void Mount(Border slot, Control content)
    {
        slot.Background = null;
        slot.Child = content;
    }

    private static IconToggleButton MountIcon(TrackHeaderViewBlueprint blueprint, string name)
    {
        var slot = Slot<Border>(blueprint, name);
        var button = new IconToggleButton(slot.Width);
        Mount(slot, button);
        return button;
    }
}

/// <summary>Thin strip on the top edge of a header. Drag up/down to resize the track; Shift resizes all tracks.</summary>
public class TrackResizeHandle : Control
{
    private readonly TrackViewState _track;
    private readonly TimelineViewState _state;
    private readonly Action _heightsChanged;

    private TrackResize? _resize;
    private bool _isHovered;

    public TrackResizeHandle(TrackViewState track, TimelineViewState state, Action heightsChanged)
    {
        _track = track;
        _state = state;
        _heightsChanged = heightsChanged;

        Height = 6;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Top;
        Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
        ZIndex = 10;
    }

    private double PointerY(PointerEventArgs e) =>
        e.GetPosition(TopLevel.GetTopLevel(this)).Y;

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _isHovered = true;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _isHovered = false;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var resize = new TrackResize(_state, _track, PointerY(e), _heightsChanged);
        if (!resize.IsValid)
            return;

        _resize = resize;
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_resize == null)
            return;

        _resize.Update(PointerY(e), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_resize == null)
            return;

        _resize.Update(PointerY(e), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        _resize = null;
        e.Pointer.Capture(null);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _resize = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 0 || h <= 0)
            return;

        // Hit area only, unless hovered or dragging.
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, w, h));

        if (!_isHovered && _resize == null)
            return;

        IBrush line = ThemeColors.Cyan[7];
        IBrush grip = ThemeColors.Cyan[8];
        double gripWidth = 36.0;

        context.FillRectangle(line, new Rect(0, 0, w, 1.0));
        context.DrawRectangle(grip, null, new Rect((w - gripWidth) / 2.0, 0, gripWidth, 2.0), 1.0, 1.0);
    }
}