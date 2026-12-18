namespace SparkyEdit;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

public sealed class InputDispatcher
{
    public static InputDispatcher Instance { get; } = new();
    private readonly List<ListenerRegistration> _listeners = [];
    private IInputListener? _capturedDragListener;
    private TopLevel? _activeTopLevel;

    // ==========================================
    // INTERSECTION SNAPSHOT STATE
    // ==========================================
    private ImmutableArray<IntersectingElement> _interactionStartElements = ImmutableArray<IntersectingElement>.Empty;
    private ImmutableArray<IntersectingElement> _hoverStartElements = ImmutableArray<IntersectingElement>.Empty;
    private bool _isHoverActive;

    // ==========================================
    // AUTO-DRAG STATE
    // ==========================================
    private bool _isButtonHeld;
    private MouseButton _heldButton;

    public bool IsDragging => _capturedDragListener != null || _isButtonHeld;
    public IInputListener? CapturedDragListener => _capturedDragListener;
    public Modifiers CurrentModifiers { get; private set; } = Modifiers.None;
    public Point LastPointerPosition { get; private set; }
    public ImmutableArray<IntersectingElement> CurrentInteractionStartElements => _interactionStartElements;
    public ImmutableArray<IntersectingElement> CurrentHoverStartElements => _hoverStartElements;
    public event Action<IInputListener?>? DragCaptureChanged;

    /// <summary>A modifier key was pressed or released while no drag is in progress (Shift / Ctrl / Alt / Meta).</summary>
    public event Action? ModifiersChanged;

    /// <summary>The window that produced the most recent pointer event (positions in a context are relative to it).</summary>
    public TopLevel? ActiveTopLevel => _activeTopLevel;

    /// <summary>The pointer left the window (not raised while a drag is in progress).</summary>
    public event Action? PointerLeft;

    private InputDispatcher() { }

    /// <summary>
    /// A popup's events bubble/tunnel through the popup's parent chain, so a click on a popup window is also raised on
    /// the MAIN window, with the position translated into main-window coordinates (i.e. "under" the popup). Handling it
    /// there makes the click look like it landed on whatever is beneath the popup. Each window must only handle events
    /// that originate inside itself.
    /// </summary>
    private static bool IsForeignSource(TopLevel top, RoutedEventArgs e) =>
        e.Source is Visual source
        && TopLevel.GetTopLevel(source) is { } sourceTop
        && !ReferenceEquals(sourceTop, top);

    private readonly List<Func<TopLevel, bool>> _ignoredWindows = [];

    /// <summary>
    /// Windows that handle their own pointer input (a floating card hosted in a Popup): pointer events of a window that matches are not
    /// dispatched to the listeners, so a click on the card is never taken for a click on the timeline or a panel underneath it.
    /// </summary>
    public void IgnoreTopLevel(Func<TopLevel, bool> matches)
    {
        if (!_ignoredWindows.Contains(matches))
            _ignoredWindows.Add(matches);
    }

    public void StopIgnoringTopLevel(Func<TopLevel, bool> matches) => _ignoredWindows.Remove(matches);

    private bool IsIgnored(TopLevel top)
    {
        for (int i = 0; i < _ignoredWindows.Count; i++)
        {
            if (_ignoredWindows[i](top))
                return true;
        }
        return false;
    }

    public void Initialize()
    {
        // 1. Pointer Down
        // 1. Pointer Down
        InputElement.PointerPressedEvent.AddClassHandler<TopLevel>(
            OnPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );

        // 2. Pointer Move (Drags & Hover)
        InputElement.PointerMovedEvent.AddClassHandler<TopLevel>(
            (top, e) =>
            {
                if (IsForeignSource(top, e) || IsIgnored(top)) return;
                SyncModifiers(e.KeyModifiers);
                var props = e.GetCurrentPoint(top).Properties;
                var button = props.IsLeftButtonPressed ? MouseButton.Primary :
                             props.IsRightButtonPressed ? MouseButton.Secondary :
                             props.IsMiddleButtonPressed ? MouseButton.Middle : MouseButton.None;
                MoveCore(top, e.GetPosition(top), button);
            },
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );

        // 3. Pointer Up
        InputElement.PointerReleasedEvent.AddClassHandler<TopLevel>(
            (top, e) =>
            {
                if (IsForeignSource(top, e) || IsIgnored(top)) return;
                SyncModifiers(e.KeyModifiers);
                ReleaseCore(top, e.GetPosition(top));
            },
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );

        // 4. Pointer Wheel
        InputElement.PointerWheelChangedEvent.AddClassHandler<TopLevel>(
            (top, e) =>
            {
                if (IsForeignSource(top, e) || IsIgnored(top)) return;
                SyncModifiers(e.KeyModifiers);
                WheelCore(top, e.GetPosition(top), e.Delta.Y);
            },
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );

        // 5. Pointer Exit
        InputElement.PointerExitedEvent.AddClassHandler<TopLevel>(
            (top, e) =>
            {
                if (IsForeignSource(top, e) || IsIgnored(top)) return;
                if (!IsDragging)
                {
                    _isHoverActive = false;
                    _hoverStartElements = ImmutableArray<IntersectingElement>.Empty;
                    PointerLeft?.Invoke();
                }
            },
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );

        // 6. Modifier Tracking
        InputElement.KeyDownEvent.AddClassHandler<TopLevel>(
            (top, e) => HandleKey(top, e.KeyModifiers, isDown: true),
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );
        InputElement.KeyUpEvent.AddClassHandler<TopLevel>(
            (top, e) => HandleKey(top, e.KeyModifiers, isDown: false),
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );
    }
    private void OnPointerPressed(TopLevel top, PointerPressedEventArgs e)
    {
        if (IsForeignSource(top, e) || IsIgnored(top)) return;
        SyncModifiers(e.KeyModifiers);
        var props = e.GetCurrentPoint(top).Properties;
        var button = props.IsLeftButtonPressed ? MouseButton.Primary :
                     props.IsRightButtonPressed ? MouseButton.Secondary :
                     props.IsMiddleButtonPressed ? MouseButton.Middle : MouseButton.None;

        PressCore(top, e.GetPosition(top), button, e.ClickCount);
    }

    // ==========================================
    // NATIVE (HWND) INPUT INJECTION
    // Native child windows (e.g. the Veldrid timeline canvas inside a NativeControlHost)
    // swallow Win32 mouse messages, so Avalonia's TopLevel never raises pointer events for them.
    // The native host forwards its messages here; positions are TopLevel-relative DIPs.
    // ==========================================
    public void InjectPress(TopLevel top, Point pos, MouseButton button, Modifiers mods, int clickCount)
    {
        CurrentModifiers = mods;
        // Only the timeline canvas injects native input, so a press here always lands in the timeline
        SparkyContext.FocusedPanel = AppPanel.Timeline;
        PressCore(top, pos, button, clickCount, resolveFocusedPanel: false);
    }

    public void InjectMove(TopLevel top, Point pos, MouseButton heldButton, Modifiers mods)
    {
        CurrentModifiers = mods;
        MoveCore(top, pos, heldButton);
    }

    public void InjectRelease(TopLevel top, Point pos, Modifiers mods)
    {
        CurrentModifiers = mods;
        ReleaseCore(top, pos);
    }

    public void InjectWheel(TopLevel top, Point pos, Modifiers mods, double deltaNotches)
    {
        CurrentModifiers = mods;
        WheelCore(top, pos, deltaNotches);
    }

    // ==========================================
    // SHARED CORE (used by Avalonia events AND native injection)
    // ==========================================
    private void PressCore(TopLevel top, Point pos, MouseButton button, int clickCount, bool resolveFocusedPanel = true)
    {
        _activeTopLevel = top;
        LastPointerPosition = pos;

        _isHoverActive = false;
        _hoverStartElements = ImmutableArray<IntersectingElement>.Empty;
        _interactionStartElements = GetIntersectingElements(top, LastPointerPosition);
        if (resolveFocusedPanel)
            UpdateFocusedPanel(_interactionStartElements);
        var ctx = CreateContext(top, LastPointerPosition, CurrentModifiers, button, _interactionStartElements);

        if (button != MouseButton.None)
        {
            _isButtonHeld = true;
            _heldButton = button;
        }

        DispatchClick(InputPhase.Begin, ctx);
        DispatchDrag(InputPhase.Begin, ctx);

        if (button == MouseButton.Primary && clickCount == 2)
            DispatchDoubleClick(ctx);

        if (button == MouseButton.Secondary)
            DispatchContextMenu(ctx);
    }
    /// <summary>
    /// A press decides which panel has focus: the first hit element that sits inside a known panel wins. Presses on
    /// the context menu / notification overlays leave the focus alone (clicking a menu item must not steal it from
    /// the panel the menu belongs to); a press on anything else (empty window, other windows) clears it.
    /// </summary>
    private static void UpdateFocusedPanel(ImmutableArray<IntersectingElement> elements)
    {
        foreach (var hit in elements)
        {
            foreach (var visual in hit.element.GetSelfAndVisualAncestors())
            {
                if (visual is global::SparkyEdit.Features.ContextMenuView or global::SparkyEdit.Features.NotificationView)
                    return;

                if (visual is global::SparkyEdit.AssetPanel.AssetPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.Assets;
                    return;
                }

                if (visual is global::SparkyEdit.EffectControlsPanel.EffectControlsPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.Effects;
                    return;
                }

                if (visual is global::SparkyEdit.TransitionControlsPanel.TransitionControlsPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.TransitionControls;
                    return;
                }

                if (visual is global::SparkyEdit.RecordPanel.RecordPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.Record;
                    return;
                }

                if (visual is global::SparkyEdit.TrackPanel.TrackPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.Track;
                    return;
                }

                if (visual is global::SparkyEdit.RotoPanel.RotoPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.Roto;
                    return;
                }

                if (visual is global::SparkyEdit.TtsPanel.TtsPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.Tts;
                    return;
                }

                if (visual is global::SparkyEdit.TranscribePanel.TranscribePanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.Transcribe;
                    return;
                }

                if (visual is global::SparkyEdit.SilencePanel.SilencePanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.Silence;
                    return;
                }

                if (visual is global::SparkyEdit.DepthPanel.DepthPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.DepthGen;
                    return;
                }

                if (visual is global::SparkyEdit.VocalIsolatorPanel.VocalIsolatorPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.VocalIsolator;
                    return;
                }

                if (visual is global::SparkyEdit.SlowMoPanel.SlowMoPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.SlowMo;
                    return;
                }

                if (visual is global::SparkyEdit.ViewerPanel.CameraViewerWindow)
                {
                    SparkyContext.FocusedPanel = AppPanel.Viewport;
                    return;
                }

                if (visual is global::SparkyEdit.SceneViewerPanel.SceneViewerPanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.SceneViewer;
                    return;
                }

                if (visual is global::SparkyEdit.TimelinePanel.TimelinePanelControl)
                {
                    SparkyContext.FocusedPanel = AppPanel.Timeline;
                    return;
                }
            }
        }

        SparkyContext.FocusedPanel = AppPanel.None;
    }

    private void MoveCore(TopLevel top, Point pos, MouseButton button)
    {
        _activeTopLevel = top;
        LastPointerPosition = pos;

        if (_capturedDragListener != null)
        {
            var ctx = CreateContext(top, pos, CurrentModifiers, button, _interactionStartElements);
            DispatchDrag(InputPhase.Update, ctx);
        }
        else if (button != MouseButton.None && !_interactionStartElements.IsEmpty)
        {
            // AUTO-DRAG: emit on actual movement only
            var ctx = CreateContext(top, pos, CurrentModifiers, button, _interactionStartElements);
            DispatchDrag(InputPhase.Update, ctx);
        }
        else
        {
            if (!_isHoverActive)
            {
                _hoverStartElements = GetIntersectingElements(top, pos);
                _isHoverActive = true;
            }
            var ctx = CreateContext(top, pos, CurrentModifiers, button, _hoverStartElements);
            DispatchHover(InputPhase.Update, ctx);
        }
    }

    private void ReleaseCore(TopLevel top, Point pos)
    {
        _activeTopLevel = top;
        LastPointerPosition = pos;

        _isButtonHeld = false;

        var ctx = CreateContext(top, pos, CurrentModifiers, _heldButton, _interactionStartElements);

        DispatchDrag(InputPhase.End, ctx);
        DispatchClick(InputPhase.End, ctx);

        ResetInteractionSnapshot();
    }

    private void WheelCore(TopLevel top, Point pos, double deltaY)
    {
        _activeTopLevel = top;
        LastPointerPosition = pos;
        var elements = IsDragging
            ? _interactionStartElements
            : GetIntersectingElements(top, pos);
        var ctx = CreateContext(top, pos, CurrentModifiers, MouseButton.None, elements);
        DispatchWheel(deltaY, ctx);
    }

    private void HandleKey(TopLevel top, KeyModifiers keyModifiers, bool isDown)
    {
        var prev = CurrentModifiers;
        SyncModifiers(keyModifiers);
        if (IsDragging && prev != CurrentModifiers)
        {
            var ctx = CreateContext(top, LastPointerPosition, CurrentModifiers, MouseButton.Primary, _interactionStartElements);
            DispatchDrag(InputPhase.Update, ctx);
        }
        else if (prev != CurrentModifiers)
        {
            ModifiersChanged?.Invoke();
        }
    }

    private void SyncModifiers(KeyModifiers keyModifiers)
    {
        var mod = Modifiers.None;
        if (keyModifiers.HasFlag(KeyModifiers.Shift)) mod |= Modifiers.Shift;
        if (keyModifiers.HasFlag(KeyModifiers.Control)) mod |= Modifiers.Ctrl;
        if (keyModifiers.HasFlag(KeyModifiers.Alt)) mod |= Modifiers.Alt;
        if (keyModifiers.HasFlag(KeyModifiers.Meta)) mod |= Modifiers.Meta;
        CurrentModifiers = mod;
    }

    private static InputContext CreateContext(
        TopLevel top,
        Point localPos,
        Modifiers mod,
        MouseButton button,
        ImmutableArray<IntersectingElement> elements
    )
    {
        return new InputContext(
            new UIPoint(localPos.X, localPos.Y),
            mod,
            button,
            elements
        );
    }

    public InputContext CreateCurrentInputContext(MouseButton button = MouseButton.Primary)
    {
        var elements = !_interactionStartElements.IsEmpty
            ? _interactionStartElements
            : _hoverStartElements;
        if (_activeTopLevel != null)
            return CreateContext(_activeTopLevel, LastPointerPosition, CurrentModifiers, button, elements);
        return new InputContext(
            new UIPoint(LastPointerPosition.X, LastPointerPosition.Y),
            CurrentModifiers,
            button,
            elements
        );
    }

    private static ImmutableArray<IntersectingElement> GetIntersectingElements(TopLevel top, Point position)
    {
        try
        {
            var hits = top.GetVisualsAt(position);
            if (hits is null) return ImmutableArray<IntersectingElement>.Empty;

            var builder = ImmutableArray.CreateBuilder<IntersectingElement>();
            foreach (var visual in hits.OfType<Visual>())
            {
                var localPt = top.TranslatePoint(position, visual);
                var localPoint = new UIPoint(localPt?.X ?? 0, localPt?.Y ?? 0);
                builder.Add(new IntersectingElement(visual, localPoint));
            }
            return builder.ToImmutable();
        }
        catch
        {
            return ImmutableArray<IntersectingElement>.Empty;
        }
    }

    /// <summary>
    /// An OS drag-and-drop (asset card -> timeline) swallows the mouse-up, so the release never reaches this dispatcher.
    /// Called when such a drag ends, to drop the stale "button held" state.
    /// </summary>
    public void EndExternalDrag()
    {
        _isButtonHeld = false;
        ResetInteractionSnapshot();
    }

    private void ResetInteractionSnapshot()
    {
        _interactionStartElements = ImmutableArray<IntersectingElement>.Empty;
        _hoverStartElements = ImmutableArray<IntersectingElement>.Empty;
        _isHoverActive = false;
    }

    // ==========================================
    // REGISTRATION & GESTURE CAPTURE
    // ==========================================
    public void Register(IInputListener listener, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(listener);
        if (_listeners.Any(entry => ReferenceEquals(entry.Listener, listener)))
            return;
        _listeners.Add(new ListenerRegistration(listener, priority));
        _listeners.Sort((a, b) => b.Priority.CompareTo(a.Priority));
    }

    public void Unregister(IInputListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        if (ReferenceEquals(_capturedDragListener, listener))
        {
            CancelDrag();
        }
        _listeners.RemoveAll(entry => ReferenceEquals(entry.Listener, listener));
    }

    public void CaptureDrag(IInputListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        if (_interactionStartElements.IsEmpty && _activeTopLevel != null)
        {
            _interactionStartElements = GetIntersectingElements(_activeTopLevel, LastPointerPosition);
        }
        _capturedDragListener = listener;
        DragCaptureChanged?.Invoke(listener);
    }

    public void ReleaseDrag(IInputListener? listener = null)
    {
        if (listener != null && !ReferenceEquals(_capturedDragListener, listener))
            return;
        _capturedDragListener = null;
        DragCaptureChanged?.Invoke(null);
        ResetInteractionSnapshot();
    }

    public void CancelDrag(InputContext? ctx = null)
    {
        if (_capturedDragListener == null) return;
        var listener = _capturedDragListener;
        _capturedDragListener = null;
        listener.Drag(InputPhase.Cancel, ctx ?? CreateCurrentInputContext());
        DragCaptureChanged?.Invoke(null);
        ResetInteractionSnapshot();
    }

    // ==========================================
    // EVENT DISPATCH ROUTING
    // ==========================================
    public void DispatchDrag(InputPhase phase, InputContext ctx)
    {
        if (_capturedDragListener != null)
        {
            var listener = _capturedDragListener;
            if (phase is InputPhase.End or InputPhase.Cancel)
            {
                _capturedDragListener = null;
                DragCaptureChanged?.Invoke(null);
            }
            listener.Drag(phase, ctx);
            if (phase is InputPhase.End or InputPhase.Cancel) ResetInteractionSnapshot();
            return;
        }

        for (int i = 0; i < _listeners.Count; i++)
        {
            _listeners[i].Listener.Drag(phase, ctx);

            // Only stop broadcasting if a listener explicitly captured the drag
            if (_capturedDragListener != null) break;
        }

        if (phase is InputPhase.End or InputPhase.Cancel) ResetInteractionSnapshot();
    }

    private IInputListener? _clickOwner;

    public bool DispatchClick(InputPhase phase, InputContext ctx)
    {
        if (phase == InputPhase.End && _clickOwner != null)
        {
            var owner = _clickOwner;
            _clickOwner = null;
            return owner.Click(phase, ctx);
        }

        for (int i = 0; i < _listeners.Count; i++)
        {
            var l = _listeners[i].Listener;
            if (l.Click(phase, ctx))
            {
                if (phase == InputPhase.Begin) _clickOwner = l;
                return true;
            }
        }
        return false;
    }

    public void DispatchHover(InputPhase phase, InputContext ctx)
    {
        if (IsDragging) return;
        for (int i = 0; i < _listeners.Count; i++)
        {
            _listeners[i].Listener.Hover(phase, ctx);
        }
    }

    public void DispatchWheel(double delta, InputContext ctx)
    {
        for (int i = 0; i < _listeners.Count; i++)
        {
            _listeners[i].Listener.Wheel(delta, ctx);
        }

        // A captured listener that is also registered already received the wheel above; don't deliver it twice.
        var captured = _capturedDragListener;
        if (captured != null && !_listeners.Any(entry => ReferenceEquals(entry.Listener, captured)))
        {
            captured.Wheel(delta, ctx);
        }
    }

    public void DispatchDoubleClick(InputContext ctx)
    {
        for (int i = 0; i < _listeners.Count; i++)
        {
            _listeners[i].Listener.DoubleClick(ctx);
        }
    }

    public void DispatchContextMenu(InputContext ctx)
    {
        for (int i = 0; i < _listeners.Count; i++)
        {
            _listeners[i].Listener.ContextMenu(ctx);
        }
    }

    public bool DispatchShortcut(ShortcutAction action)
    {
        for (int i = 0; i < _listeners.Count; i++)
        {
            if (_listeners[i].Listener.Shortcut(action)) return true;
        }
        return false;
    }

    private sealed record ListenerRegistration(IInputListener Listener, int Priority);
}