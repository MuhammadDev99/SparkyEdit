namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;

/// <summary>
/// The log viewer: a non-modal window that lives next to the editor. Group drop-down, search box, clear button, auto-scroll.
/// Closing it only hides the view - entries stay in <see cref="LogStore"/>.
/// </summary>
public sealed class LoggerWindow : ISingleton<LoggerWindow>
{
    public static LoggerWindow Instance { get; } = new();

    private LoggerWindowView? _window;

    private LoggerWindow() { }

    public bool IsOpen => _window != null;

    public void Show()
    {
        if (_window != null)
        {
            _window.Activate();
            return;
        }

        var window = new LoggerWindowView();
        _window = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
                _window = null;
        };

        // Owned by the editor window (closes with it, stays above it) - but only once that window is actually on screen.
        Window? owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is { IsVisible: true })
            window.Show(owner);
        else
            window.Show();
    }

    public void Close() => _window?.Close();

    public void Toggle()
    {
        if (_window != null) Close();
        else Show();
    }
}

internal sealed class LoggerWindowView : Window
{
    private const string AllGroups = "All groups";
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, monospace");

    private readonly ListBox _list;
    private readonly ComboBox _groupBox;
    private readonly TextBox _search;
    private readonly CheckBox _autoScroll;
    private readonly TextBlock _status;
    private readonly Button _copyButton;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _searchDebounce;

    private List<LogEntry> _all = new();
    private ObservableCollection<LogEntry> _visible = new();
    private readonly HashSet<string> _groupSet = new(StringComparer.Ordinal);
    private List<string> _groupNames = new();   // what the drop-down shows after "All groups"

    private string? _filterGroup;               // null = all groups
    private string _query = string.Empty;
    private bool _suppressGroupEvent;
    private bool _groupsDirty;

    private bool _sawOtherWindow;
    private int _noOtherWindowTicks;

    private int _generation = -1;               // -1: the first poll loads everything
    private long _lastId;
    private long _version = -1;

    public LoggerWindowView()
    {
        Title = "SparkyEdit - Log";
        Width = 920;
        Height = 540;
        MinWidth = 520;
        MinHeight = 240;
        ShowActivated = false; // it opens before everything else: the startup window / editor should keep the focus
        Background = ThemeColors.Neutral[1];

        // ---------- toolbar ----------
        _groupBox = new ComboBox
        {
            Width = 190,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeColors.Neutral[14],
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
        };
        // The Fluent template swaps these in on hover / focus / press; keep them subdued
        foreach (string state in new[] { "", "PointerOver", "Pressed", "Focused", "FocusedPressed" })
        {
            _groupBox.Resources["ComboBoxBackground" + state] = ThemeColors.Neutral[3];
            _groupBox.Resources["ComboBoxBorderBrush" + state] = state switch
            {
                "" => ThemeColors.Neutral[5],
                "PointerOver" => ThemeColors.Neutral[7],
                _ => ThemeColors.Primary[8],
            };
        }
        _groupBox.SelectionChanged += (_, _) => OnGroupChanged();
        _groupBox.DropDownClosed += (_, _) =>
        {
            if (_groupsDirty)
                RebuildGroupBox();
        };
        ToolTip.SetTip(_groupBox, "Show one group, or everything");

        _search = new TextBox
        {
            PlaceholderText = "Search message, title or group...",
            Foreground = ThemeColors.Neutral[14],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
        };
        _search.Resources["TextControlBackgroundPointerOver"] = ThemeColors.Neutral[3];
        _search.Resources["TextControlBackgroundFocused"] = ThemeColors.Neutral[3];
        _search.Resources["TextControlBorderBrushPointerOver"] = ThemeColors.Neutral[7];
        _search.Resources["TextControlBorderBrushFocused"] = ThemeColors.Primary[8];
        _search.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                _searchDebounce?.Stop();
                _searchDebounce?.Start();
            }
        };

        _autoScroll = new CheckBox
        {
            Content = "Auto-scroll",
            IsChecked = true,
            Foreground = ThemeColors.Neutral[12],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        _autoScroll.IsCheckedChanged += (_, _) =>
        {
            if (_autoScroll.IsChecked == true)
                ScrollToEnd();
        };

        var clearButton = new Button
        {
            Content = "Clear",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(14, 5),
        };
        ToolTip.SetTip(clearButton, "Remove every log entry (all groups)");
        clearButton.Click += (_, _) =>
        {
            _filterGroup = null;
            LogStore.Instance.Clear();
            Poll();
        };

        _copyButton = new Button
        {
            Content = "Copy",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(14, 5),
        };
        ToolTip.SetTip(_copyButton, "Copy the logs currently shown (respects group and search filters)");
        _copyButton.Click += async (_, _) => await CopyLogsAsync();

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"),
            Margin = new Thickness(10, 8),
        };
        Grid.SetColumn(_groupBox, 0);
        Grid.SetColumn(_search, 1);
        Grid.SetColumn(_autoScroll, 2);
        Grid.SetColumn(_copyButton, 3);
        Grid.SetColumn(clearButton, 4);
        toolbar.Children.Add(_groupBox);
        toolbar.Children.Add(_search);
        toolbar.Children.Add(_autoScroll);
        toolbar.Children.Add(_copyButton);
        toolbar.Children.Add(clearButton);

        var toolbarBorder = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = toolbar,
        };

        // ---------- list ----------
        _list = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            ItemsSource = _visible,
            ItemTemplate = new FuncDataTemplate<LogEntry>((entry, _) => entry == null ? null : BuildRow(entry), supportsRecycling: false),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.Styles.Add(new Style(s => s.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(PaddingProperty, new Thickness(0)),
                new Setter(MinHeightProperty, 0.0),
            },
        });

        // ---------- status bar ----------
        _status = new TextBlock
        {
            Foreground = ThemeColors.Neutral[10],
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 5),
        };
        var statusBorder = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = _status,
        };

        // ---------- layout ----------
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(toolbarBorder, 0);
        Grid.SetRow(_list, 1);
        Grid.SetRow(statusBorder, 2);
        root.Children.Add(toolbarBorder);
        root.Children.Add(_list);
        root.Children.Add(statusBorder);
        Content = root;

        // ---------- timers ----------
        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            _query = (_search.Text ?? string.Empty).Trim();
            RebuildVisible();
        };

        // Logging threads only append to the store; the window pulls what is new a few times a second.
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _pollTimer.Tick += (_, _) =>
        {
            Poll();
            CloseWhenAppIsGone();
        };

        Opened += (_, _) =>
        {
            Poll();
            _pollTimer.Start();
        };
        Closed += (_, _) =>
        {
            _pollTimer.Stop();
            _searchDebounce.Stop();
        };

        RebuildGroupBox();
        UpdateStatus();
    }

    /// <summary>
    /// The log window opens before the startup window / editor, so it is not owned by them. Once the other windows have
    /// come and gone, close it too: the app ends when its last window closes.
    /// </summary>
    private void CloseWhenAppIsGone()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        if (desktop.Windows.Any(w => w is not LoggerWindowView))
        {
            _sawOtherWindow = true;
            _noOtherWindowTicks = 0;
        }
        else if (_sawOtherWindow && ++_noOtherWindowTicks >= 5)
        {
            Close();
        }
    }

    // =====================================================================
    // Data flow
    // =====================================================================

    private void Poll()
    {
        LogStore store = LogStore.Instance;
        if (store.Version == _version)
            return;

        List<LogEntry> batch = store.Poll(_generation, _lastId, out int generation, out bool reset, out long version);
        _generation = generation;
        _version = version;

        if (reset)
        {
            _all = batch;
            _lastId = batch.Count > 0 ? batch[^1].Id : 0;

            _groupSet.Clear();
            foreach (LogEntry e in _all)
                _groupSet.Add(e.Group);
            if (_filterGroup != null)
                _groupSet.Add(_filterGroup);

            _groupsDirty = true;
            RebuildGroupBox();
            RebuildVisible();
            return;
        }

        if (batch.Count == 0)
            return;

        _all.AddRange(batch);
        _lastId = batch[^1].Id;

        bool newGroup = false;
        foreach (LogEntry e in batch)
            newGroup |= _groupSet.Add(e.Group);

        if (batch.Count > 200)
        {
            // A burst: one reset is far cheaper than hundreds of collection-changed notifications
            RebuildVisible();
        }
        else
        {
            foreach (LogEntry e in batch)
                if (Matches(e))
                    _visible.Add(e);
            UpdateStatus();
            ScrollToEnd();
        }

        if (newGroup)
        {
            _groupsDirty = true;
            RebuildGroupBox();
        }
    }

    private bool Matches(LogEntry e)
    {
        if (_filterGroup != null && !string.Equals(e.Group, _filterGroup, StringComparison.Ordinal))
            return false;

        if (_query.Length == 0)
            return true;

        return e.Message.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || (e.Title?.Contains(_query, StringComparison.OrdinalIgnoreCase) ?? false)
            || e.Group.Contains(_query, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildVisible()
    {
        _visible = new ObservableCollection<LogEntry>(_all.Where(Matches));
        _list.ItemsSource = _visible;
        UpdateStatus();
        ScrollToEnd();
    }

    private void RebuildGroupBox()
    {
        // Replacing the items closes an open drop-down: wait until the user is done with it
        if (_groupBox.IsDropDownOpen)
        {
            _groupsDirty = true;
            return;
        }
        _groupsDirty = false;

        _groupNames = _groupSet.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList();
        var items = new List<string>(_groupNames.Count + 1) { AllGroups };
        items.AddRange(_groupNames);

        _suppressGroupEvent = true;
        try
        {
            _groupBox.ItemsSource = items;
            int index = _filterGroup == null ? 0 : _groupNames.IndexOf(_filterGroup) + 1;
            _groupBox.SelectedIndex = Math.Max(index, 0);
        }
        finally
        {
            _suppressGroupEvent = false;
        }
    }

    private void OnGroupChanged()
    {
        if (_suppressGroupEvent)
            return;

        int index = _groupBox.SelectedIndex;
        _filterGroup = index <= 0 || index > _groupNames.Count ? null : _groupNames[index - 1];
        RebuildVisible();
    }

    private async System.Threading.Tasks.Task CopyLogsAsync()
    {
        if (Clipboard == null || _visible.Count == 0)
            return;

        var sb = new StringBuilder();
        foreach (LogEntry e in _visible)
        {
            sb.Append(e.TimeText).Append(" [").Append(e.Group).Append(']');
            if (e.Title != null)
                sb.Append(' ').Append(e.Title);
            sb.AppendLine();
            if (e.Message.Length > 0)
                sb.AppendLine(e.Message);
            sb.AppendLine();
        }

        try
        {
            await Clipboard.SetTextAsync(sb.ToString().TrimEnd());
        }
        catch
        {
            return;
        }

        _copyButton.Content = "Copied!";
        await System.Threading.Tasks.Task.Delay(1200);
        _copyButton.Content = "Copy";
    }

    private void ScrollToEnd()
    {
        if (_autoScroll.IsChecked != true || _visible.Count == 0)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_visible.Count > 0)
                _list.ScrollIntoView(_visible.Count - 1);
        }, DispatcherPriority.Background);
    }

    private void UpdateStatus()
    {
        bool filtered = _filterGroup != null || _query.Length > 0;
        _status.Text = filtered
            ? $"{_visible.Count:N0} of {_all.Count:N0} entries"
            : $"{_all.Count:N0} entries";
    }

    // =====================================================================
    // Row view
    // =====================================================================

    /// <summary>A stable colour per group name (string.GetHashCode is randomised per run, so it would change every launch).</summary>
    private static ColorRamp GroupRamp(string group)
    {
        if (group == SparkyLogger.DefaultGroup)
            return ThemeColors.Primary;

        uint hash = 2166136261;
        foreach (char c in group)
            hash = (hash ^ c) * 16777619;

        return ThemeColors.GetLabelRamp((LabelColor)(hash % 16));
    }

    private static Control BuildRow(LogEntry e)
    {
        ColorRamp ramp = GroupRamp(e.Group);

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        header.Children.Add(new TextBlock
        {
            Text = e.TimeText,
            FontFamily = Mono,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
            VerticalAlignment = VerticalAlignment.Center,
        });

        header.Children.Add(new Border
        {
            Background = ramp[3],
            BorderBrush = ramp[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = e.Group,
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ramp[12],
            },
        });

        if (e.Title != null)
        {
            header.Children.Add(new TextBlock
            {
                Text = e.Title,
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeColors.Neutral[15],
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        var body = new StackPanel { Margin = new Thickness(10, 6, 10, 7), Spacing = 3 };
        body.Children.Add(header);

        if (e.Message.Length > 0)
        {
            body.Children.Add(new SelectableTextBlock
            {
                Text = e.Message,
                FontFamily = Mono,
                FontSize = 12,
                Foreground = ThemeColors.Neutral[13],
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3,*") };
        var accent = new Border { Background = ramp[8] };
        Grid.SetColumn(accent, 0);
        Grid.SetColumn(body, 1);
        grid.Children.Add(accent);
        grid.Children.Add(body);

        return new Border
        {
            BorderBrush = ThemeColors.Neutral[3],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid,
        };
    }
}
