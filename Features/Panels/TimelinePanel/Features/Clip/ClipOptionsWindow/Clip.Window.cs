namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// The clip options dialog: a real window owned by the main window (modal, so the timeline cannot change underneath it).
/// Edits label colour, enabled, effects, the clip length (video / audio change speed to fill it) and the gap between
/// neighbouring selected clips. Length and gap are typed in seconds and converted to whole frames for the engine. Reverse is not offered until the engine implements <c>Clips.SetSpeed</c>.
/// With several clips, fields that differ show a mixed state and only what the user changed is returned. Clips on locked
/// tracks are listed in a note and left unchanged (the engine skips them too).
/// </summary>
public sealed class ClipOptionsWindow : IClipOptionsWindowOperations, ISingleton<ClipOptionsWindow>
{
    public static ClipOptionsWindow Instance { get; } = new();

    private Window? _window;

    private ClipOptionsWindow() { }

    public bool IsOpen => _window != null;

    public Task<ClipOptionsWindowResult?> Customize(IReadOnlyList<Clip> clips)
    {
        if (clips.Count == 0 || clips.All(c => c.Track.IsLocked))
            return Task.FromResult<ClipOptionsWindowResult?>(null);

        Close(); // an earlier call resolves to null

        var tcs = new TaskCompletionSource<ClipOptionsWindowResult?>();
        ResultHolder holder = new();
        Window window = Build(clips, holder);
        _window = window;

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
                _window = null;
            tcs.TrySetResult(holder.Result);
        };

        Window? owner = (InputDispatcher.Instance.ActiveTopLevel as Window) ?? (TimelineContext.Instance.ActiveCanvas is Visual v ? TopLevel.GetTopLevel(v) as Window : null);
        if (owner != null)
            _ = window.ShowDialog(owner);
        else
            window.Show();

        return tcs.Task;
    }

    public void Close()
    {
        Window? window = _window;
        _window = null;
        window?.Close(); // Closed resolves the pending Customize with whatever was confirmed (nothing => null)
    }

    private sealed class ResultHolder
    {
        public ClipOptionsWindowResult? Result;
    }

    // =====================================================================
    // View
    // =====================================================================

    private static Window Build(IReadOnlyList<Clip> clips, ResultHolder holder)
    {
        List<Clip> editable = [.. clips.Where(c => !c.Track.IsLocked)];
        int lockedCount = clips.Count - editable.Count;
        bool single = editable.Count == 1;

        // Shared values over the clips that can really change; null / mixed = they disagree
        bool colorMixed = !editable.All(c => c.Color == editable[0].Color);
        LabelColor? sharedColor = colorMixed ? null : editable[0].Color; // null here = the type default
        bool? sharedEnabled = editable.All(c => c.IsEnabled == editable[0].IsEnabled) ? editable[0].IsEnabled : null;
        bool? sharedFx = editable.All(c => c.FxEnabled == editable[0].FxEnabled) ? editable[0].FxEnabled : null;

        // ---- Colour: "Auto" (type default) + the 16 label colours ----
        ClipColorChange? chosen = null; // null = untouched
        var swatches = new List<(Border Border, LabelColor? Color)>();

        void RefreshSwatches()
        {
            bool hasSelection = chosen != null || !colorMixed;
            LabelColor? selected = chosen is { } c ? c.Color : sharedColor;

            foreach (var (border, color) in swatches)
            {
                bool on = hasSelection && selected == color;
                border.BorderBrush = on ? ThemeColors.Neutral[15] : ThemeColors.Neutral[5];
                border.BorderThickness = new Thickness(on ? 2 : 1);
            }
        }

        Border MakeSwatch(LabelColor? color, IBrush fill, double width, string tip, Control? content = null)
        {
            var swatch = new Border
            {
                Width = width,
                Height = 26,
                Margin = new Thickness(0, 0, 6, 6),
                CornerRadius = new CornerRadius(4),
                Background = fill,
                Child = content,
                Cursor = new Avalonia.Input.Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(swatch, tip);
            swatch.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(swatch).Properties.IsLeftButtonPressed)
                    return;
                chosen = new ClipColorChange(color);
                RefreshSwatches();
                e.Handled = true;
            };
            swatches.Add((swatch, color));
            return swatch;
        }

        var palette = new WrapPanel { Orientation = Orientation.Horizontal };
        palette.Children.Add(
            MakeSwatch(
                null,
                ThemeColors.Neutral[4],
                44,
                "Default colour for the clip type",
                new TextBlock
                {
                    Text = "Auto",
                    FontSize = 11,
                    Foreground = ThemeColors.Neutral[14],
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                }
            )
        );
        foreach (LabelColor color in Enum.GetValues<LabelColor>())
            palette.Children.Add(MakeSwatch(color, ThemeColors.GetMarkerBrush(color), 26, color.ToString()));
        RefreshSwatches();

        // ---- Switches (three-state only when the selection disagrees) ----
        CheckBox enabledBox = MakeCheck("Enabled", sharedEnabled);
        CheckBox fxBox = MakeCheck("Effects enabled", sharedFx);

        // ---- Length / gap (typed in seconds, the engine works in whole frames) ----
        FrameRate frameRate = TimelineOperations.ActiveTimeline.FrameRate;
        double fps = Math.Max(1.0, frameRate.ToFps());

        List<Clip> lengthClips = [.. editable.Where(ClipOperations.CanSetLength)];
        bool lengthMixed = !lengthClips.All(c => c.Duration == lengthClips[0].Duration);
        int? sharedLength = lengthClips.Count == 0 || lengthMixed ? null : lengthClips[0].Duration;

        IReadOnlyList<ClipGapPair> pairs = ClipOperations.GetAdjacentGaps(editable);
        bool gapMixed = !pairs.All(p => p.Gap == pairs[0].Gap);
        int? sharedGap = pairs.Count == 0 || gapMixed ? null : pairs[0].Gap;

        NumericUpDown lengthBox = MakeSeconds(FramesToSeconds(sharedLength, fps), FramesToSeconds(1, fps) ?? 0.01m, FramesToSeconds(Limits.TimelineMaxFrames, fps) ?? 100000m, fps, lengthClips.Count > 0);
        NumericUpDown gapBox = MakeSeconds(FramesToSeconds(sharedGap, fps), 0m, FramesToSeconds(Limits.TimelineMaxFrames, fps) ?? 100000m, fps, pairs.Count > 0);
        var lengthInfo = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };
        var gapInfo = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };

        bool anyLimited = lengthClips.Any(c => ClipOperations.CanSlip(c));
        bool anyFree = lengthClips.Any(c => !ClipOperations.CanSlip(c));

        void RefreshInfo()
        {
            int? l = SecondsToFrames(lengthBox.Value, fps);

            if (lengthClips.Count == 0)
            {
                lengthInfo.Text = "These clips cannot be given a length.";
            }
            else
            {
                string text = l is int len ? Timecode.Format(len, frameRate) : "mixed lengths";
                if (l is int target && lengthClips.Count == 1 && anyLimited)
                {
                    Clip c = lengthClips[0];
                    text += $" · speed {c.Speed * 100:0.##}% → {ClipOperations.GetSpeedForLength(c, target) * 100:0.##}%";
                }
                else if (anyLimited)
                {
                    text += anyFree ? " · video / audio change speed, others are resized" : " · clips change speed";
                }
                lengthInfo.Text = text;
            }

            int? g = SecondsToFrames(gapBox.Value, fps, minFrames: 0);
            gapInfo.Text = pairs.Count == 0
                ? "Select two or more neighbouring clips to set the gap between them."
                : (g is int gv ? Timecode.Format(gv, frameRate) : "mixed gaps") + " · later clips move with it";
        }

        lengthBox.ValueChanged += (_, _) => RefreshInfo();
        gapBox.ValueChanged += (_, _) => RefreshInfo();
        RefreshInfo();

        // ---- Window ----
        var window = new Window
        {
            Title = single ? "Clip Options" : $"Clip Options ({editable.Count} clips)",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[2],
            // The app is dark; without this the Fluent theme follows the OS and a light system gives black text
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
        };

        void Confirm()
        {
            // Only what the user actually changed goes back
            ClipColorChange? color = chosen is { } c && (colorMixed || c.Color != sharedColor) ? c : null;
            bool? enabled = enabledBox.IsChecked is { } e && e != sharedEnabled ? e : null;
            bool? fx = fxBox.IsChecked is { } f && f != sharedFx ? f : null;

            int? length = SecondsToFrames(lengthBox.Value, fps) is int l && l != sharedLength ? l : null;
            int? gap = SecondsToFrames(gapBox.Value, fps, minFrames: 0) is int g && g != sharedGap ? g : null;

            holder.Result = color == null && enabled == null && fx == null && length == null && gap == null
                ? null
                : new ClipOptionsWindowResult(color, enabled, fx, length, gap);
            window.Close();
        }

        var ok = new Button { Content = "OK", Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsDefault = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => Confirm();

        var cancel = new Button { Content = "Cancel", Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => window.Close();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { ok, cancel },
        };

        var content = new StackPanel { Margin = new Thickness(16), Spacing = 6 };
        content.Children.Add(
            new TextBlock
            {
                Text = Describe(editable),
                FontSize = 12,
                Foreground = ThemeColors.Neutral[12],
                TextTrimming = TextTrimming.CharacterEllipsis,
            }
        );
        content.Children.Add(Caption(colorMixed ? "Label colour (mixed)" : "Label colour"));
        content.Children.Add(palette);
        content.Children.Add(Caption(lengthMixed && lengthClips.Count > 0 ? "Length (seconds, mixed)" : "Length (seconds)"));
        content.Children.Add(lengthBox);
        content.Children.Add(lengthInfo);
        content.Children.Add(Caption(gapMixed && pairs.Count > 0 ? "Gap between clips (seconds, mixed)" : "Gap between clips (seconds)"));
        content.Children.Add(gapBox);
        content.Children.Add(gapInfo);
        content.Children.Add(Caption("State"));
        content.Children.Add(enabledBox);
        content.Children.Add(fxBox);

        if (lockedCount > 0)
        {
            content.Children.Add(
                new TextBlock
                {
                    Text = lockedCount == 1
                        ? "1 selected clip is on a locked track and will not be changed."
                        : $"{lockedCount} selected clips are on locked tracks and will not be changed.",
                    FontSize = 11,
                    Foreground = ThemeColors.Warning[8],
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0),
                }
            );
        }

        content.Children.Add(buttons);
        window.Content = content;
        window.Opened += (_, _) => ok.Focus();

        return window;
    }

    /// <summary>A seconds box (decimals allowed); empty (with a "Mixed" hint) when the clips disagree.</summary>
    private static NumericUpDown MakeSeconds(decimal? value, decimal min, decimal max, double fps, bool enabled) =>
        new()
        {
            Minimum = min,
            Maximum = max,
            Increment = 0.1m,
            FormatString = "0.###",
            Value = value,
            PlaceholderText = "Mixed",
            IsEnabled = enabled,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

    private static decimal? FramesToSeconds(int? frames, double fps) =>
        frames is int f ? Math.Round((decimal)f / (decimal)fps, 4) : null;

    /// <summary>Seconds typed by the user -> whole frames (nearest). Never below <paramref name="minFrames"/>, so a tiny length is still 1 frame.</summary>
    private static int? SecondsToFrames(decimal? seconds, double fps, int minFrames = 1) =>
        seconds is decimal s ? Math.Max(minFrames, (int)Math.Round(s * (decimal)fps, MidpointRounding.AwayFromZero)) : null;

    private static CheckBox MakeCheck(string text, bool? shared) =>
        new()
        {
            Content = text,
            IsThreeState = shared == null, // mixed: a third "leave as is" state is needed
            IsChecked = shared,
            Foreground = ThemeColors.Neutral[14],
        };

    /// <summary>"Video · 4k60.mp4" for one clip, "Video, Audio · 3 clips" for several.</summary>
    private static string Describe(List<Clip> clips)
    {
        if (clips.Count == 1)
        {
            string? name = clips[0].Asset?.Name;
            return string.IsNullOrEmpty(name) ? $"{clips[0].Type}" : $"{clips[0].Type} · {name}";
        }

        string types = string.Join(", ", clips.Select(c => c.Type.ToString()).Distinct());
        return $"{types} · {clips.Count} clips";
    }

    private static TextBlock Caption(string text) =>
        new()
        {
            Text = text,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            Margin = new Thickness(0, 6, 0, 0),
        };
}
