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
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// The marker options dialog: a real window owned by the main window (modal, so the timeline cannot change underneath it).
/// With several markers, fields that differ show a "Mixed" state and only what the user changed is returned.
/// </summary>
public sealed class MarkerOptionsWindow : IMarkerOptionsWindowOperations, ISingleton<MarkerOptionsWindow>
{
    public static MarkerOptionsWindow Instance { get; } = new();

    private Window? _window;

    private MarkerOptionsWindow() { }

    public bool IsOpen => _window != null;

    public Task<MarkerOptionsWindowResult?> Customize(IReadOnlyList<Marker> markers)
    {
        if (markers.Count == 0)
            return Task.FromResult<MarkerOptionsWindowResult?>(null);

        Close(); // an earlier call resolves to null

        var tcs = new TaskCompletionSource<MarkerOptionsWindowResult?>();
        MarkerOptionsResultHolder holder = new();
        Window window = Build(markers, holder);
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

    private sealed class MarkerOptionsResultHolder
    {
        public MarkerOptionsWindowResult? Result;
    }

    // =====================================================================
    // View
    // =====================================================================

    private static Window Build(IReadOnlyList<Marker> markers, MarkerOptionsResultHolder holder)
    {
        bool single = markers.Count == 1;

        // Shared values: null = the selection disagrees ("Mixed")
        string? sharedName = markers.All(m => m.Name == markers[0].Name) ? markers[0].Name : null;
        LabelColor? sharedColor = markers.All(m => m.Color == markers[0].Color) ? markers[0].Color : null;

        var nameBox = new TextBox
        {
            Text = sharedName ?? string.Empty,
            Foreground = ThemeColors.Neutral[14],
            PlaceholderText = sharedName == null ? "Mixed" : "Marker name",
            MaxLength = 256,
        };

        LabelColor? chosenColor = sharedColor;
        var swatches = new List<(Border Border, LabelColor Color)>();

        void RefreshSwatches()
        {
            foreach (var (border, color) in swatches)
            {
                bool on = chosenColor == color;
                border.BorderBrush = on ? ThemeColors.Neutral[15] : ThemeColors.Neutral[5];
                border.BorderThickness = new Thickness(on ? 2 : 1);
            }
        }

        var palette = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (LabelColor color in Enum.GetValues<LabelColor>())
        {
            var swatch = new Border
            {
                Width = 26,
                Height = 26,
                Margin = new Thickness(0, 0, 6, 6),
                CornerRadius = new CornerRadius(4),
                Background = ThemeColors.GetMarkerBrush(color),
                Cursor = new Avalonia.Input.Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(swatch, color.ToString());
            LabelColor captured = color;
            swatch.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(swatch).Properties.IsLeftButtonPressed)
                    return;
                chosenColor = captured;
                RefreshSwatches();
                e.Handled = true;
            };
            swatches.Add((swatch, color));
            palette.Children.Add(swatch);
        }
        RefreshSwatches();

        var window = new Window
        {
            Title = single ? "Marker Options" : $"Marker Options ({markers.Count} markers)",
            Width = 360,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[2],
            // The app is dark; without this the Fluent theme follows the OS and a light system gives black text on the dark window
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
        };

        void Confirm()
        {
            // Only what the user actually changed goes back
            string text = nameBox.Text ?? string.Empty;
            string? name = text != (sharedName ?? string.Empty) ? text : null;
            LabelColor? color = chosenColor != sharedColor ? chosenColor : null;

            holder.Result = name == null && color == null ? null : new MarkerOptionsWindowResult(color, name);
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
            Margin = new Thickness(0, 6, 0, 0),
            Children = { ok, cancel },
        };

        window.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 6,
            Children =
            {
                Caption("Name"),
                nameBox,
                Caption(sharedColor == null ? "Color (mixed)" : "Color"),
                palette,
                buttons,
            },
        };

        window.Opened += (_, _) =>
        {
            nameBox.Focus();
            nameBox.SelectAll();
        };

        return window;
    }

    private static TextBlock Caption(string text) =>
        new()
        {
            Text = text,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            Margin = new Thickness(0, 4, 0, 0),
        };
}
