namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The keyboard shortcuts window. Like the settings window it is non-modal with no OK / Cancel: every change is applied at once
/// (see <see cref="ShortcutRegistry"/>) and saved by <see cref="ShortcutStore"/>. One tab per panel that has shortcuts.
/// Click a key to change it, click "+" to give an action another key, click the x on a key to remove it.
/// </summary>
public sealed class ShortcutsWindow : ISingleton<ShortcutsWindow>
{
    public static ShortcutsWindow Instance { get; } = new();

    private ShortcutsView? _view;
    private int _lastScope; // the tab the window had when it was closed

    private ShortcutsWindow() { }

    public bool IsOpen => _view != null;

    /// <summary>Raised when the window opens or closes (the top bar button follows it to show whether the window is on).</summary>
    public event Action? OpenChanged;

    /// <summary>Opens the window, or brings the open one to the front. <paramref name="scopeId"/> (timeline / effects / viewer) picks the tab; null = the tab it had last.</summary>
    public void Show(string? scopeId = null)
    {
        if (_view != null)
        {
            if (scopeId != null)
                _view.Select(scopeId);
            _view.Window.Activate();
            return;
        }

        var view = new ShortcutsView(_lastScope);
        _view = view;
        if (scopeId != null)
            view.Select(scopeId);

        view.Window.Closed += (_, _) =>
        {
            _lastScope = view.ScopeIndex;
            view.Detach();
            if (ReferenceEquals(_view, view))
            {
                _view = null;
                OpenChanged?.Invoke();
            }
        };

        // Owned by the editor window: the editor's own shortcut handler leaves the keys of an owned window alone, which the key capture below relies on
        Window? owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner != null)
            view.Window.Show(owner);
        else
            view.Window.Show();
        OpenChanged?.Invoke();
    }

    public void Close() => _view?.Window.Close();

    /// <summary>Opens the window, or closes it when it is open (the top bar button and Ctrl+Shift+K).</summary>
    public void Toggle()
    {
        if (_view != null)
            Close();
        else
            Show();
    }
}

internal sealed class ShortcutsView
{
    private readonly IReadOnlyList<IShortcutScope> _scopes = ShortcutRegistry.Scopes;
    private readonly List<(Border Border, TextBlock Text, Control Icon)> _tabs = new();
    private readonly StackPanel _list = new() { Margin = new Thickness(20, 0, 20, 16) };
    private readonly TextBlock _status = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _pendingText = new() { FontSize = 11, Foreground = ThemeColors.Warning[8], TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _pendingBar = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), IsVisible = false };
    private readonly TextBox _search;
    private Control? _focusSink; // takes the keyboard focus away from the search box (a window or a panel is not focusable by itself)

    private int _scopeIndex;

    // A key is being captured: which action, and which of its keys is replaced (-1 = a new key is added)
    private string? _captureAction;
    private int _captureIndex;

    // The captured key is already used by another action: waiting for Replace / Cancel
    private KeyGesture? _pendingGesture;
    private ShortcutInfo? _pendingOwner;

    public ShortcutsView(int startScope)
    {
        _scopeIndex = Math.Clamp(startScope, 0, _scopes.Count - 1);

        _search = SparkyEdit.AssetPanel.PanelTextBox.Create("Search actions or keys", 26);
        _search.HorizontalAlignment = HorizontalAlignment.Stretch;
        _search.TextChanged += (_, _) => RebuildList();

        Window = BuildWindow();
        foreach (IShortcutScope scope in _scopes)
            scope.Changed += OnScopeChanged;

        Select(_scopeIndex);
    }

    public Window Window { get; }

    public int ScopeIndex => _scopeIndex;

    private IShortcutScope Scope => _scopes[_scopeIndex];

    public void Detach()
    {
        foreach (IShortcutScope scope in _scopes)
            scope.Changed -= OnScopeChanged;
    }

    public void Select(string scopeId)
    {
        for (int i = 0; i < _scopes.Count; i++)
        {
            if (_scopes[i].Id == scopeId)
            {
                Select(i);
                return;
            }
        }
    }

    private void Select(int index)
    {
        _scopeIndex = index;
        ClearCapture();
        SetStatus(null);

        for (int i = 0; i < _tabs.Count; i++)
        {
            bool on = i == index;
            _tabs[i].Border.Background = on ? ThemeColors.Cyan[8] : ThemeColors.Neutral[3];
            _tabs[i].Text.Foreground = on ? ThemeColors.OnAccent : ThemeColors.Neutral[13];
            SetTabIcon(i, on ? ThemeColors.OnAccent : ThemeColors.Neutral[11]);
        }

        RebuildList();
    }

    private void OnScopeChanged() => RebuildList();

    /// <summary>Recolours the stroke of a tab's icon (it is a Path inside a Viewbox and Canvas).</summary>
    private void SetTabIcon(int index, IBrush brush)
    {
        if (_tabs[index].Icon is Viewbox { Child: Canvas { Children.Count: > 0 } canvas } && canvas.Children[0] is Avalonia.Controls.Shapes.Path path)
            path.Stroke = brush;
    }

    // =====================================================================
    // Window
    // =====================================================================

    private Window BuildWindow()
    {
        // ---- Tabs: one per panel ----
        var tabStrip = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        for (int i = 0; i < _scopes.Count; i++)
        {
            int target = i;
            var text = new TextBlock
            {
                Text = _scopes[i].Title,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var tabContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center };
            Control tabIcon = ShortcutIcons.Icon(ShortcutIcons.ForScope(_scopes[i].Id), ThemeColors.Neutral[11], 15);
            tabContent.Children.Add(tabIcon);
            tabContent.Children.Add(text);
            var border = new Border
            {
                MinWidth = 110,
                Padding = new Thickness(14, 6),
                CornerRadius = new CornerRadius(i == 0 ? 4 : 0, i == _scopes.Count - 1 ? 4 : 0, i == _scopes.Count - 1 ? 4 : 0, i == 0 ? 4 : 0),
                BorderBrush = ThemeColors.Neutral[5],
                BorderThickness = new Thickness(1, 1, i == _scopes.Count - 1 ? 1 : 0, 1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = tabContent,
            };
            border.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed)
                    return;
                Select(target);
                e.Handled = true;
            };
            _tabs.Add((border, text, tabIcon));
            tabStrip.Children.Add(border);
        }

        var header = new StackPanel { Spacing = 10, Margin = new Thickness(20, 16, 20, 10) };
        header.Children.Add(tabStrip);
        var searchRow = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        _search.Width = double.NaN;
        _search.Padding = new Thickness(28, 0, 7, 0); // room for the magnifier
        var searchIcon = ShortcutIcons.Icon(ShortcutIcons.Search, ThemeColors.Neutral[9], 14);
        searchIcon.HorizontalAlignment = HorizontalAlignment.Left;
        searchIcon.Margin = new Thickness(9, 0, 0, 0);
        searchRow.Children.Add(_search);
        searchRow.Children.Add(searchIcon);

        // ---- Messages (status, conflict question) and the reset buttons ----
        Button replace = ShortcutIcons.MakeButton(ShortcutIcons.Check, "Replace", ShortcutButtonTone.Accent, 11, new Thickness(10, 4));
        Button cancel = ShortcutIcons.MakeButton(ShortcutIcons.Close, "Cancel", ShortcutButtonTone.Neutral, 11, new Thickness(10, 4));
        replace.Click += (_, _) => ApplyPending();
        cancel.Click += (_, _) => EndCapture();
        replace.Margin = new Thickness(10, 0, 0, 0);
        cancel.Margin = new Thickness(8, 0, 0, 0);
        var pendingIcon = ShortcutIcons.Icon(ShortcutIcons.Warning, ThemeColors.Warning[8], 15);
        pendingIcon.Margin = new Thickness(0, 0, 8, 0);
        var pendingLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { pendingIcon, _pendingText } };
        Grid.SetColumn(pendingLeft, 0);
        Grid.SetColumn(replace, 1);
        Grid.SetColumn(cancel, 2);
        _pendingBar.Children.Add(pendingLeft);
        _pendingBar.Children.Add(replace);
        _pendingBar.Children.Add(cancel);

        var messages = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        messages.Children.Add(_status);
        messages.Children.Add(_pendingBar);

        Button resetPanel = ShortcutIcons.MakeButton(ShortcutIcons.Reset, "Reset this tab");
        ToolTip.SetTip(resetPanel, "Put the keys of this tab back to the defaults");
        resetPanel.Click += (_, _) =>
        {
            EndCapture();
            Scope.ResetAll();
            SetStatus($"The {Scope.Title} shortcuts are back to the defaults.");
        };
        Button resetAll = ShortcutIcons.MakeButton(ShortcutIcons.ResetAll, "Reset all", ShortcutButtonTone.Danger);
        ToolTip.SetTip(resetAll, "Put the keys of ALL tabs back to the defaults");
        resetAll.Click += (_, _) =>
        {
            EndCapture();
            foreach (IShortcutScope scope in _scopes)
                scope.ResetAll();
            SetStatus("All shortcuts are back to the defaults.");
        };

        // The reset buttons sit next to the search box, at the top right
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center, Children = { resetPanel, resetAll } };
        var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(searchRow, 0);
        Grid.SetColumn(buttons, 1);
        buttons.Margin = new Thickness(16, 0, 0, 0); // a gap between the search box and the buttons
        topRow.Children.Add(searchRow);
        topRow.Children.Add(buttons);
        header.Children.Add(topRow);

        // No footer bar: the status line and the "key already used" question appear under the search row, only while there is something to say
        messages.Margin = new Thickness(0);
        void SyncMessages(object? _, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.IsVisibleProperty)
                messages.IsVisible = _status.IsVisible || _pendingBar.IsVisible;
        }
        _status.PropertyChanged += SyncMessages;
        _pendingBar.PropertyChanged += SyncMessages;
        messages.IsVisible = false;
        header.Children.Add(messages);

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(new ScrollViewer { Content = _list });
        root.Focusable = true;
        _focusSink = root;

        var window = new Window
        {
            Title = "Keyboard Shortcuts",
            Width = 780,
            Height = 680,
            MinWidth = 560,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[0],
            Content = root,
        };

        // Tunnel: while a key is being captured it must reach this handler before the focused control (the search box, a button) sees it
        window.AddHandler(InputElement.KeyDownEvent, OnCaptureKeyDown, RoutingStrategies.Tunnel);

        // A click anywhere but the search box leaves it (its focus ring goes away and typed keys stop landing in it)
        window.AddHandler(
            InputElement.PointerPressedEvent,
            (_, _) =>
            {
                if (!_search.IsPointerOver)
                    _focusSink?.Focus();
            },
            RoutingStrategies.Tunnel,
            handledEventsToo: true
        );
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.Close();
                e.Handled = true;
            }
        };
        return window;
    }

    // =====================================================================
    // The list
    // =====================================================================

    private void RebuildList()
    {
        _list.Children.Clear();
        IShortcutScope scope = Scope;
        string query = (_search.Text ?? string.Empty).Trim();

        string? lastCategory = null;
        int shown = 0;
        foreach (ShortcutInfo info in scope.Actions)
        {
            IReadOnlyList<KeyGesture> bindings = scope.Bindings(info.Name);
            if (query.Length > 0 && !Matches(info, bindings, query))
                continue;

            if (info.Category != lastCategory)
            {
                _list.Children.Add(CategoryHeader(info.Category, first: lastCategory == null));
                lastCategory = info.Category;
            }

            _list.Children.Add(BuildRow(scope, info, bindings));
            shown++;
        }

        if (shown == 0)
        {
            var none = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 16, 0, 0) };
            none.Children.Add(ShortcutIcons.Icon(ShortcutIcons.Search, ThemeColors.Neutral[9], 15));
            none.Children.Add(new TextBlock { Text = $"No action or key matches \"{query}\".", FontSize = 11, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center });
            _list.Children.Add(none);
        }
    }

    private static bool Matches(ShortcutInfo info, IReadOnlyList<KeyGesture> bindings, string query)
    {
        if (info.Label.Contains(query, StringComparison.OrdinalIgnoreCase) || info.Category.Contains(query, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (KeyGesture gesture in bindings)
        {
            if (ShortcutKeys.Display(gesture).Contains(query, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static Control CategoryHeader(string text, bool first)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(0, first ? 6 : 18, 0, 4) };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(ShortcutIcons.Icon(ShortcutIcons.ForCategory(text), ThemeColors.Cyan[8], 14));
        title.Children.Add(new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[11], VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(title);
        panel.Children.Add(new Border { Height = 1, Background = ThemeColors.Neutral[3] });
        return panel;
    }

    private Control BuildRow(IShortcutScope scope, ShortcutInfo info, IReadOnlyList<KeyGesture> bindings)
    {
        bool customized = scope.IsCustomized(info.Name);

        var label = new TextBlock
        {
            Text = info.Label,
            FontSize = 12,
            Foreground = customized ? ThemeColors.Cyan[9] : ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 14, 0),
        };

        var chips = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        bool capturingHere = _captureAction == info.Name;

        for (int i = 0; i < bindings.Count; i++)
            chips.Children.Add(KeyChip(info, bindings[i], i, capturing: capturingHere && _captureIndex == i));

        if (capturingHere && _captureIndex == -1)
        {
            chips.Children.Add(CaptureChip());
        }
        else
        {
            if (bindings.Count == 0 && !capturingHere)
            {
                chips.Children.Add(
                    new TextBlock
                    {
                        Text = "Unassigned",
                        FontSize = 11,
                        FontStyle = FontStyle.Italic,
                        Foreground = ThemeColors.Neutral[8],
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0),
                        Padding = new Thickness(0, 0, 4, 0), // the italic's last letter is not cut off
                    }
                );
            }
            chips.Children.Add(AddChip(info));
        }

        Button reset = ShortcutIcons.MakeButton(ShortcutIcons.Reset, "Reset", ShortcutButtonTone.Neutral, 10, new Thickness(8, 2));
        reset.Opacity = customized ? 1 : 0; // stays in the layout so the keys do not jump around when the first change is made
        reset.IsHitTestVisible = customized;
        reset.Focusable = customized;
        ToolTip.SetTip(reset, "Back to the default key(s) of this action");
        reset.Click += (_, _) => ResetAction(info);

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("260,*,Auto"), MinHeight = 30 };
        Grid.SetColumn(label, 0);
        Grid.SetColumn(chips, 1);
        Grid.SetColumn(reset, 2);
        row.Children.Add(label);
        row.Children.Add(chips);
        row.Children.Add(reset);
        return row;
    }

    private static readonly FontFamily KeyFont = new("Consolas, Cascadia Mono, monospace");

    /// <summary>One key of an action. Click = change this key, x = remove it.</summary>
    private Control KeyChip(ShortcutInfo info, KeyGesture gesture, int index, bool capturing)
    {
        if (capturing)
            return CaptureChip();

        var text = new TextBlock
        {
            Text = ShortcutKeys.Display(gesture),
            FontSize = 11,
            FontFamily = KeyFont,
            Foreground = ThemeColors.Neutral[14],
            VerticalAlignment = VerticalAlignment.Center,
        };
        var remove = new TextBlock
        {
            Text = "×",
            FontSize = 13,
            Foreground = ThemeColors.Neutral[9],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, -1, 0, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(remove, "Remove this key");

        var chip = new Border
        {
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[6],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 6, 3),
            Margin = new Thickness(0, 2, 6, 2),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { text, remove } },
        };
        ToolTip.SetTip(chip, "Click, then press the new key combination");

        chip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed)
                return;
            BeginCapture(info.Name, index);
            e.Handled = true;
        };
        remove.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(remove).Properties.IsLeftButtonPressed)
                return;
            RemoveKey(info, index);
            e.Handled = true; // not also a click on the chip
        };
        return chip;
    }

    private static Control CaptureChip() =>
        new Border
        {
            Background = ThemeColors.Cyan[8],
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 3),
            Margin = new Thickness(0, 2, 6, 2),
            Child = new TextBlock
            {
                Text = "Press a key…  (Esc cancels)",
                FontSize = 11,
                Foreground = ThemeColors.OnAccent,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

    private Control AddChip(ShortcutInfo info)
    {
        var chip = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(9, 2),
            Margin = new Thickness(0, 2, 6, 2),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new TextBlock { Text = "+", FontSize = 12, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center },
        };
        ToolTip.SetTip(chip, "Add another key for this action");
        chip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed)
                return;
            BeginCapture(info.Name, -1);
            e.Handled = true;
        };
        return chip;
    }

    // =====================================================================
    // Changing a key
    // =====================================================================

    private void BeginCapture(string action, int index)
    {
        _pendingGesture = null;
        _pendingOwner = null;
        _pendingBar.IsVisible = false;
        _captureAction = action;
        _captureIndex = index;
        SetStatus("Press the new key combination. Esc cancels.");

        // The search box must not take the key as text (the window's tunnel handler sees the key first anyway; this also moves the caret away)
        _focusSink?.Focus();
        RebuildList();
    }

    private void EndCapture()
    {
        ClearCapture();
        SetStatus(null);
        RebuildList();
    }

    private void ClearCapture()
    {
        _captureAction = null;
        _captureIndex = -1;
        _pendingGesture = null;
        _pendingOwner = null;
        _pendingBar.IsVisible = false;
    }

    private void OnCaptureKeyDown(object? sender, KeyEventArgs e)
    {
        if (_captureAction == null)
            return;

        e.Handled = true; // while capturing, no key does anything else (it is the new shortcut, not a command)

        if (_pendingGesture != null)
        {
            if (e.Key == Key.Enter)
                ApplyPending();
            else if (e.Key == Key.Escape)
                EndCapture();
            return;
        }

        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            EndCapture();
            return;
        }

        if (!ShortcutKeys.IsBindable(e.Key))
            return; // Ctrl / Shift / Alt on their own: wait for the key that goes with them

        TryAssign(ShortcutKeys.Make(e.Key, e.KeyModifiers));
    }

    private static bool Same(KeyGesture a, KeyGesture b) => a.Key == b.Key && a.KeyModifiers == b.KeyModifiers;

    private void TryAssign(KeyGesture gesture)
    {
        string action = _captureAction!;
        IShortcutScope scope = Scope;
        string shown = ShortcutKeys.Display(gesture);

        if (ShortcutReserved.Reason(gesture) is { } reserved)
        {
            SetStatus($"{shown} is used by the app ({reserved}) and can't be a shortcut. Press another key combination.", warning: true);
            return;
        }

        IReadOnlyList<KeyGesture> current = scope.Bindings(action);
        for (int i = 0; i < current.Count; i++)
        {
            if (!Same(current[i], gesture))
                continue;

            if (i == _captureIndex)
                EndCapture(); // the same key again: nothing changes
            else
                SetStatus($"This action already has {shown}. Press another key combination.", warning: true);
            return;
        }

        if (scope.FindOwner(gesture, action) is { } owner)
        {
            _pendingGesture = gesture;
            _pendingOwner = owner;
            _pendingText.Text = $"{shown} is already used by \"{owner.Label}\". Move it here?  (Enter = Replace, Esc = Cancel)";
            _pendingBar.IsVisible = true;
            SetStatus(null);
            return;
        }

        Commit(gesture);
    }

    private void ApplyPending()
    {
        if (_pendingGesture != null)
            Commit(_pendingGesture);
    }

    private void Commit(KeyGesture gesture)
    {
        string action = _captureAction!;
        int index = _captureIndex;
        string? takenFrom = _pendingOwner?.Label;
        IShortcutScope scope = Scope;

        var keys = scope.Bindings(action).ToList();
        if (index >= 0 && index < keys.Count)
            keys[index] = gesture;
        else
            keys.Add(gesture);

        ClearCapture();
        scope.SetBindings(action, keys); // raises Changed, which redraws the list
        SetStatus(takenFrom != null ? $"{ShortcutKeys.Display(gesture)} now belongs to this action; \"{takenFrom}\" lost it." : null);
    }

    private void RemoveKey(ShortcutInfo info, int index)
    {
        ClearCapture();
        var keys = Scope.Bindings(info.Name).ToList();
        if (index < 0 || index >= keys.Count)
            return;

        keys.RemoveAt(index);
        Scope.SetBindings(info.Name, keys);
        SetStatus(keys.Count == 0 ? $"\"{info.Label}\" has no key now." : null);
    }

    private void ResetAction(ShortcutInfo info)
    {
        ClearCapture();
        IShortcutScope scope = Scope;

        // Going back to the default keys takes them from whichever action was given them since
        var tookFrom = new List<string>();
        foreach (KeyGesture gesture in scope.DefaultBindings(info.Name))
        {
            if (scope.FindOwner(gesture, info.Name) is { } owner && !tookFrom.Contains(owner.Label))
                tookFrom.Add(owner.Label);
        }

        scope.Reset(info.Name);
        SetStatus(tookFrom.Count > 0 ? $"Default key(s) taken back from \"{string.Join("\", \"", tookFrom)}\"." : null);
    }

    private void SetStatus(string? text, bool warning = false)
    {
        _status.Text = text ?? string.Empty;
        _status.IsVisible = !string.IsNullOrEmpty(text);
        _status.Foreground = warning ? ThemeColors.Warning[8] : ThemeColors.Neutral[11];
    }
}
