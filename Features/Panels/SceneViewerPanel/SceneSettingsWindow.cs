namespace SparkyEdit.SceneViewerPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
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
    private Action<double>? _distanceChanged; // set by the resolution dropdowns: the max shadow distance changed

    private SceneSettingsWindow() { }

    private static readonly IBrush Page = new SolidColorBrush(Color.Parse("#141417"));
    private static readonly IBrush Card = new SolidColorBrush(Color.Parse("#1d1d21"));
    private static readonly IBrush CardBorder = new SolidColorBrush(Color.Parse("#2b2b31"));
    private static readonly IBrush Divider = new SolidColorBrush(Color.Parse("#2b2b31"));
    private static readonly IBrush Text = new SolidColorBrush(Color.Parse("#e5e7eb"));
    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#8b93a1"));
    private static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#60a5fa"));
    private static readonly IBrush Badge = new SolidColorBrush(Color.Parse("#26262c"));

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
        };
        _window = window;
        window.Closed += (_, _) =>
        {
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
        AddToggle(shadows, "Cast shadows", "Master switch for shadows. One light casts them: the first Sun (or the default light), otherwise the first Light, that has Cast Shadows ticked in its own Light effect.", SceneSettings.Shadows, v =>
        {
            SceneSettings.Shadows = v;
            shadowBody.IsEnabled = v;
            shadowBody.Opacity = v ? 1 : 0.45;
        });
        shadowBody.IsEnabled = SceneSettings.Shadows;
        shadowBody.Opacity = SceneSettings.Shadows ? 1 : 0.45;
        AddSlider(shadowBody, "Softness", 0, 1, SceneSettings.ShadowSoftness, v => SceneSettings.ShadowSoftness = v, "P0", "Width of the soft edge. 0 is as sharp as the resolution allows.");
        AddSlider(shadowBody, "Edge smoothing", 0, 1, SceneSettings.ShadowSmoothing, v => SceneSettings.ShadowSmoothing = v, "P0", "Rounds off the pixelated staircase on shadow edges without making them softer. 0 is off; raise it until edges look smooth. Very high values can blotch leaf shadows.");
        AddSlider(shadowBody, "Darkness", 0, 1, SceneSettings.ShadowStrength, v => SceneSettings.ShadowStrength = v, "P0", "At 100% a shadow leaves only the ambient light.");
        AddSlider(shadowBody, "Bias", 0.25, 3, SceneSettings.ShadowBias, v => SceneSettings.ShadowBias = v, "\u00d70.00", "Raise it if surfaces show stripes, lower it if a shadow floats away from its object.");

        AddDistanceSlider(shadowBody, out ShadowCurveGraph graph);
        AddResolutionSliders(shadowBody, graph);
        AddCurveGraph(shadowBody, graph);
        AddDebugForce(shadowBody, graph);

        shadows.Children.Add(shadowBody);

        // ---- Viewport
        StackPanel viewport = Section(page, "Viewport");
        AddToggle(viewport, "Floor grid", null, SceneSettings.ShowGrid, v => SceneSettings.ShowGrid = v);
        AddToggle(viewport, "Canvas frame", null, SceneSettings.ShowCanvasFrame, v => SceneSettings.ShowCanvasFrame = v);
        AddToggle(viewport, "Sun / Light icons", null, SceneSettings.ShowLightIcons, v => SceneSettings.ShowLightIcons = v);
        AddSlider(viewport, "Field of view", 20, 100, SceneSettings.FieldOfView, v => SceneSettings.FieldOfView = v, "0\u00b0");
        AddSlider(viewport, "Culling distance", 0, 10000, SceneSettings.CullDistance, v => SceneSettings.CullDistance = v, "0 \"u\";;\"Off\"",
            "Objects farther than this from the camera are not drawn, and their shadows are skipped (it is also the camera's far clip plane). Off draws everything. Scene Viewer only: the final render is never culled.");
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

    /// <summary>The Sun's max shadow distance: a slider on a logarithmic scale (5 .. 1000 world units), so the near range is not squeezed into the first few pixels.</summary>
    private void AddDistanceSlider(StackPanel parent, out ShadowCurveGraph graph)
    {
        double lo = Math.Log(SceneSettings.MinShadowMaxDistance), hi = Math.Log(SceneSettings.MaxShadowMaxDistance);
        static string Format(float v) => v.ToString(v >= 100 ? "0" : "0.#") + " u";
        float current = SceneSettings.ShadowMaxDistance;

        TextBlock number = new() { Foreground = Text, FontSize = 11.5, Text = Format(current) };
        Grid head = Head("Max shadow distance", number);

        graph = new ShadowCurveGraph(SceneSettings.ShadowCurveHandles) { MaxDistance = current };
        ShadowCurveGraph graphRef = graph;

        Slider slider = new() { Minimum = 0, Maximum = 1, Value = (Math.Log(current) - lo) / (hi - lo), Margin = new Thickness(0, 2, 0, 0) };
        slider.ValueChanged += (_, e) =>
        {
            float v = (float)Math.Exp(lo + e.NewValue * (hi - lo));
            v = v < 20 ? MathF.Round(v * 2f) / 2f : v < 100 ? MathF.Round(v) : MathF.Round(v / 5f) * 5f; // steps that read well
            number.Text = Format(v);
            graphRef.MaxDistance = v;
            if (!_building)
            {
                SceneSettings.ShadowMaxDistance = v;
                _distanceChanged?.Invoke(SceneSettings.ShadowMaxDistance);
            }
        };

        StackPanel row = new() { Spacing = 2 };
        row.Children.Add(head);
        row.Children.Add(slider);
        row.Children.Add(new TextBlock
        {
            Text = "Shadows are drawn up to this far from the camera and fade out over the last 15%. Nothing farther casts or receives a sun shadow. It never depends on how many objects the scene has.",
            Foreground = Muted,
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
        });
        parent.Children.Add(row);
    }

    /// <summary>The shadow resolutions the dropdowns offer: shadow-map pixels spread across the whole max shadow distance.</summary>
    private static readonly int[] ResolutionChoices = [256, 512, 1024, 2048, 4096, 8192, 16384];

    /// <summary>Index of the choice closest to <paramref name="pixels"/> (compared on a log scale).</summary>
    private static int NearestChoice(double pixels)
    {
        int best = 0;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < ResolutionChoices.Length; i++)
        {
            double diff = Math.Abs(Math.Log(Math.Max(pixels, 1e-3) / ResolutionChoices[i]));
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = i;
            }
        }
        return best;
    }

    private static ComboBox ResolutionCombo(int selected) => new()
    {
        ItemsSource = Array.ConvertAll(ResolutionChoices, v => v.ToString("0") + " px"),
        SelectedIndex = selected,
        MinWidth = 110,
        HorizontalAlignment = HorizontalAlignment.Right,
    };

    /// <summary>A name on the left and a dropdown on the right.</summary>
    private static Grid HeadCombo(string label, ComboBox combo)
    {
        Grid head = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(new TextBlock { Text = label, Foreground = Text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(combo, 1);
        head.Children.Add(combo);
        return head;
    }

    /// <summary>
    /// Max / min shadow resolution as dropdowns of real sizes (256 .. 16384 px): the shadow-map pixels that would span the whole max shadow distance at that sharpness.
    /// The renderer and the saved settings keep using shadow texels per world unit (pixels / max distance), so changing the max distance keeps the chosen pixel sizes.
    /// Max is the top of the graph and a cap on sharpness, min the bottom (the coarsest far detail). The two keep min &lt;= max: moving one past the other drags the other along.
    /// </summary>
    private void AddResolutionSliders(StackPanel parent, ShadowCurveGraph graph)
    {
        int maxChoice = NearestChoice(SceneSettings.ShadowMaxResolution * SceneSettings.ShadowMaxDistance);
        int minChoice = NearestChoice(SceneSettings.ShadowMinResolution * SceneSettings.ShadowMaxDistance);
        ComboBox maxBox = ResolutionCombo(maxChoice);
        ComboBox minBox = ResolutionCombo(minChoice);
        bool syncing = false;

        void Refresh()
        {
            syncing = true;
            double distance = SceneSettings.ShadowMaxDistance;
            maxChoice = NearestChoice(SceneSettings.ShadowMaxResolution * distance);
            minChoice = NearestChoice(SceneSettings.ShadowMinResolution * distance);
            maxBox.SelectedIndex = maxChoice;
            minBox.SelectedIndex = minChoice;
            graph.SetResolutionRange(SceneSettings.ShadowMinResolution, SceneSettings.ShadowMaxResolution);
            syncing = false;
        }

        maxBox.SelectionChanged += (_, _) =>
        {
            if (_building || syncing || maxBox.SelectedIndex < 0)
                return;
            SceneSettings.ShadowMaxResolution = (float)(ResolutionChoices[maxBox.SelectedIndex] / (double)SceneSettings.ShadowMaxDistance);
            Refresh();
        };
        minBox.SelectionChanged += (_, _) =>
        {
            if (_building || syncing || minBox.SelectedIndex < 0)
                return;
            SceneSettings.ShadowMinResolution = (float)(ResolutionChoices[minBox.SelectedIndex] / (double)SceneSettings.ShadowMaxDistance);
            Refresh();
        };

        // The max distance changed: keep the chosen pixel sizes, so the density (what the renderer reads) follows
        _distanceChanged = distance =>
        {
            SceneSettings.ShadowMaxResolution = (float)(ResolutionChoices[maxChoice] / (double)distance);
            SceneSettings.ShadowMinResolution = (float)(ResolutionChoices[minChoice] / (double)distance);
            Refresh();
        };
        graph.SetResolutionRange(SceneSettings.ShadowMinResolution, SceneSettings.ShadowMaxResolution);

        StackPanel maxRow = new() { Spacing = 2 };
        maxRow.Children.Add(HeadCombo("Max resolution (near)", maxBox));
        maxRow.Children.Add(new TextBlock
        {
            Text = "The sharpest the shadow may get, in shadow-map pixels spread over the max shadow distance (the top of the graph). A cap: a bigger shadow map does not make it sharper, it lets sharp shadows reach farther.",
            Foreground = Muted,
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
        });
        StackPanel minRow = new() { Spacing = 2 };
        minRow.Children.Add(HeadCombo("Min resolution (far)", minBox));
        minRow.Children.Add(new TextBlock
        {
            Text = "The coarsest detail wanted, at the bottom of the graph. If the shadow map is too small to give the graph's detail, everything gets coarser by the same factor.",
            Foreground = Muted,
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
        });
        parent.Children.Add(maxRow);
        parent.Children.Add(minRow);
    }

    /// <summary>The shadow resolution graph, the same graph as the keyframes' speed curve: drag the handles, double-click to add one, double-click or right-click a handle to remove it.</summary>
    private void AddCurveGraph(StackPanel parent, ShadowCurveGraph graph)
    {
        const string Hint = "Top left is the Max resolution at the camera, bottom right the Min resolution at the max distance. Drag the handles between them; double-click the graph to add one, double-click or right-click a handle to remove it (Shift snaps).";

        Grid head = Head("Shadow resolution by distance", new TextBlock { Foreground = Text, FontSize = 11.5, Text = "drag the handles" });

        graph.Changed += handles =>
        {
            if (!_building)
                SceneSettings.SetShadowCurveHandles(handles);
        };

        TextBlock readout = new() { Text = Hint, Foreground = Muted, FontSize = 10.5, TextWrapping = TextWrapping.Wrap };
        graph.ReadoutChanged += text => readout.Text = text ?? Hint;

        Button resetCurve = new()
        {
            Content = "Reset graph",
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(10, 4),
            CornerRadius = new CornerRadius(6),
            FontSize = 11.5,
        };
        resetCurve.Click += (_, _) =>
        {
            SceneSettings.ResetShadowCurve();
            graph.SetHandles(SceneSettings.ShadowCurveHandles);
        };

        StackPanel row = new() { Spacing = 6 };
        row.Children.Add(head);
        row.Children.Add(graph);
        row.Children.Add(readout);
        row.Children.Add(resetCurve);
        parent.Children.Add(row);
    }

    /// <summary>
    /// Debug: forces the shadow to the resolution the graph has at one distance (0.0 = at the camera .. 1.0 = at the max distance), everywhere in the scene,
    /// so the change of resolution along the graph can be seen without moving the camera far away. A marker shows the forced position on the graph. Not saved.
    /// </summary>
    private void AddDebugForce(StackPanel parent, ShadowCurveGraph graph)
    {
        TextBlock number = new() { Foreground = Text, FontSize = 11.5 };
        Grid head = Head("Debug: force graph position", number);

        Slider slider = new()
        {
            Minimum = 0,
            Maximum = 1,
            Value = SceneSettings.DebugForceDistance,
            SmallChange = 0.01,
            LargeChange = 0.1,
            TickFrequency = 0.1,
            Margin = new Thickness(0, 2, 0, 0),
            IsEnabled = SceneSettings.DebugForceOn,
        };

        void Show()
        {
            bool on = SceneSettings.DebugForceOn;
            float d = SceneSettings.DebugForceDistance;
            number.Text = on ? d.ToString("0.00") : "Off";
            slider.IsEnabled = on;
            graph.SetForcedDistance(on ? d : null);
        }

        slider.ValueChanged += (_, e) =>
        {
            if (_building)
                return;
            SceneSettings.DebugForceDistance = (float)e.NewValue;
            Show();
        };

        ToggleSwitch toggle = new()
        {
            IsChecked = SceneSettings.DebugForceOn,
            OnContent = null,
            OffContent = null,
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_building)
                return;
            SceneSettings.DebugForceOn = toggle.IsChecked == true;
            Show();
        };

        Grid toggleRow = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        toggleRow.Children.Add(new TextBlock { Text = "Force the shadow to one graph position", Foreground = Text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(toggle, 1);
        toggleRow.Children.Add(toggle);

        Show();

        StackPanel row = new() { Spacing = 2 };
        row.Children.Add(toggleRow);
        row.Children.Add(head);
        row.Children.Add(slider);
        row.Children.Add(new TextBlock
        {
            Text = "0.0 makes the whole scene use the shadow resolution of the graph at the camera, 1.0 the resolution at the max distance. Turn it off to use the graph normally. Not saved.",
            Foreground = Muted,
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
        });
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
