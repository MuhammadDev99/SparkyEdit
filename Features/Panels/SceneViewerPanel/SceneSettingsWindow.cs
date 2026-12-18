namespace SparkyEdit.SceneViewerPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Runtime.Versioning;

/// <summary>
/// The Scene Settings window, opened by the sliders button of the Scene Viewer's toolbar. Only GENERAL options live here (they apply to the whole scene):
/// lighting and shadow fidelity, what the viewport shows, and the snap steps of the gizmos. Anything that belongs to one Sun or one Light (strength, reach,
/// direction) is a property of that clip and is not offered here. The values live in <see cref="SceneSettings"/>; every control writes to it at once, so the
/// scene changes while a slider is dragged. One window at a time, owned by the Scene Viewer window.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SceneSettingsWindow : ISingleton<SceneSettingsWindow>
{
    public static SceneSettingsWindow Instance { get; } = new();

    private Window? _window;
    private bool _building;

    private SceneSettingsWindow() { }

    // This window has its own palette: the original dark one, and a light one that is used while the light theme is on
    private static readonly IBrush PageDark = new SolidColorBrush(Color.Parse("#141417"));
    private static readonly IBrush PageLight = new SolidColorBrush(Color.Parse("#f2f2f4"));
    private static readonly IBrush CardDark = new SolidColorBrush(Color.Parse("#1d1d21"));
    private static readonly IBrush CardLight = new SolidColorBrush(Color.Parse("#ffffff"));
    private static readonly IBrush CardBorderDark = new SolidColorBrush(Color.Parse("#2b2b31"));
    private static readonly IBrush CardBorderLight = new SolidColorBrush(Color.Parse("#d8d8de"));
    private static readonly IBrush DividerDark = new SolidColorBrush(Color.Parse("#2b2b31"));
    private static readonly IBrush DividerLight = new SolidColorBrush(Color.Parse("#d8d8de"));
    private static readonly IBrush TextDark = new SolidColorBrush(Color.Parse("#e5e7eb"));
    private static readonly IBrush TextLight = new SolidColorBrush(Color.Parse("#1f2329"));
    private static readonly IBrush MutedDark = new SolidColorBrush(Color.Parse("#8b93a1"));
    private static readonly IBrush MutedLight = new SolidColorBrush(Color.Parse("#5f6673"));
    private static readonly IBrush AccentDark = new SolidColorBrush(Color.Parse("#60a5fa"));
    private static readonly IBrush AccentLight = new SolidColorBrush(Color.Parse("#1f6bd1"));
    private static readonly IBrush BadgeDark = new SolidColorBrush(Color.Parse("#26262c"));
    private static readonly IBrush BadgeLight = new SolidColorBrush(Color.Parse("#e8e8ec"));
    private static IBrush Page => global::SparkyEdit.Themes.ThemeColors.IsLight ? PageLight : PageDark;
    private static IBrush Card => global::SparkyEdit.Themes.ThemeColors.IsLight ? CardLight : CardDark;
    private static IBrush CardBorder => global::SparkyEdit.Themes.ThemeColors.IsLight ? CardBorderLight : CardBorderDark;
    private static IBrush Divider => global::SparkyEdit.Themes.ThemeColors.IsLight ? DividerLight : DividerDark;
    private static IBrush Text => global::SparkyEdit.Themes.ThemeColors.IsLight ? TextLight : TextDark;
    private static IBrush Muted => global::SparkyEdit.Themes.ThemeColors.IsLight ? MutedLight : MutedDark;
    private static IBrush Accent => global::SparkyEdit.Themes.ThemeColors.IsLight ? AccentLight : AccentDark;
    private static IBrush Badge => global::SparkyEdit.Themes.ThemeColors.IsLight ? BadgeLight : BadgeDark;

    /// <summary>Opens the window, or closes it when it is already open.</summary>
    public void Toggle(Window? owner)
    {
        if (_window != null)
        {
            _window.Close();
            return;
        }

        Window window = new()
        {
            Title = "Scene Settings",
            Width = 400,
            Height = 720,
            MinWidth = 340,
            MinHeight = 300,
            ShowInTaskbar = false,
            Background = Page,
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
        };
        _window = window;
        void onThemeChanged()
        {
            window.Background = Page;
            Fill(window);
        }
        global::SparkyEdit.Themes.ThemeColors.Changed += onThemeChanged;
        window.Closed += (_, _) =>
        {
            global::SparkyEdit.Themes.ThemeColors.Changed -= onThemeChanged;
            if (ReferenceEquals(_window, window))
                _window = null;
        };
        Fill(window);

        if (owner is { IsVisible: true })
            window.Show(owner);
        else
            window.Show();
    }

    private void Fill(Window window)
    {
        _building = true;
        StackPanel page = new() { Spacing = 14, Margin = new Thickness(16, 14, 16, 18) };

        page.Children.Add(new TextBlock { Text = "Scene Settings", Foreground = Text, FontSize = 18, FontWeight = FontWeight.SemiBold });
        page.Children.Add(new TextBlock
        {
            Text = "General options for the whole scene. A Sun or a Light is adjusted on its own clip.",
            Foreground = Muted,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, -10, 0, 0),
        });

        // ---- Lighting
        StackPanel lighting = Section(page, "Lighting");
        AddSlider(lighting, "Ambient light", 0, 1, SceneSettings.Ambient, v => SceneSettings.Ambient = v, "P0", "How bright the side facing away from the light stays.");
        AddSlider(lighting, "Specular highlights", 0, 2, SceneSettings.Specular, v => SceneSettings.Specular = v, "P0", "Shininess of every surface. 0 is matte.");

        // ---- Shadows
        StackPanel shadows = Section(page, "Shadows");
        StackPanel shadowBody = new() { Spacing = 14 };
        AddToggle(shadows, "Cast shadows", "Master switch for shadows. Every light that has Cast Shadows ticked in its own Light effect casts them. Supports Raytraced shadows (Direct3D 12 + DXR 1.1) and Normal shadow maps (for GTX 10-series, RX 500-series, and older GPUs).", SceneSettings.Shadows, v =>
        {
            SceneSettings.Shadows = v;
            shadowBody.IsEnabled = v;
            shadowBody.Opacity = v ? 1 : 0.45;
        });
        shadowBody.IsEnabled = SceneSettings.Shadows;
        shadowBody.Opacity = SceneSettings.Shadows ? 1 : 0.45;
        AddDropdown(shadowBody, "Sun shadow type",
            "Raytraced needs Direct3D 12 + DXR 1.1 (RTX / RX 6000+) and falls back to Normal automatically on older GPUs (GTX 10-series, RX 500-series).",
            [("Raytraced", SceneSettings.ShadowType.RaytracedShadows), ("Normal (Shadow Map)", SceneSettings.ShadowType.NormalShadows)],
            SceneSettings.SunShadowType, v => SceneSettings.SunShadowType = v);
        StackPanel qualityRow = AddRtQualitySlider(shadowBody);
        qualityRow.IsEnabled = !SceneSettings.TrueRayTracedShadows;
        qualityRow.Opacity = SceneSettings.TrueRayTracedShadows ? 0.45 : 1;
        AddToggle(shadowBody, "True raytraced shadows (no hacks)", "Traces every pixel at full resolution from scratch every frame with the full 16-ray cone, full bilinear cutout alpha, and no temporal or tile-skip shortcuts. Intended for the final video render.", SceneSettings.TrueRayTracedShadows, v =>
        {
            SceneSettings.TrueRayTracedShadows = v;
            qualityRow.IsEnabled = !v;
            qualityRow.Opacity = v ? 0.45 : 1;
        });
        AddSlider(shadowBody, "Softness", 0, 1, SceneSettings.ShadowSoftness, v => SceneSettings.ShadowSoftness = v, "P0", "Width of the soft edge of the Sun's shadow (0 is razor sharp).");
        AddToggle(shadowBody, "Contact-hardening shadows", "The Sun's shadow is razor sharp where it touches the object that casts it and gets softer the farther it falls from it (ray traced: the Sun is a cone of rays, so the soft edge grows with that distance): the soft edge grows with the distance between the caster and the surface. Off, every edge gets the same blur. The Softness slider sets the size of the Sun (0 = a point, everything stays sharp, so raise it to see the effect).", SceneSettings.ContactHardeningShadows, v => SceneSettings.ContactHardeningShadows = v);
        AddSlider(shadowBody, "Darkness", 0, 1, SceneSettings.ShadowStrength, v => SceneSettings.ShadowStrength = v, "P0", "At 100% a shadow leaves only the ambient light.");
        AddSlider(shadowBody, "Bias", 0.25, 3, SceneSettings.ShadowBias, v => SceneSettings.ShadowBias = v, "\u00d70.00", "Raise it if surfaces show stripes, lower it if a shadow floats away from its object.");

        // Light (bulb) shadows: their own switches, under the shadow settings they share (quality, softness, darkness, bias)
        shadowBody.Children.Add(new Border { Height = 1, Background = Divider, Margin = new Thickness(0, 2, 0, 0) });
        shadowBody.Children.Add(new TextBlock { Text = "Light (bulb) shadows", Foreground = Text, FontSize = 13, FontWeight = FontWeight.SemiBold });
        StackPanel bulbBody = new() { Spacing = 14 };
        AddToggle(shadowBody, "Bulb shadows", "Lights with Cast Shadows ticked cast shadows. Off: Lights cast no shadows.", SceneSettings.BulbShadows, v =>
        {
            SceneSettings.BulbShadows = v;
            bulbBody.IsEnabled = v;
            bulbBody.Opacity = v ? 1 : 0.45;
        });
        bulbBody.IsEnabled = SceneSettings.BulbShadows;
        bulbBody.Opacity = SceneSettings.BulbShadows ? 1 : 0.45;
        AddDropdown(bulbBody, "Light shadow type",
            "Raytraced uses DXR 1.1. Normal (point-light shadow maps) is used for older GPUs and static lights.",
            [("Raytraced", SceneSettings.ShadowType.RaytracedShadows), ("Normal (Shadow Map)", SceneSettings.ShadowType.NormalShadows)],
            SceneSettings.LightShadowType, v => SceneSettings.LightShadowType = v);
        AddIntSlider(bulbBody, "Bulbs traced at once", 1, SceneSettings.MaxBulbShadows, SceneSettings.BulbShadowCount, v => SceneSettings.BulbShadowCount = v,
            "Every traced bulb costs GPU time. Lights beyond this number cast no shadow. Lower it if the picture stutters or the GPU hangs.");
        shadowBody.Children.Add(bulbBody);

        shadows.Children.Add(shadowBody);

        // ---- Viewport
        StackPanel viewport = Section(page, "Viewport");
        AddToggle(viewport, "Floor grid", null, SceneSettings.ShowGrid, v => SceneSettings.ShowGrid = v);
        AddToggle(viewport, "Canvas frame", null, SceneSettings.ShowCanvasFrame, v => SceneSettings.ShowCanvasFrame = v);
        AddToggle(viewport, "Sun / Light icons", null, SceneSettings.ShowLightIcons, v => SceneSettings.ShowLightIcons = v);
        AddToggle(viewport, "Camera gizmo", "Draws the camera clip as a camera with the pyramid of what it films. The pink frame is the edge of the final picture, at the distance the canvas is.", SceneSettings.ShowCameraGizmo, v => SceneSettings.ShowCameraGizmo = v);
        AddToggle(viewport, "Gizmos at actual size", "On (the default): the speaker (1 metre tall), the Sun / Light icons and the camera are drawn at a real size in the scene, so they get smaller the farther away they are and you can judge depth. Off: they keep the same size on the screen. The move / rotate / scale handles always keep their size on the screen.", SceneSettings.ActualSizeIcons, v => SceneSettings.ActualSizeIcons = v);
        AddToggle(viewport, "3D audio listener follows this view", "Off (the default): 3D speakers are heard from the timeline's camera (the camera clip, or the default camera), which is also what an export uses. On: they are heard from this viewer's navigation camera, so you can fly through the room and listen from where you stand. The viewer camera is not animated, so the listener stands still for the whole clip. While you move the camera, the sound is re-rendered a moment after you stop (the speaker is silent until the new render is ready). Exports never use it.", SceneSettings.ListenerFollowsViewer, v => SceneSettings.ListenerFollowsViewer = v);
        AddToggle(viewport, "Keep rendering when idle", "Draws the scene on every display frame even when nothing moves. Off, the viewer only draws when something changes and an idle viewer costs nothing.", SceneSettings.KeepRendering, v => SceneSettings.KeepRendering = v);
        AddToggle(viewport, "Cap frame rate to monitor refresh rate", "On (the default): the viewer never draws more frames per second than your monitor can show (vsync). Off: no vsync, and together with Keep rendering the viewer draws as fast as the GPU allows, to measure what a setting costs. That uses more power and the picture may tear.", SceneSettings.CapFrameRate, v => SceneSettings.CapFrameRate = v);
        AddSlider(viewport, "Field of view", 20, 100, SceneSettings.FieldOfView, v => SceneSettings.FieldOfView = v, "0\u00b0");
        AddSlider(viewport, "Culling distance", 0, 10000, SceneSettings.CullDistance, v => SceneSettings.CullDistance = v, "0 \"u\";;\"Off\"",
            "Objects farther than this from the camera are not drawn (it is also the camera's far clip plane). Off draws everything. Scene Viewer only: the final render is never culled.");
        AddSlider(viewport, "Gizmo size", 0.4, 2.5, SceneSettings.GizmoSize, v => SceneSettings.GizmoSize = v, "\u00d70.00");

        // ---- Snapping
        StackPanel snap = Section(page, "Snap steps");
        AddSlider(snap, "Move", 0.01, 2, SceneSettings.SnapMove, v => SceneSettings.SnapMove = v, "0.00", "World units. Snapping itself is switched with the magnet button.");
        AddSlider(snap, "Rotate", 1, 90, SceneSettings.SnapRotate, v => SceneSettings.SnapRotate = v, "0.#\u00b0");
        AddSlider(snap, "Scale", 0.01, 0.5, SceneSettings.SnapScale, v => SceneSettings.SnapScale = v, "\u00d70.00");

        Button reset = new()
        {
            Content = "Reset to defaults",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(0, 8),
            CornerRadius = new CornerRadius(6),
        };
        reset.Click += (_, _) =>
        {
            SceneSettings.Reset();
            Fill(window);
        };
        page.Children.Add(reset);

        window.Content = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _building = false;
    }

    /// <summary>A titled card; returns the panel its rows go into.</summary>
    private static StackPanel Section(StackPanel page, string title)
    {
        StackPanel body = new() { Spacing = 14 };
        StackPanel outer = new() { Spacing = 10 };
        outer.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), Foreground = Accent, FontSize = 11, FontWeight = FontWeight.Bold, LetterSpacing = 0.8 });
        outer.Children.Add(new Border { Height = 1, Background = Divider });
        outer.Children.Add(body);

        page.Children.Add(new Border
        {
            Background = Card,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 14),
            Child = outer,
        });
        return body;
    }

    /// <summary>A label (with an optional hint under it) on the left and a dropdown on the right.</summary>
    private void AddDropdown<T>(StackPanel parent, string label, string? hint, (string Label, T Value)[] items, T current, Action<T> apply)
    {
        ComboBox box = new()
        {
            Background = Card,
            BorderBrush = CardBorder,
            Foreground = Text,
            FontSize = 12,
            MinWidth = 155,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        int selected = 0;
        for (int i = 0; i < items.Length; i++)
        {
            box.Items.Add(items[i].Label);
            if (EqualityComparer<T>.Default.Equals(items[i].Value, current))
                selected = i;
        }
        box.SelectedIndex = selected;
        box.SelectionChanged += (_, _) =>
        {
            if (!_building && box.SelectedIndex >= 0 && box.SelectedIndex < items.Length)
                apply(items[box.SelectedIndex].Value);
        };

        StackPanel texts = new() { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = label, Foreground = Text, FontSize = 13 });
        if (hint != null)
            texts.Children.Add(new TextBlock { Text = hint, Foreground = Muted, FontSize = 10.5, TextWrapping = TextWrapping.Wrap });

        Grid row = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(texts);
        Grid.SetColumn(box, 1);
        row.Children.Add(box);
        parent.Children.Add(row);
    }

    /// <summary>A label (with an optional hint under it) on the left and a switch on the right.</summary>
    private void AddToggle(StackPanel parent, string label, string? hint, bool value, Action<bool> apply)
    {
        ToggleSwitch toggle = new()
        {
            IsChecked = value,
            OnContent = null,
            OffContent = null,
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (!_building)
                apply(toggle.IsChecked == true);
        };

        StackPanel texts = new() { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = label, Foreground = Text, FontSize = 13 });
        if (hint != null)
            texts.Children.Add(new TextBlock { Text = hint, Foreground = Muted, FontSize = 10.5, TextWrapping = TextWrapping.Wrap });

        Grid row = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = Brushes.Transparent };
        row.Children.Add(texts);
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        row.PointerReleased += (_, e) =>
        {
            // The whole row is a click target, not only the switch
            if (!_building && e.Source is Visual v && !IsInside(v, toggle))
                toggle.IsChecked = toggle.IsChecked != true;
        };
        parent.Children.Add(row);
    }

    private static bool IsInside(Visual source, Visual ancestor)
    {
        for (Visual? v = source; v != null; v = v.GetVisualParent())
            if (ReferenceEquals(v, ancestor))
                return true;
        return false;
    }

    /// <summary>A name with its value in a badge on the right, the slider under it, and an optional hint.</summary>
    private void AddSlider(StackPanel parent, string label, double min, double max, float value, Action<float> apply, string format, string? hint = null)
    {
        TextBlock number = new() { Foreground = Text, FontSize = 11.5, Text = value.ToString(format) };
        Grid head = Head(label, number);

        Slider slider = new() { Minimum = min, Maximum = max, Value = value, Margin = new Thickness(0, 2, 0, 0) };
        slider.ValueChanged += (_, e) =>
        {
            float v = (float)e.NewValue;
            number.Text = v.ToString(format);
            if (!_building)
                apply(v);
        };

        StackPanel row = new() { Spacing = 2 };
        row.Children.Add(head);
        row.Children.Add(slider);
        if (hint != null)
            row.Children.Add(new TextBlock { Text = hint, Foreground = Muted, FontSize = 10.5, TextWrapping = TextWrapping.Wrap });
        parent.Children.Add(row);
    }

    /// <summary>The ray traced Sun shadow quality: four steps (Low .. Ultra), see <see cref="SceneSettings.RtShadowQuality"/>.</summary>
    private StackPanel AddRtQualitySlider(StackPanel parent)
    {
        string[] names = SceneSettings.RtShadowQualityNames;
        TextBlock number = new() { Foreground = Text, FontSize = 11.5, Text = names[SceneSettings.RtShadowQuality] };
        Grid head = Head("RTX shadow quality", number);

        Slider slider = new()
        {
            Minimum = 0,
            Maximum = names.Length - 1,
            Value = SceneSettings.RtShadowQuality,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Margin = new Thickness(0, 2, 0, 0),
        };
        slider.ValueChanged += (_, e) =>
        {
            int v = (int)Math.Round(e.NewValue);
            number.Text = names[v];
            if (!_building)
                SceneSettings.RtShadowQuality = v;
        };

        StackPanel row = new() { Spacing = 2 };
        row.Children.Add(head);
        row.Children.Add(slider);
        row.Children.Add(new TextBlock
        {
            Text = "Low: 1/4 resolution, one ray, fastest. Medium: 1/3 resolution, up to 4 rays (default). High: 1/2 resolution, up to 8 rays, smoother penumbra. Ultra: full resolution shadow mask, up to 12 rays, sharpest edges. Higher costs more GPU time; the shadows counter in the Scene Viewer (F3) shows it. Needs ray tracing; applies to the Sun and to the Lights (bulbs) alike.",
            Foreground = Muted,
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
        });
        parent.Children.Add(row);
        return row;
    }

    /// <summary>A whole-number slider (1, 2, 3 ...) with its value in the badge and an optional hint.</summary>
    private void AddIntSlider(StackPanel parent, string label, int min, int max, int value, Action<int> apply, string? hint = null)
    {
        TextBlock number = new() { Foreground = Text, FontSize = 11.5, Text = value.ToString() };
        Grid head = Head(label, number);

        Slider slider = new()
        {
            Minimum = min,
            Maximum = max,
            Value = value,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Margin = new Thickness(0, 2, 0, 0),
        };
        slider.ValueChanged += (_, e) =>
        {
            int v = (int)Math.Round(e.NewValue);
            number.Text = v.ToString();
            if (!_building)
                apply(v);
        };

        StackPanel row = new() { Spacing = 2 };
        row.Children.Add(head);
        row.Children.Add(slider);
        if (hint != null)
            row.Children.Add(new TextBlock { Text = hint, Foreground = Muted, FontSize = 10.5, TextWrapping = TextWrapping.Wrap });
        parent.Children.Add(row);
    }

    /// <summary>A row of buttons of which exactly one is on (a segmented control).</summary>
    private void AddSegments(StackPanel parent, string label, int[] values, int current, Func<int, string> caption, Action<int> apply, string? hint = null)
    {
        TextBlock number = new() { Foreground = Text, FontSize = 11.5, Text = current + " \u00d7 " + current };
        Grid head = Head(label, number);

        UniformGrid strip = new() { Rows = 1, Columns = values.Length, Margin = new Thickness(0, 4, 0, 0) };
        ToggleButton[] buttons = new ToggleButton[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            int v = values[i];
            ToggleButton button = new()
            {
                Content = caption(v),
                IsChecked = v == current,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(i == 0 ? 0 : 3, 0, 0, 0),
                Padding = new Thickness(0, 6),
                CornerRadius = new CornerRadius(6),
            };
            button.Click += (_, _) =>
            {
                // Exactly one stays on: clicking the one that is on keeps it on
                for (int k = 0; k < buttons.Length; k++)
                    buttons[k].IsChecked = values[k] == v;
                number.Text = v + " \u00d7 " + v;
                if (!_building)
                    apply(v);
            };
            buttons[i] = button;
            strip.Children.Add(button);
        }

        StackPanel row = new() { Spacing = 2 };
        row.Children.Add(head);
        row.Children.Add(strip);
        if (hint != null)
            row.Children.Add(new TextBlock { Text = hint, Foreground = Muted, FontSize = 10.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        parent.Children.Add(row);
    }

    /// <summary>The line above a control: its name on the left, its current value in a badge on the right.</summary>
    private static Grid Head(string label, TextBlock number)
    {
        Border badge = new() { Background = Badge, CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 2), Child = number, HorizontalAlignment = HorizontalAlignment.Right };
        Grid head = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(new TextBlock { Text = label, Foreground = Text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(badge, 1);
        head.Children.Add(badge);
        return head;
    }
}
