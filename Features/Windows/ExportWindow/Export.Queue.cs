namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

public enum ExportJobStatus
{
    Queued,
    Running,
    Done,
    Cancelled,
    Failed,
}

public sealed class ExportQueueItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public required ExportSettings Settings { get; init; }
    public ExportJobStatus Status { get; set; } = ExportJobStatus.Queued;
    public double Progress { get; set; }
    public string Message { get; set; } = "Queued";
    internal CancellationTokenSource? Cts { get; set; }
    internal Func<ExportSettings, Action<ExportProgress>, CancellationToken, Task<ExportResult>>? Runner { get; init; }
}

/// <summary>
/// Sequential background export queue so multiple render jobs can be queued and tracked without losing state.
/// </summary>
public sealed class ExportQueue : ISingleton<ExportQueue>
{
    public static ExportQueue Instance { get; } = new();

    private readonly object _gate = new();
    private readonly List<ExportQueueItem> _items = [];
    private bool _running;

    public event Action? Changed;

    public IReadOnlyList<ExportQueueItem> Items
    {
        get
        {
            lock (_gate)
                return [.. _items];
        }
    }

    public ExportQueueItem Enqueue(
        string name,
        ExportSettings settings,
        Func<ExportSettings, Action<ExportProgress>, CancellationToken, Task<ExportResult>>? runner = null)
    {
        var item = new ExportQueueItem
        {
            Name = name,
            Settings = settings,
            Runner = runner,
        };
        lock (_gate)
            _items.Add(item);

        NotifyChanged();
        EnsurePump();
        return item;
    }

    public bool Cancel(Guid id)
    {
        ExportQueueItem? target;
        lock (_gate)
            target = _items.Find(i => i.Id == id);

        if (target == null)
            return false;

        if (target.Status == ExportJobStatus.Queued)
        {
            target.Status = ExportJobStatus.Cancelled;
            target.Message = "Cancelled";
            NotifyChanged();
            return true;
        }

        if (target.Status == ExportJobStatus.Running)
        {
            target.Cts?.Cancel();
            return true;
        }
        return false;
    }

    public void ClearCompleted()
    {
        lock (_gate)
            _items.RemoveAll(i => i.Status is ExportJobStatus.Done or ExportJobStatus.Cancelled or ExportJobStatus.Failed);
        NotifyChanged();
    }

    private void EnsurePump()
    {
        lock (_gate)
        {
            if (_running)
                return;
            _running = true;
        }
        _ = PumpAsync();
    }

    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                ExportQueueItem? next;
                lock (_gate)
                    next = _items.Find(i => i.Status == ExportJobStatus.Queued);

                if (next == null)
                    break;

                var cts = new CancellationTokenSource();
                next.Cts = cts;
                next.Status = ExportJobStatus.Running;
                next.Message = "Rendering";
                NotifyChanged();

                try
                {
                    var runner = next.Runner ?? ExportJob.RunAsync;
                    ExportResult result = await runner(
                        next.Settings,
                        p =>
                        {
                            next.Progress = p.Fraction;
                            next.Message = string.IsNullOrEmpty(p.Phase) ? $"{p.Fraction * 100:0}%" : p.Phase;
                            NotifyChanged();
                        },
                        cts.Token);

                    next.Status = result.Outcome switch
                    {
                        ExportOutcome.Done => ExportJobStatus.Done,
                        ExportOutcome.Cancelled => ExportJobStatus.Cancelled,
                        _ => ExportJobStatus.Failed,
                    };
                    next.Progress = result.Outcome == ExportOutcome.Done ? 1.0 : next.Progress;
                    next.Message = result.Message;
                }
                catch (OperationCanceledException)
                {
                    next.Status = ExportJobStatus.Cancelled;
                    next.Message = "Cancelled";
                }
                catch (Exception ex)
                {
                    next.Status = ExportJobStatus.Failed;
                    next.Message = ex.Message;
                }
                finally
                {
                    next.Cts = null;
                    cts.Dispose();
                    NotifyChanged();
                }
            }
        }
        finally
        {
            lock (_gate)
                _running = false;
        }
    }

    private void NotifyChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            Changed?.Invoke();
        else
            Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }
}

/// <summary>Dockable panel displaying the <see cref="ExportQueue"/> jobs, progress, and controls.</summary>
public sealed class ExportQueuePanelControl : UserControl
{
    private readonly StackPanel _list = new() { Spacing = 6, Margin = new Thickness(8) };

    public ExportQueuePanelControl()
    {
        Background = ThemeColors.Neutral[0];

        var clearBtn = new Button
        {
            Content = "Clear Completed",
            Padding = new Thickness(10, 4),
            FontSize = 11.5,
            Background = ThemeColors.Neutral[3],
            Foreground = ThemeColors.Neutral[14],
        };
        clearBtn.Click += (_, _) => ExportQueue.Instance.ClearCompleted();

        var header = new DockPanel
        {
            Margin = new Thickness(8, 6),
            LastChildFill = true,
        };
        DockPanel.SetDock(clearBtn, Dock.Right);
        header.Children.Add(clearBtn);
        header.Children.Add(new TextBlock
        {
            Text = "Export Queue",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[15],
            VerticalAlignment = VerticalAlignment.Center,
        });

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(header, 0);
        var scroller = new ScrollViewer { Content = _list };
        Grid.SetRow(scroller, 1);
        root.Children.Add(header);
        root.Children.Add(scroller);
        Content = root;

        AttachedToVisualTree += (_, _) =>
        {
            ExportQueue.Instance.Changed += Refresh;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) => ExportQueue.Instance.Changed -= Refresh;
        Refresh();
    }

    private void Refresh()
    {
        _list.Children.Clear();
        IReadOnlyList<ExportQueueItem> items = ExportQueue.Instance.Items;
        if (items.Count == 0)
        {
            _list.Children.Add(new TextBlock
            {
                Text = "No queued exports. Use Export (Ctrl+E) to render.",
                Foreground = ThemeColors.Neutral[10],
                FontSize = 12,
                Margin = new Thickness(4, 12),
            });
            return;
        }

        foreach (ExportQueueItem item in items)
        {
            var bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 1,
                Value = item.Progress,
                Height = 4,
            };

            var row = new StackPanel { Spacing = 4 };
            var top = new DockPanel { LastChildFill = true };
            if (item.Status is ExportJobStatus.Queued or ExportJobStatus.Running)
            {
                var cancel = new Button
                {
                    Content = "Cancel",
                    FontSize = 11,
                    Padding = new Thickness(8, 2),
                    Background = ThemeColors.Neutral[4],
                    Foreground = ThemeColors.Neutral[14],
                };
                cancel.Click += (_, _) => ExportQueue.Instance.Cancel(item.Id);
                DockPanel.SetDock(cancel, Dock.Right);
                top.Children.Add(cancel);
            }
            top.Children.Add(new TextBlock
            {
                Text = $"{item.Name} ({Path.GetFileName(item.Settings.OutputPath)})",
                FontSize = 12,
                FontWeight = FontWeight.Medium,
                Foreground = ThemeColors.Neutral[15],
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(top);
            row.Children.Add(bar);
            row.Children.Add(new TextBlock
            {
                Text = $"{item.Status}: {item.Message}",
                FontSize = 11,
                Foreground = ThemeColors.Neutral[11],
            });

            _list.Children.Add(new Border
            {
                Background = ThemeColors.Neutral[2],
                BorderBrush = ThemeColors.Neutral[4],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8),
                Child = row,
            });
        }
    }
}
