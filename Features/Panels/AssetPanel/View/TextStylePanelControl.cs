namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.EffectControlsPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Features;
using System;
using System.Collections.Generic;
using System.Linq;
using TCore = global::SparkyEdit.TimelinePanel.Core;

/// <summary>
/// The "Text Style" tab: how the selected text looks, in one place.
///
/// Letters selected in the viewer (Text mode): the panel changes exactly those letters (a "span": size, colour, font, bold, italic, outline of that part only; whatever is not touched
/// keeps following the rest of the text). Only a caret or nothing selected: it changes the whole text, which is the Text effect of the clip (same values, same keyframes as in Effect Controls).
/// Clicking a field takes the keyboard away from the viewer, which ends the typing; the selected letters stay marked (dimmed) in the viewer meanwhile (<see cref="TextStyleTarget"/>).
/// A parameter that has keyframes in the Text effect shows its value at the playhead; editing it does what editing it in Effect Controls does.
/// </summary>
public sealed class TextStylePanelControl : Border
{
    private readonly TextBlock _header;
    private readonly TextBlock _hint;
    private readonly ComboBox _font;
    private readonly ScrubNumberField _size;
    private readonly ToggleButton _bold;
    private readonly ToggleButton _italic;
    private readonly Border _fill;
    private readonly ScrubNumberField _outlineWidth;
    private readonly Border _outlineColor;
    private readonly StackPanel _body;
    private readonly DispatcherTimer _timer;

    private bool _syncing;
    private bool _colorScrubbing;

    private static readonly TCore.ParamDef SizeDef = new("size", "Size", TCore.ParamKind.Number, new TCore.ParamValue(96), 4, 1000, 4, 400, Step: 1, Decimals: 0);
    private static readonly TCore.ParamDef OutlineDef = new("outlineWidth", "Outline", TCore.ParamKind.Number, new TCore.ParamValue(0), 0, 100, 0, 30, Step: 0.5, Decimals: 1);

    /// <summary>What the target letters look like now (the base look with the spans on top).</summary>
    private readonly record struct Shown(string Family, double Size, bool Bold, bool Italic, uint Color, double OutlineWidth, uint OutlineColor);

    public TextStylePanelControl()
    {
        Background = ThemeColors.Neutral[1];

        _header = new TextBlock { FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[14], TextTrimming = TextTrimming.CharacterEllipsis };
        _hint = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };

        _font = new ComboBox
        {
            ItemsSource = TextFonts.Names.ToList(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12,
            Foreground = ThemeColors.Neutral[14],
        };
        _font.SelectionChanged += (_, _) =>
        {
            if (_syncing || _font.SelectedItem is not string name)
                return;
            int index = TextFonts.IndexOf(name);
            Edit("Font", s => s with { FontFamily = name }, index >= 0 ? new TCore.ParamValue(index) : null, "font");
        };

        _size = new ScrubNumberField(SizeDef);
        WireNumber(_size, "size", (s, v) => s with { Size = v });

        _bold = Toggle("B", FontWeight.Bold);
        _bold.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing)
                Edit("Bold", s => s with { Bold = _bold.IsChecked == true }, TCore.ParamValue.Of(_bold.IsChecked == true), "bold");
        };
        _italic = Toggle("I", FontWeight.Normal, FontStyle.Italic);
        _italic.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing)
                Edit("Italic", s => s with { Italic = _italic.IsChecked == true }, TCore.ParamValue.Of(_italic.IsChecked == true), "italic");
        };

        _fill = Swatch();
        _fill.PointerPressed += (_, _) => PickColor("Fill colour", isOutline: false);
        _outlineWidth = new ScrubNumberField(OutlineDef);
        WireNumber(_outlineWidth, "outlineWidth", (s, v) => s with { OutlineWidth = v });
        _outlineColor = Swatch();
        _outlineColor.PointerPressed += (_, _) => PickColor("Outline colour", isOutline: true);

        var styleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _bold, _italic } };

        _body = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(14),
            Children =
            {
                _header,
                _hint,
                Row("Font", _font),
                Row("Size", _size),
                Row("Style", styleRow),
                Row("Fill", _fill),
                Row("Outline", _outlineWidth),
                Row("Outline colour", _outlineColor),
                new TextBlock
                {
                    Text = "Shadow, line spacing, alignment and animation belong to the whole text: they are in Effect Controls.",
                    FontSize = 11,
                    Foreground = ThemeColors.Neutral[9],
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0),
                },
            },
        };

        Child = new ScrollViewer { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = _body };

        // The click on a field must end the typing on the viewer (so the selection is marked, see TextStyleTarget) before the field acts
        AddHandler(PointerPressedEvent, (_, _) => global::SparkyEdit.SparkyContext.FocusedPanel = global::SparkyEdit.AppPanel.Effects, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick += (_, _) => Refresh();
        AttachedToVisualTree += (_, _) => _timer.Start();
        DetachedFromVisualTree += (_, _) => _timer.Stop();
        TextStyleTarget.Changed += () => Dispatcher.UIThread.Post(Refresh);
        Refresh();
    }

    // ------------------------------------------------------------------ building

    private static Grid Row(string label, Control control)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("92,*") };
        var text = new TextBlock { Text = label, FontSize = 11, Foreground = ThemeColors.Neutral[11], VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 0);
        Grid.SetColumn(control, 1);
        control.HorizontalAlignment = HorizontalAlignment.Left;
        if (control is ComboBox or ScrubNumberField)
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
        grid.Children.Add(text);
        grid.Children.Add(control);
        return grid;
    }

    private static ToggleButton Toggle(string text, FontWeight weight, FontStyle style = FontStyle.Normal) => new()
    {
        Content = text,
        FontWeight = weight,
        FontStyle = style,
        Width = 34,
        Height = 26,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        Foreground = ThemeColors.Neutral[14],
    };

    private static Border Swatch() => new()
    {
        Width = 44,
        Height = 22,
        CornerRadius = new CornerRadius(3),
        BorderBrush = ThemeColors.Neutral[7],
        BorderThickness = new Thickness(1),
        Cursor = new Cursor(StandardCursorType.Hand),
        Background = Brushes.White,
    };

    // ------------------------------------------------------------------ the target

    /// <summary>The text clip to style, the asset it plays and the letters to change (<paramref name="hasRange"/> false = the whole text).</summary>
    private bool Resolve(out TCore.Clip clip, out TextAsset asset, out bool hasRange, out int start, out int end)
    {
        clip = null!;
        asset = null!;
        hasRange = false;
        start = end = -1;

        IReadOnlyList<TCore.Clip> targets = EffectCommands.Instance.GetTargets();
        if (TextStyleTarget.TryGetRange(out TextAsset rangeAsset, out int a, out int b))
        {
            foreach (TCore.Clip c in targets)
            {
                if (ReferenceEquals(c.Asset, rangeAsset))
                {
                    clip = c;
                    asset = rangeAsset;
                    hasRange = true;
                    start = a;
                    end = b;
                    return true;
                }
            }

            // The letters were selected on the picture (Text mode) while no clip is selected in the timeline: the clip that plays that text at the playhead is the one to style
            if (FindClipPlaying(rangeAsset) is { } playing)
            {
                clip = playing;
                asset = rangeAsset;
                hasRange = true;
                start = a;
                end = b;
                return true;
            }
        }

        foreach (TCore.Clip c in targets)
        {
            if (c.Asset is TextAsset text)
            {
                clip = c;
                asset = text;
                return true;
            }
        }
        return false;
    }

    /// <summary>The clip that plays <paramref name="asset"/>: the one under the playhead when there are several (a text can be shared by duplicated clips), else any.</summary>
    private static TCore.Clip? FindClipPlaying(TextAsset asset)
    {
        int frame = EffectCommands.Instance.PlayheadFrame;
        TCore.Clip? any = null;
        foreach (TCore.Clip c in TCore.TimelineEditor.Clips.GetAll())
        {
            if (!ReferenceEquals(c.Asset, asset))
                continue;
            if (frame >= c.Start && frame < c.End)
                return c;
            any ??= c;
        }
        return any;
    }

    private static int LocalFrame(TCore.Clip clip) => Math.Max(0, EffectCommands.Instance.PlayheadFrame - clip.Start);

    // ------------------------------------------------------------------ showing the values

    private void Refresh()
    {
        if (!IsVisible)
            return;

        if (!Resolve(out TCore.Clip clip, out TextAsset asset, out bool hasRange, out int start, out int end))
        {
            _header.Text = "No text selected";
            _hint.Text = "Select a text clip, or turn on Text mode (T) in the viewer and select letters.";
            _body.Opacity = 0.5;
            _body.IsHitTestVisible = false;
            return;
        }

        _body.Opacity = 1;
        _body.IsHitTestVisible = clip.Track is not { IsLocked: true };

        TextAsset baseLook = TextStyling.Resolve(asset, clip, LocalFrame(clip));
        Shown shown = Look(baseLook, asset, hasRange ? start : 0, hasRange ? end : 0, out bool sizeMixed, out bool fillMixed, out bool outlineMixed);

        if (hasRange)
        {
            string text = TextSpans.NormalizeText(asset.Text);
            string part = text.Substring(Math.Clamp(start, 0, text.Length), Math.Clamp(end, 0, text.Length) - Math.Clamp(start, 0, text.Length)).Replace('\n', ' ');
            _header.Text = "Selection: \"" + (part.Length > 24 ? part[..24] + "…" : part) + "\"";
            _hint.Text = "Only these letters change. What you leave alone follows the rest of the text.";
        }
        else
        {
            _header.Text = "Whole text";
            _hint.Text = "Select letters in the viewer (Text mode) to style only a part. Values here are those of the Text effect and can be keyframed in Effect Controls.";
        }

        _syncing = true;
        try
        {
            int index = TextFonts.IndexOf(shown.Family);
            if (_font.SelectedIndex != index)
                _font.SelectedIndex = index;
            _size.SetValue(shown.Size, sizeMixed);
            _bold.IsChecked = shown.Bold;
            _italic.IsChecked = shown.Italic;
            _fill.Background = new SolidColorBrush(Color.FromUInt32(shown.Color | 0xFF000000u));
            _fill.Opacity = fillMixed ? 0.45 : 1;
            _outlineWidth.SetValue(shown.OutlineWidth, outlineMixed);
            _outlineColor.Background = new SolidColorBrush(Color.FromUInt32(shown.OutlineColor | 0xFF000000u));
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>The look of the letters [start, end) (the first letter's when they differ; the flags tell which kinds of values differ). Without a range: the base look.</summary>
    private static Shown Look(TextAsset baseLook, TextAsset asset, int start, int end, out bool sizeMixed, out bool fillMixed, out bool outlineMixed)
    {
        sizeMixed = fillMixed = outlineMixed = false;
        Shown Of(TextSpanStyle s) => new(
            s.FontFamily ?? baseLook.FontFamily,
            s.Size ?? baseLook.FontSize,
            s.Bold ?? baseLook.Bold,
            s.Italic ?? baseLook.Italic,
            s.Color ?? baseLook.Color,
            s.OutlineWidth ?? baseLook.OutlineWidth,
            s.OutlineColor ?? baseLook.OutlineColor);

        if (end <= start)
            return Of(new TextSpanStyle());

        Shown first = Of(TextSpans.StyleAt(asset.Spans, start));
        for (int i = start + 1; i < end; i++)
        {
            Shown other = Of(TextSpans.StyleAt(asset.Spans, i));
            sizeMixed |= other.Size != first.Size;
            fillMixed |= other.Color != first.Color;
            outlineMixed |= other.OutlineWidth != first.OutlineWidth || other.OutlineColor != first.OutlineColor;
        }
        return first;
    }

    // ------------------------------------------------------------------ editing

    /// <summary>One change: on the selected letters as a span, or on the whole text as the Text effect's parameter <paramref name="key"/> (null value = not representable there, ignored).</summary>
    private void Edit(string label, Func<TextSpanStyle, TextSpanStyle> change, TCore.ParamValue? whole, string key, bool live = false)
    {
        if (!Resolve(out TCore.Clip clip, out TextAsset asset, out bool hasRange, out int start, out int end) || clip.Track is { IsLocked: true })
            return;

        if (hasRange)
        {
            ApplySpan(clip, asset, start, end, change, notify: !live);
        }
        else if (whole is { } value)
        {
            EffectCommands.Instance.SetParam([clip], TCore.EffectRegistry.Text.Ref, key, value, TCore.Components.All);
        }
    }

    // While a value is dragged (notify false) nothing is recorded: the spans from before the drag are kept here and become ONE undo step when it ends
    private TextAsset? _liveAsset;
    private IReadOnlyList<TextSpan>? _liveBefore;

    private void ApplySpan(TCore.Clip clip, TextAsset asset, int start, int end, Func<TextSpanStyle, TextSpanStyle> change, bool notify = true)
    {
        if (!notify)
        {
            ApplySpanCore(clip, asset, start, end, change, notify: false);
            return;
        }

        // The copy of a shared text and the new looks are one undo step
        using var _ = TCore.ChangeTracker.Track(label: "Text Style");
        ApplySpanCore(clip, asset, start, end, change, notify: true);
    }

    /// <summary>The drag of a value is over: the change since it started becomes one undo step.</summary>
    private void FinishLiveSpans(TextAsset asset)
    {
        IReadOnlyList<TextSpan>? before = ReferenceEquals(_liveAsset, asset) ? _liveBefore : null;
        _liveAsset = null;
        _liveBefore = null;
        if (before != null)
        {
            using var _ = TCore.ChangeTracker.Track(label: "Text Style");
            TCore.ChangeTracker.RecordTextSpans(asset, before, asset.Spans);
        }
        Core.Instance.NotifyTextChanged(asset);
    }

    private void ApplySpanCore(TCore.Clip clip, TextAsset asset, int start, int end, Func<TextSpanStyle, TextSpanStyle> change, bool notify)
    {
        // A text that other clips play too is copied for this clip first, so only this clip changes (the marked letters go along)
        if (ReferenceEquals(clip.Asset, asset) && TCore.TimelineEditor.Clips.MakeTextUnique(clip) && clip.Asset is TextAsset copy)
        {
            asset = copy;
            TextStyleTarget.Hold(copy, start, end);
        }

        int length = TextSpans.NormalizeText(asset.Text).Length;
        IReadOnlyList<TextSpan> before = ReferenceEquals(_liveAsset, asset) && _liveBefore != null ? _liveBefore : asset.Spans;
        asset.Spans = TextSpans.Apply(asset.Spans, length, start, end, change); // (the viewers see the new look by its render key; while a value is dragged the project is not told on every tick)
        if (notify)
        {
            TCore.ChangeTracker.RecordTextSpans(asset, before, asset.Spans);
            _liveAsset = null;
            _liveBefore = null;
            Core.Instance.NotifyTextChanged(asset);
        }
        else if (!ReferenceEquals(_liveAsset, asset) || _liveBefore == null)
        {
            _liveAsset = asset;
            _liveBefore = before;
        }
        Refresh();
    }

    /// <summary>A number field: dragging shows the result live; on the selected letters it writes the span, on the whole text it is a scrub of the Text effect parameter (one undo step, keyframes honoured).</summary>
    private void WireNumber(ScrubNumberField field, string key, Func<TextSpanStyle, double, TextSpanStyle> change)
    {
        bool wholeScrub = false;
        field.ScrubStarted += () =>
        {
            if (Resolve(out TCore.Clip clip, out _, out bool hasRange, out _, out _) && !hasRange)
            {
                EffectCommands.Instance.BeginScrub([clip], TCore.EffectRegistry.Text.Ref, key);
                wholeScrub = true;
            }
        };
        field.Scrubbed += value =>
        {
            if (wholeScrub)
                EffectCommands.Instance.UpdateScrub(new TCore.ParamValue(value), TCore.Components.All);
            else
                Edit(key, s => change(s, value), null, key, live: true);
        };
        field.ScrubEnded += commit =>
        {
            if (wholeScrub)
                EffectCommands.Instance.EndScrub(commit);
            else if (Resolve(out _, out TextAsset changed, out bool hasRange, out _, out _) && hasRange)
                FinishLiveSpans(changed); // the dragging is over: one undo step, and the project is unsaved now
            wholeScrub = false;
        };
        field.Committed += value => Edit(key, s => change(s, value), new TCore.ParamValue(value), key);
    }

    private void PickColor(string title, bool isOutline)
    {
        if (!Resolve(out TCore.Clip clip, out TextAsset asset, out bool hasRange, out int start, out int end) || clip.Track is { IsLocked: true })
            return;

        TextAsset baseLook = TextStyling.Resolve(asset, clip, LocalFrame(clip));
        Shown now = Look(baseLook, asset, hasRange ? start : 0, hasRange ? end : 0, out _, out _, out _);
        uint argb = isOutline ? now.OutlineColor : now.Color;
        string key = isOutline ? "outlineColor" : "color";
        _colorScrubbing = false;

        ColorPickerWindow.Show(null, title, (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb, (r, g, b, final) =>
        {
            uint colour = (argb & 0xFF000000u) | ((uint)r << 16) | ((uint)g << 8) | b;
            if (hasRange)
            {
                ApplySpan(clip, asset, start, end, s => isOutline ? s with { OutlineColor = colour } : s with { Color = colour }, notify: final);
                if (ReferenceEquals(clip.Asset, asset) == false && clip.Asset is TextAsset moved)
                    asset = moved; // (the text was copied for this clip: later changes of the window go to the copy)
                return;
            }

            // Whole text: the colour parameter of the Text effect, live while the window is being dragged, one step when it is done
            var value = TextStyling.FromSrgb(colour);
            if (!_colorScrubbing && !final)
            {
                EffectCommands.Instance.BeginScrub([clip], TCore.EffectRegistry.Text.Ref, key);
                _colorScrubbing = true;
            }
            if (_colorScrubbing)
            {
                EffectCommands.Instance.UpdateScrub(value, TCore.Components.All);
                if (final)
                {
                    EffectCommands.Instance.EndScrub(true);
                    _colorScrubbing = false;
                }
            }
            else
            {
                EffectCommands.Instance.SetParam([clip], TCore.EffectRegistry.Text.Ref, key, value, TCore.Components.All);
            }
        });
    }
}
