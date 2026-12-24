namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.EffectControlsPanel;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;

/// <summary>
/// The strip above the whole top area: one icon per tool panel (grouped: media | effects | text and audio | tools), the other dock panels (Export Queue),
/// then the windows (Export, Sketchfab, Scene Viewer, Settings, ...) on the right.
/// <para>
/// Every panel and window icon is a toggle: it opens what is closed and closes what is open, and it never touches anything else, so any number of panels and windows can be open at once.
/// An icon is lit when its panel is on screen / its window is open. That state is always read from the dock layout or the window, never stored here, so closing something any other way
/// (the panel's x, a shortcut, the window's own close button) keeps the icons right. Export is the one exception: it is modal, so it can only be opened from here.
/// </para>
/// Hovering an icon shows its name. The strip sits above the native viewer (which covers any Avalonia control drawn over it), never on top of it.
/// </summary>
internal sealed class TopBar : Border
{
    private readonly DockWorkspaceManager _workspace;
    private readonly Dictionary<LeftPanelTab, IconButton> _tabs = new();
    private readonly List<(IconButton Button, Func<bool> IsOn)> _toggles = new();

    /// <param name="workspace">Owns the panels: every panel icon toggles one of its panels.</param>
    /// <param name="openExport">Export is modal, so it is an action and not a toggle.</param>
    /// <param name="toggleDev">Only passed when started with run.py (SPARKYEDIT_DEV=1), never in the shipped binary.</param>
    public TopBar(DockWorkspaceManager workspace, Action openExport, Action? toggleDev = null)
    {
        _workspace = workspace;
        Height = 40;
        Background = ThemeColors.Neutral[2];
        BorderBrush = ThemeColors.Neutral[4];
        BorderThickness = new Thickness(0, 0, 0, 1);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Spacing = 2 };

        // Media
        AddTool(left, LeftPanelTab.Assets, Icons.Assets);
        AddTool(left, LeftPanelTab.WebImages, Icons.WebImages, "Web Images\nSearch Bing, DuckDuckGo, and GIFs and drag onto the timeline.");
        AddTool(left, LeftPanelTab.Record, Icons.Record);
        AddTool(left, LeftPanelTab.Script, Icons.Script);
        left.Children.Add(Divider());
        // Effects
        AddTool(left, LeftPanelTab.EffectsLibrary, Icons.Effects);
        AddTool(left, LeftPanelTab.Effects, Icons.EffectControls);
        AddTool(left, LeftPanelTab.Transitions, Icons.Transitions);
        AddTool(left, LeftPanelTab.TransitionControls, Icons.TransitionControls);
        left.Children.Add(Divider());
        // Text and audio
        AddTool(left, LeftPanelTab.TextStyle, Icons.TextStyle);
        AddTool(left, LeftPanelTab.Fonts, Icons.Fonts, "Fonts (Ctrl+Shift+F)");
        AddTool(left, LeftPanelTab.Tts, Icons.TextToSpeech);
        AddTool(left, LeftPanelTab.Transcribe, Icons.Transcribe);
        AddTool(left, LeftPanelTab.Silence, Icons.Silence);
        AddTool(left, LeftPanelTab.VocalIsolator, Icons.VocalIsolator);
        left.Children.Add(Divider());
        // Tools
        AddTool(left, LeftPanelTab.Track, Icons.Track);
        AddTool(left, LeftPanelTab.Roto, Icons.Roto);
        AddTool(left, LeftPanelTab.Particles, Icons.Particles);
        AddTool(left, LeftPanelTab.CustomElements, Icons.CustomElements);
        AddTool(left, LeftPanelTab.Materials, Icons.Materials);
        AddTool(left, LeftPanelTab.ImageGen, Icons.ImageGen);
        AddTool(left, LeftPanelTab.DepthGen, Icons.DepthGen);
        AddTool(left, LeftPanelTab.SlowMo, Icons.SlowMo);
        left.Children.Add(Divider());
        // Other panels
        AddPanel(left, DockPresets.ViewerId, "Viewer\nThe preview of the timeline.", Icons.Viewer);
        AddPanel(left, DockPresets.TimelineId, "Timeline\nTracks and clips.", Icons.Timeline);
        AddPanel(left, DockPresets.ExportQueueId, "Export Queue\nBackground exports and their progress.", Icons.ExportQueue);

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Spacing = 2 };
        if (toggleDev != null)
            right.Children.Add(ActionButton(null, "Dev panel\nDebug tests (only in dev runs).", toggleDev, glyph: "🐞"));
        right.Children.Add(ActionButton(Icons.Export, "Export (Ctrl+E)\nExport the timeline to a video file. Right click the viewer to copy the current frame.", openExport));
        AddToggle(right, Icons.Sketchfab, null, "Sketchfab (Ctrl+Shift+M)\nDownload 3D models from Sketchfab.", () => SketchfabWindow.Instance.IsOpen, SketchfabWindow.Instance.Toggle);
        AddPanel(right, DockPresets.SceneViewerId, "Scene Viewer (Ctrl+Shift+V)", Icons.Scene);
        AddToggle(right, Icons.Keyboard, null, "Keyboard Shortcuts (Ctrl+Shift+K)\nSee and change the keys of the Timeline, Effect Controls and Viewer.", () => ShortcutsWindow.Instance.IsOpen, ShortcutsWindow.Instance.Toggle);
        AddToggle(right, Icons.Settings, null, "Settings (Ctrl+,)", () => SettingsWindow.Instance.IsOpen, SettingsWindow.Instance.Toggle);

        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);
        row.Children.Add(left);
        Child = row;

        // The icons only mirror the state of the panels and windows: any change of it (from here or from anywhere else) refreshes them all
        _workspace.LayoutChanged += Refresh;
        SketchfabWindow.Instance.OpenChanged += Refresh;
        ShortcutsWindow.Instance.OpenChanged += Refresh;
        SettingsWindow.Instance.OpenChanged += Refresh;
        Refresh();
    }

    /// <summary>Shows or hides the small dot on a tool icon (Effect Controls: the selected clips have non-default effects).</summary>
    public void SetDot(LeftPanelTab tab, bool visible)
    {
        if (_tabs.TryGetValue(tab, out IconButton? button))
            button.ShowDot = visible;
    }

    /// <summary>Lights every icon whose panel is on screen or whose window is open.</summary>
    private void Refresh()
    {
        foreach ((IconButton button, Func<bool> isOn) in _toggles)
            button.IsActive = isOn();
    }

    private void AddTool(Panel parent, LeftPanelTab tab, string pathData, string? tip = null)
    {
        string id = ToolPanels.IdOf(tab);
        string title = tip ?? ToolPanels.TitleOf(tab);
        _tabs[tab] = AddPanel(parent, id, title, pathData);
    }

    /// <summary>An icon that toggles one dock panel (see <see cref="DockWorkspaceManager.TogglePanel"/>).</summary>
    private IconButton AddPanel(Panel parent, string panelId, string tip, string pathData) =>
        AddToggle(parent, pathData, null, tip, () => _workspace.IsPanelVisible(panelId), () => _workspace.TogglePanel(panelId));

    private IconButton AddToggle(Panel parent, string? pathData, string? glyph, string tip, Func<bool> isOn, Action toggle)
    {
        var button = new IconButton(pathData, glyph, tip);
        button.Click += () =>
        {
            toggle();
            Refresh();
        };
        _toggles.Add((button, isOn));
        parent.Children.Add(button);
        return button;
    }

    private static IconButton ActionButton(string? pathData, string tip, Action onClick, string? glyph = null)
    {
        var button = new IconButton(pathData, glyph, tip);
        button.Click += onClick;
        return button;
    }

    private static Border Divider() => new()
    {
        Width = 1,
        Height = 18,
        Margin = new Thickness(6, 0),
        Background = ThemeColors.Neutral[5],
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>One square icon button: stroke icon (or a text glyph), hover tint, active underline, optional dot, tooltip.</summary>
    private sealed class IconButton : Border
    {
        private readonly Path? _path;
        private readonly TextBlock? _glyph;
        private readonly Ellipse _dot;
        private bool _active;
        private bool _hovered;

        public event Action? Click;

        public IconButton(string? pathData, string? glyph, string tip)
        {
            Width = 32;
            Height = 32;
            Cursor = new Cursor(StandardCursorType.Hand);
            BorderThickness = new Thickness(0, 0, 0, 2);
            Focusable = false; // a focused control would react to Space, and Space is play / pause

            var grid = new Grid();
            if (pathData != null)
            {
                _path = new Path
                {
                    Data = Geometry.Parse(pathData),
                    StrokeThickness = 1.8,
                    StrokeLineCap = PenLineCap.Round,
                    StrokeJoin = PenLineJoin.Round,
                };
                var canvas = new Canvas { Width = 24, Height = 24 };
                canvas.Children.Add(_path);
                grid.Children.Add(new Viewbox { Width = 20, Height = 20, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = canvas });
            }
            else
            {
                _glyph = new TextBlock { Text = glyph, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                grid.Children.Add(_glyph);
            }

            _dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = ThemeColors.Primary[8],
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 3, 3, 0),
                IsVisible = false,
                IsHitTestVisible = false,
            };
            grid.Children.Add(_dot);
            Child = grid;

            ToolTip.SetTip(this, tip);
            ToolTip.SetShowDelay(this, 300);
            ToolTip.SetPlacement(this, PlacementMode.Bottom);
            Restyle();
        }

        public bool IsActive
        {
            get => _active;
            set
            {
                if (_active == value)
                    return;
                _active = value;
                Restyle();
            }
        }

        public bool ShowDot
        {
            get => _dot.IsVisible;
            set => _dot.IsVisible = value;
        }

        private void Restyle()
        {
            Background = _active ? ThemeColors.Neutral[4] : _hovered ? ThemeColors.Neutral[3] : Brushes.Transparent;
            BorderBrush = _active ? ThemeColors.Primary[8] : Brushes.Transparent;
            IBrush ink = _active ? ThemeColors.Neutral[15] : _hovered ? ThemeColors.Neutral[13] : ThemeColors.Neutral[10];
            if (_path != null)
                _path.Stroke = ink;
            if (_glyph != null)
                _glyph.Foreground = ink;
        }

        protected override void OnPointerEntered(PointerEventArgs e)
        {
            base.OnPointerEntered(e);
            _hovered = true;
            Restyle();
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            _hovered = false;
            Restyle();
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                Click?.Invoke();
                e.Handled = true;
            }
        }
    }

    /// <summary>Stroke icons on a 24 x 24 grid (SVG path syntax), drawn by <see cref="IconButton"/> at 20 px.</summary>
    internal static class Icons
    {
        private static readonly Dictionary<string, string> ById = BuildMap();

        /// <summary>The stroke icon of a dock panel (the top bar button's icon, also shown on the panel's tab), or null for an unknown id.</summary>
        public static string? For(string panelId) => ById.TryGetValue(panelId, out string? path) ? path : null;

        private static Dictionary<string, string> BuildMap()
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            void Tool(LeftPanelTab tab, string path) => map[ToolPanels.IdOf(tab)] = path;
            Tool(LeftPanelTab.Assets, Assets);
            Tool(LeftPanelTab.WebImages, WebImages);
            Tool(LeftPanelTab.Record, Record);
            Tool(LeftPanelTab.Script, Script);
            Tool(LeftPanelTab.EffectsLibrary, Effects);
            Tool(LeftPanelTab.Effects, EffectControls);
            Tool(LeftPanelTab.Transitions, Transitions);
            Tool(LeftPanelTab.TransitionControls, TransitionControls);
            Tool(LeftPanelTab.TextStyle, TextStyle);
            Tool(LeftPanelTab.Fonts, Fonts);
            Tool(LeftPanelTab.Tts, TextToSpeech);
            Tool(LeftPanelTab.Transcribe, Transcribe);
            Tool(LeftPanelTab.Silence, Silence);
            Tool(LeftPanelTab.VocalIsolator, VocalIsolator);
            Tool(LeftPanelTab.Track, Track);
            Tool(LeftPanelTab.Roto, Roto);
            Tool(LeftPanelTab.Particles, Particles);
            Tool(LeftPanelTab.CustomElements, CustomElements);
            Tool(LeftPanelTab.Materials, Materials);
            Tool(LeftPanelTab.ImageGen, ImageGen);
            Tool(LeftPanelTab.DepthGen, DepthGen);
            Tool(LeftPanelTab.SlowMo, SlowMo);
            map[DockPresets.ExportQueueId] = ExportQueue;
            map[DockPresets.SceneViewerId] = Scene;
            map[DockPresets.ViewerId] = Viewer;
            map[DockPresets.TimelineId] = Timeline;
            return map;
        }

        public const string Viewer = "M3 5h18v12H3z M8 21h8 M12 17v4 M10 9l5 3-5 3z";
        public const string Timeline = "M3 6h9v3H3z M8 11h13v3H8z M3 16h11v3H3z";
        public const string Assets = "M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z";
        public const string WebImages = "M3 5a2 2 0 0 1 2-2h11a2 2 0 0 1 2 2v7 M3 15l4-4 3 3 2-2 M8.5 7.5a1.5 1.5 0 1 0 0.01 0 M16 17a3 3 0 1 0 0.01 0 M18.2 19.2L21 22";
        public const string Record = "M12 3a3 3 0 0 0-3 3v6a3 3 0 0 0 6 0V6a3 3 0 0 0-3-3z M6 11a6 6 0 0 0 12 0 M12 17v4 M9 21h6";
        public const string Script = "M6 3h8l4 4v14H6z M14 3v4h4 M9 12h6 M9 16h6";
        public const string Effects = "M10 4l1.8 5.2L17 11l-5.2 1.8L10 18l-1.8-5.2L3 11l5.2-1.8z M19 14v4 M17 16h4";
        public const string EffectControls = "M4 7h9 M17 7h3 M4 12h3 M11 12h9 M4 17h11 M19 17h1 M13 7a2 2 0 1 0 4 0a2 2 0 1 0-4 0 M7 12a2 2 0 1 0 4 0a2 2 0 1 0-4 0 M15 17a2 2 0 1 0 4 0a2 2 0 1 0-4 0";
        public const string Transitions = "M4 8h13 M13 4l4 4-4 4 M20 16H7 M11 12l-4 4 4 4";
        public const string TransitionControls = "M5.5 20C13 20 11 4 18.5 4 M2.5 20a1.5 1.5 0 1 0 3 0a1.5 1.5 0 1 0-3 0 M18.5 4a1.5 1.5 0 1 0 3 0a1.5 1.5 0 1 0-3 0";
        public const string TextStyle = "M5 7V5h14v2 M12 5v14 M9 19h6";
        public const string Fonts = "M3 18l4.5-12 4.5 12 M4.9 13.5h5.2 M14 15.3a2.7 2.7 0 1 0 5.4 0a2.7 2.7 0 1 0-5.4 0 M19.4 12.6v5.4";
        public const string TextToSpeech = "M4 9v6h4l5 4V5L8 9z M16.5 9a4 4 0 0 1 0 6 M19 6.5a8 8 0 0 1 0 11";
        public const string Transcribe = "M5 5h14a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2z M7 11h3 M12 11h5 M7 15h5 M14 15h3";
        public const string Silence = "M3 10v4 M6 7v10 M9 9v6 M15 9v6 M18 7v10 M21 10v4 M12 3v3 M12 10v4 M12 18v3";
        public const string VocalIsolator = "M8 4a2.5 2.5 0 0 0-2.5 2.5v4a2.5 2.5 0 0 0 5 0v-4A2.5 2.5 0 0 0 8 4z M4 10.5a4 4 0 0 0 8 0 M8 14.5v3 M6 17.5h4 M15 7h6 M15 12h4 M15 17h6";
        public const string Track = "M7 12a5 5 0 1 0 10 0a5 5 0 1 0-10 0 M12 2v5 M12 17v5 M2 12h5 M17 12h5";
        public const string Roto = "M12 4c5 0 8 5 5 10c-2 4-8 6-11 2c-3-4 1-12 6-12z M10.7 4a1.3 1.3 0 1 0 2.6 0a1.3 1.3 0 1 0-2.6 0 M15.7 14a1.3 1.3 0 1 0 2.6 0a1.3 1.3 0 1 0-2.6 0 M4.7 16a1.3 1.3 0 1 0 2.6 0a1.3 1.3 0 1 0-2.6 0";
        public const string Particles = "M5 15a3 3 0 1 0 6 0a3 3 0 1 0-6 0 M12 8a2.2 2.2 0 1 0 4.4 0a2.2 2.2 0 1 0-4.4 0 M16 16a1.5 1.5 0 1 0 3 0a1.5 1.5 0 1 0-3 0 M7 6a1 1 0 1 0 2 0a1 1 0 1 0-2 0";
        public const string CustomElements = "M3 3h8v8H3z M13 7a4 4 0 1 0 8 0a4 4 0 1 0-8 0 M3 21l4.5-8L12 21z M14 14h7v7h-7z";
        public const string Materials = "M12 3a9 9 0 1 0 0 18a9 9 0 1 0 0-18z M12 3c2.5 2.5 4 5.5 4 9s-1.5 6.5-4 9 M3 12h18";
        public const string ImageGen = "M6 4h12a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2z M4 16l5-5 4 4 2-2 5 5 M14.5 9a1.3 1.3 0 1 0 2.6 0a1.3 1.3 0 1 0-2.6 0";
        public const string DepthGen = "M4 5h16v14H4z M7 8.5h10v7H7z M10 11h4v2h-4z";
        public const string SlowMo = "M12 6v6l4 2 M4.9 4.9a10 10 0 1 1-1.9 5.1 M3 4v4h4";
        // A list with a download arrow
        public const string ExportQueue = "M4 6h11 M4 12h7 M4 18h7 M17 11v8 M14 16l3 3 3-3";
        public const string Export = "M12 15V3 M7 8l5-5 5 5 M4 15v4a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-4";
        public const string Sketchfab = "M12 3l8 4.5v9L12 21l-8-4.5v-9z M4 7.5l8 4.5 8-4.5 M12 12v9";
        public const string Settings = "M19.00 10.32 L21.51 10.72 L21.51 13.28 L19.00 13.68 L18.14 15.76 L19.63 17.82 L17.82 19.63 L15.76 18.14 L13.68 19.00 L13.28 21.51 L10.72 21.51 L10.32 19.00 L8.24 18.14 L6.18 19.63 L4.37 17.82 L5.86 15.76 L5.00 13.68 L2.49 13.28 L2.49 10.72 L5.00 10.32 L5.86 8.24 L4.37 6.18 L6.18 4.37 L8.24 5.86 L10.32 5.00 L10.72 2.49 L13.28 2.49 L13.68 5.00 L15.76 5.86 L17.82 4.37 L19.63 6.18 L18.14 8.24 z M9 12a3 3 0 1 0 6 0a3 3 0 1 0-6 0";
        public const string Keyboard = "M4 6h16a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2z M6 10h.01 M10 10h.01 M14 10h.01 M18 10h.01 M7 14h10";
        public const string Scene = "M12 3l9 5-9 5-9-5z M3 12.5l9 5 9-5 M3 16.5l9 5 9-5";
    }
}
