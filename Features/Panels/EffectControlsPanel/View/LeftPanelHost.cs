namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;

/// <summary>
/// The top-left cell as a small tab host: [ Assets | Effect Controls ]. Both controls live on; a tab only switches visibility, so the
/// asset panel keeps scroll, selection and thumbnails. Switching is manual (selecting a clip does not steal the tab). A dot on the
/// Effect Controls tab shows that the selected clips have non-default effects. Everything stays in the left column: the viewer is a
/// native window that covers any Avalonia control drawn over it.
/// </summary>
public sealed class LeftPanelHost : Grid
{
    private readonly Control _assets;
    private readonly Control _effects;
    private readonly TabButton _assetsTab;
    private readonly TabButton _effectsTab;

    public LeftPanelHost(Control assets, EffectControlsPanelControl effects)
    {
        _assets = assets;
        _effects = effects;

        RowDefinitions = new RowDefinitions("Auto,*");

        _assetsTab = new TabButton("Assets");
        _effectsTab = new TabButton("Effect Controls");
        _assetsTab.Click += () => Show(effectsTab: false);
        _effectsTab.Click += () => Show(effectsTab: true);
        effects.HasEffectsChanged += has => _effectsTab.ShowDot = has;

        var strip = new StackPanel { Orientation = Orientation.Horizontal };
        strip.Children.Add(_assetsTab);
        strip.Children.Add(_effectsTab);

        var stripBorder = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = strip,
        };

        SetRow(stripBorder, 0);
        SetRow(_assets, 1);
        SetRow(_effects, 1);
        Children.Add(stripBorder);
        Children.Add(_assets);
        Children.Add(_effects);

        Show(effectsTab: false);
    }

    private void Show(bool effectsTab)
    {
        _assets.IsVisible = !effectsTab;
        _effects.IsVisible = effectsTab;
        _assetsTab.IsActive = !effectsTab;
        _effectsTab.IsActive = effectsTab;
    }

    private sealed class TabButton : Border
    {
        private readonly TextBlock _label;
        private readonly Ellipse _dot;
        private bool _active;
        private bool _hovered;

        public event Action? Click;

        public TabButton(string text)
        {
            Height = 28;
            Padding = new Thickness(12, 0);
            Cursor = new Cursor(StandardCursorType.Hand);
            BorderThickness = new Thickness(0, 0, 0, 2);

            _label = new TextBlock { Text = text, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            _dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = ThemeColors.Primary[8],
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false,
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_label);
            row.Children.Add(_dot);
            Child = row;
            Restyle();
        }

        public bool IsActive
        {
            get => _active;
            set
            {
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
            Background = _active ? ThemeColors.Neutral[1] : _hovered ? ThemeColors.Neutral[3] : Brushes.Transparent;
            BorderBrush = _active ? ThemeColors.Primary[8] : Brushes.Transparent;
            _label.Foreground = _active ? ThemeColors.Neutral[15] : ThemeColors.Neutral[10];
            _label.FontWeight = _active ? FontWeight.SemiBold : FontWeight.Normal;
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
}
