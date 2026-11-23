namespace SparkyEdit.TransitionsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Globalization;
using Avalonia.VisualTree;

/// <summary>
/// "Max [ ] %   Duration [ ] s": the boxes that limit how long a new transition may be and set how long it is (see <see cref="TransitionLengthLimit"/>). Empty = no limit / the transition's own default length.
/// The Visual and the Text tab of the Transitions panel each show one; they read and write the same <see cref="TransitionLengthLimit.Current"/>, so they always agree.
/// </summary>
public sealed class TransitionLimitBar : StackPanel
{
    private readonly TextBox _percent;
    private readonly TextBox _duration;
    private bool _updating;
    private TopLevel? _topLevel;

    // Avalonia 12 has no ClearFocus: focus is taken out of a box by moving it to this empty, invisible, zero-size element (it handles no keys)
    private readonly Border _focusSink = new() { Width = 0, Height = 0, Margin = new Thickness(-4, 0, 0, 0), Focusable = true, IsHitTestVisible = false };

    public TransitionLimitBar()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 4;
        Margin = new Thickness(8, 0);
        VerticalAlignment = VerticalAlignment.Center;

        _percent = MakeBox("Longest a transition may be, as a share of each clip it sits on (10 = 10 % of that clip). Empty = no limit.");
        _duration = MakeBox("How long the transition is, in seconds (0.5 = half a second), instead of its default length. Empty = the default. Applying again re-times a transition that is already there. The max % on the left still applies, and a transition never takes more than half of a clip.", "auto");
        _percent.TextChanged += (_, _) => Push();
        _duration.TextChanged += (_, _) => Push();

        Children.Add(MakeLabel("Max"));
        Children.Add(_percent);
        Children.Add(MakeLabel("%"));
        var label = MakeLabel("Duration");
        label.Margin = new Thickness(8, 0, 0, 0);
        Children.Add(label);
        Children.Add(_duration);
        Children.Add(MakeLabel("s"));
        Children.Add(_focusSink);
        Show(TransitionLengthLimit.Current);
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        TransitionLengthLimit.Changed += OnLimitChanged;
        Show(TransitionLengthLimit.Current);

        // A click anywhere outside the boxes (another panel, the timeline, the preview ...) takes the keyboard focus out of them: a box otherwise keeps its caret until another control asks for focus
        _topLevel = TopLevel.GetTopLevel(this);
        _topLevel?.AddHandler(InputElement.PointerPressedEvent, OnAnyPointerPressed, RoutingStrategies.Tunnel);
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        TransitionLengthLimit.Changed -= OnLimitChanged;
        _topLevel?.RemoveHandler(InputElement.PointerPressedEvent, OnAnyPointerPressed);
        _topLevel = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_topLevel?.FocusManager?.GetFocusedElement() is not TextBox focused || !IsOurBox(focused))
            return;

        // A press on one of the boxes themselves keeps (or moves) the focus there
        if (e.Source is Visual source && IsOurBox(source))
            return;

        _focusSink.Focus();
    }

    /// <summary>true when <paramref name="element"/> is one of this bar's boxes or sits inside one (the text, the caret ...).</summary>
    private bool IsOurBox(object element)
    {
        if (element is not Visual visual)
            return false;
        foreach (TextBox box in new[] { _percent, _duration })
        {
            if (ReferenceEquals(visual, box) || box.IsVisualAncestorOf(visual))
                return true;
        }
        return false;
    }

    private void OnLimitChanged() => Show(TransitionLengthLimit.Current);

    private static TextBox MakeBox(string tip, string watermark = "off")
    {
        var box = new TextBox
        {
            Width = 48,
            Height = 24,
            MinHeight = 24,
            Padding = new Thickness(4, 0),
            FontSize = 11,
            Watermark = watermark,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(box, tip);
        return box;
    }

    private static TextBlock MakeLabel(string text) => new() { Text = text, FontSize = 11, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center };

    /// <summary>A number of a box (a comma counts as the decimal point), or null when it is empty or not a positive number.</summary>
    private static double? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        string normal = text.Trim().Replace(',', '.');
        return double.TryParse(normal, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value > 0 && double.IsFinite(value) ? value : null;
    }

    private void Push()
    {
        if (_updating)
            return;
        double? percent = Parse(_percent.Text);
        TransitionLengthLimit.Current = new TransitionLengthLimit(percent is double p ? Math.Min(p, 100) : null, null, Parse(_duration.Text));
    }

    /// <summary>Another bar changed the limit: show it here, unless this box already says the same (so typing "0." is not rewritten).</summary>
    private void Show(TransitionLengthLimit limit)
    {
        _updating = true;
        try
        {
            if (Parse(_percent.Text) != limit.MaxPercent)
                _percent.Text = limit.MaxPercent?.ToString(CultureInfo.InvariantCulture) ?? "";
            if (Parse(_duration.Text) != limit.DurationSeconds)
                _duration.Text = limit.DurationSeconds?.ToString(CultureInfo.InvariantCulture) ?? "";
        }
        finally
        {
            _updating = false;
        }
    }
}
