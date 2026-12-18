using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Path = Avalonia.Controls.Shapes.Path;

namespace SparkyEdit.Features;

/// <summary>
/// Host for the toasts. Add it as a child of a grid that spans the whole window.
///
/// The toasts live in a <see cref="Popup"/>, i.e. their own top-level window. The viewer and the timeline are native child
/// windows (HWND + swapchain) and a native child window always paints above ordinary Avalonia visuals, so toasts drawn inside
/// this canvas would be hidden behind the viewer. A popup window is not. (Same reason ContextMenuView uses a popup.)
/// </summary>
public class NotificationView : Canvas
{
    private const string InfoIcon =
        "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm1 15h-2v-6h2v6zm0-8h-2V7h2v2z";
    private const string WarningIcon =
        "M1 21h22L12 2 1 21zm12-3h-2v-2h2v2zm0-4h-2v-4h2v4z";
    private const string ErrorIcon =
        "M12 2C6.47 2 2 6.47 2 12s4.47 10 10 10 10-4.47 10-10S17.53 2 12 2zm5 13.59L15.59 17 12 13.41 8.41 17 7 15.59 10.59 12 7 8.41 8.41 7 12 10.59 15.59 7 17 8.41 13.41 12 17 15.59z";
    private const string CloseIcon =
        "M19 6.41L17.59 5 12 10.59 6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 12 13.41 17.59 19 19 17.59 13.41 12z";

    private const double CardWidth = 300; // Matches blueprint MaxWidth
    private const double EdgeMargin = 16;
    private const double CardGap = 10;

    private readonly Dictionary<Notification, Border> _cards = [];
    private readonly List<Border> _order = []; // index 0 = newest (top-most)

    // The toasts, stacked top to bottom, newest first. Its margin is the gap to the window edge.
    private readonly StackPanel _stack = new()
    {
        Orientation = Orientation.Vertical,
        Spacing = CardGap,
        Margin = new Thickness(EdgeMargin),
        Width = CardWidth,
    };

    private readonly Popup _popup;

    public NotificationView()
    {
        _popup = new Popup
        {
            PlacementTarget = this,
            // Top-right corner of the popup at the top-right corner of this overlay; it grows downward
            Placement = PlacementMode.AnchorAndGravity,
            PlacementAnchor = PopupAnchor.TopRight,
            PlacementGravity = PopupGravity.BottomLeft,
            IsLightDismissEnabled = false,
            WindowManagerAddShadowHint = false,
            Child = new Border { Background = Brushes.Transparent, Child = _stack },
        };
        Children.Add(_popup);

        NotificationPortal.Instance.Opened += OnOpened;
        NotificationPortal.Instance.Closed += OnClosed;
        NotificationPortal.Instance.Cleared += OnCleared;
    }

    private void OnOpened(Notification notification)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnOpened(notification));
            return;
        }

        var card = BuildCard(notification);
        _cards[notification] = card;
        _order.Insert(0, card);
        _stack.Children.Insert(0, card);
        _popup.IsOpen = true;
        AnimateIn(card);
    }

    private async void OnClosed(Notification notification)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnClosed(notification));
            return;
        }

        if (_cards.Remove(notification, out var card))
        {
            _order.Remove(card);
            await FadeOutAsync(card);
            _stack.Children.Remove(card);
            CloseIfEmpty();
        }
    }

    private void OnCleared()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnCleared);
            return;
        }

        _cards.Clear();
        _order.Clear();
        _stack.Children.Clear();
        CloseIfEmpty();
    }

    // An open popup with nothing in it would still be a (transparent) window that swallows mouse clicks
    private void CloseIfEmpty()
    {
        if (_stack.Children.Count == 0)
            _popup.IsOpen = false;
    }

    private Border BuildCard(Notification notification)
    {
        var (accentColor, iconGeometry) = ResolveStyle(notification.Type);
        var accent = new SolidColorBrush(accentColor);
        var accentSoft = new SolidColorBrush(Color.FromArgb(32, accentColor.R, accentColor.G, accentColor.B));

        // 1. Instantiate the blueprint UserControl
        var blueprint = CreateBlueprintInstance();

        // 2. Query named elements from the blueprint
        var root = FindNamed<Grid>(blueprint, "Root");
        var header = FindNamed<Grid>(blueprint, "Header");
        var iconSlot = FindNamed<Border>(blueprint, "NotificationTypeIcon");
        var titleSlot = FindNamed<Border>(blueprint, "Title");
        var closeSlot = FindNamed<Border>(blueprint, "CloseButton");
        var bodySlot = FindNamed<Border>(blueprint, "BodyContent");
        var progressSlot = FindNamed<Border>(blueprint, "ProgressBar");

        // 3. Clear mockup visualization colors & configure Header
        if (header != null)
        {
            header.Background = Brushes.Transparent;
            header.Margin = new Thickness(6, 4, 6, 0);
        }

        // --- Notification Type Icon Slot ---
        if (iconSlot != null)
        {
            iconSlot.Background = Brushes.Transparent;
            iconSlot.CornerRadius = new CornerRadius(4);
            iconSlot.Child = new Path
            {
                Data = Geometry.Parse(iconGeometry),
                Fill = accent,
                Width = 15,
                Height = 15,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        // --- Title Slot ---
        if (titleSlot != null)
        {
            titleSlot.Background = Brushes.Transparent;
            titleSlot.Padding = new Thickness(6, 0, 4, 0);
            titleSlot.VerticalAlignment = VerticalAlignment.Center;

            if (!string.IsNullOrEmpty(notification.Title))
            {
                titleSlot.Child = new TextBlock
                {
                    Text = notification.Title,
                    FontSize = 13,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeColors.Neutral[14],
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
            }
        }

        // --- Close Button Slot ---
        if (closeSlot != null)
        {
            closeSlot.Background = Brushes.Transparent;
            closeSlot.CornerRadius = new CornerRadius(10);
            closeSlot.Cursor = new Cursor(StandardCursorType.Hand);
            closeSlot.HorizontalAlignment = HorizontalAlignment.Center;
            closeSlot.VerticalAlignment = VerticalAlignment.Center;

            closeSlot.Tag = new NotificationCloseTag(notification);

            var closeGlyph = new Path
            {
                Data = Geometry.Parse(CloseIcon),
                Fill = ThemeColors.Neutral[9],
                Width = 9,
                Height = 9,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            closeSlot.Child = closeGlyph;

            closeSlot.PointerEntered += (_, _) =>
                closeSlot.Background = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));
            closeSlot.PointerExited += (_, _) =>
                closeSlot.Background = Brushes.Transparent;
        }

        // --- Body Content Slot ---
        if (bodySlot != null)
        {
            bodySlot.Background = Brushes.Transparent;
            bodySlot.Padding = new Thickness(12, 4, 12, 10);

            if (!string.IsNullOrEmpty(notification.Content))
            {
                bodySlot.Child = new TextBlock
                {
                    Text = notification.Content,
                    FontSize = 12,
                    Foreground = ThemeColors.Neutral[10],
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 16,
                };
            }
        }

        // --- Progress Bar Slot ---
        if (progressSlot != null)
        {
            if (notification.DurationMs > 0)
            {
                progressSlot.Background = accentSoft;

                var fill = new Border
                {
                    Background = accent,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Height = 5,
                    Width = CardWidth,
                    Transitions = new Transitions
                    {
                        new DoubleTransition
                        {
                            Property = Layoutable.WidthProperty,
                            Duration = TimeSpan.FromMilliseconds(notification.DurationMs),
                            Easing = new LinearEasing(),
                        }
                    }
                };

                progressSlot.Child = fill;

                // Animate fill countdown on the next UI frame
                Dispatcher.UIThread.Post(() => fill.Width = 0, DispatcherPriority.Background);
            }
            else
            {
                // Persistent notification bottom accent bar
                progressSlot.Background = accent;
            }
        }

        // 4. Wrap blueprint in the card container shell
        var surface = ThemeColors.Neutral[3].Color;
        var cardShell = new Border
        {
            Width = CardWidth,
            Background = new SolidColorBrush(Color.FromArgb(248, surface.R, surface.G, surface.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Tag = notification,
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = 0,
                OffsetY = 6,
                Blur = 18,
                Color = Color.FromArgb(150, 0, 0, 0),
            }),
            Child = blueprint,
        };

        // Pause/resume dismiss timer when hovering the card
        cardShell.PointerEntered += (_, _) => NotificationPortal.Instance.PauseDismiss(notification);
        cardShell.PointerExited += (_, _) => NotificationPortal.Instance.ResumeDismiss(notification);

        return cardShell;
    }

    /// <summary>
    /// Instantiates the NotificationViewBlueprint safely and ensures component initialization.
    /// Includes a structural fallback if the AXAML type cannot be loaded dynamically.
    /// </summary>
    private static Control CreateBlueprintInstance()
    {
        var asm = typeof(Notification).Assembly;
        var bpType = asm.GetType("SparkyEdit.NotificationViewBlueprint")
                     ?? asm.GetType("SparkyEdit.NotificationViewNew");

        if (bpType != null)
        {
            try
            {
                var instance = (Control)Activator.CreateInstance(bpType)!;
                if (instance is UserControl uc && uc.Content == null)
                {
                    var initMethod = bpType.GetMethod(
                        "InitializeComponent",
                        System.Reflection.BindingFlags.Public |
                        System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Instance,
                        null,
                        Type.EmptyTypes,
                        null);

                    initMethod?.Invoke(uc, null);
                }

                if (instance is UserControl { Content: not null })
                    return instance;
            }
            catch
            {
                // Fall back to building the identical tree manually
            }
        }

        return CreateFallbackBlueprint();
    }

    private static UserControl CreateFallbackBlueprint()
    {
        var root = new Grid
        {
            Name = "Root",
            MaxWidth = CardWidth,
            MaxHeight = 300,
            RowDefinitions = new RowDefinitions("30,*,5"),
        };

        var header = new Grid
        {
            Name = "Header",
            ColumnDefinitions = new ColumnDefinitions("30,*,30"),
        };
        Grid.SetRow(header, 0);

        var iconBorder = new Border { Name = "NotificationTypeIcon", Width = 20, Height = 20 };
        Grid.SetColumn(iconBorder, 0);

        var titleBorder = new Border { Name = "Title" };
        Grid.SetColumn(titleBorder, 1);

        var closeBorder = new Border { Name = "CloseButton", Width = 20, Height = 20 };
        Grid.SetColumn(closeBorder, 2);

        header.Children.Add(iconBorder);
        header.Children.Add(titleBorder);
        header.Children.Add(closeBorder);

        var bodyBorder = new Border { Name = "BodyContent" };
        Grid.SetRow(bodyBorder, 1);

        var progressBorder = new Border { Name = "ProgressBar" };
        Grid.SetRow(progressBorder, 2);

        root.Children.Add(header);
        root.Children.Add(bodyBorder);
        root.Children.Add(progressBorder);

        return new UserControl { Content = root };
    }

    private static T? FindNamed<T>(Control parent, string name) where T : Control
    {
        return parent.FindControl<T>(name)
               ?? parent.FindNameScope()?.Find<T>(name)
               ?? FindVisualChild<T>(parent, name);
    }

    private static T? FindVisualChild<T>(Control parent, string name) where T : Control
    {
        if (parent.Name == name && parent is T match)
            return match;

        if (parent is ContentControl { Content: Control ccChild })
        {
            var found = FindVisualChild<T>(ccChild, name);
            if (found != null) return found;
        }
        else if (parent is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                var found = FindVisualChild<T>(child, name);
                if (found != null) return found;
            }
        }
        else if (parent is Decorator { Child: Control decChild })
        {
            var found = FindVisualChild<T>(decChild, name);
            if (found != null) return found;
        }

        return null;
    }

    private static (Color Accent, string Icon) ResolveStyle(NotificationType type) => type switch
    {
        NotificationType.Information => (ThemeColors.Cyan[8].Color, InfoIcon),
        NotificationType.Warning => (ThemeColors.Warning[8].Color, WarningIcon),
        NotificationType.Error => (ThemeColors.Danger[8].Color, ErrorIcon),
        _ => (ThemeColors.Neutral[8].Color, InfoIcon),
    };

    private static TransformOperations Translate(double x)
    {
        var builder = TransformOperations.CreateBuilder(1);
        builder.AppendTranslate(x, 0);
        return builder.Build();
    }

    private static void AnimateIn(Border card)
    {
        card.Opacity = 0;
        card.RenderTransform = Translate(28);

        card.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(280),
                Easing = new CubicEaseOut(),
            },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(320),
                Easing = new CubicEaseOut(),
            },
        };

        Dispatcher.UIThread.Post(() =>
        {
            card.Opacity = 1;
            card.RenderTransform = Translate(0);
        }, DispatcherPriority.Background);
    }

    private static Task FadeOutAsync(Border card)
    {
        card.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(160),
                Easing = new CubicEaseIn(),
            },
        };
        card.Opacity = 0;
        return Task.Delay(170);
    }
}