namespace SparkyEdit;

using Avalonia.Threading;
using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.Diagnostics;

/// <summary>
/// Application-wide log. Thread-safe: call <see cref="Log"/> from anywhere (UI thread, playback, decoder, audio...).
/// Entries are always kept (up to <see cref="LogStore.MaxEntries"/>), even while the logger window is closed,
/// so opening the window later shows the whole history.
/// </summary>
public static class SparkyLogger
{
    /// <summary>The group used when none (or an empty one) is given.</summary>
    public const string DefaultGroup = "General";

    public static void Log(string message, string? title = null, string? group = null)
    {
        LogStore.Instance.Add(message, title, group);
        Debug.WriteLine(title is { Length: > 0 }
            ? $"[{(string.IsNullOrWhiteSpace(group) ? DefaultGroup : group)}] {title}: {message}"
            : $"[{(string.IsNullOrWhiteSpace(group) ? DefaultGroup : group)}] {message}");
    }

    public static void Clear() => LogStore.Instance.Clear();

    public static void ShowWindow() => Dispatcher.UIThread.Post(() => LoggerWindow.Instance.Show());

    public static void ToggleWindow() => Dispatcher.UIThread.Post(() => LoggerWindow.Instance.Toggle());

    public static void CloseWindow() => Dispatcher.UIThread.Post(() => LoggerWindow.Instance.Close());
}

public sealed class LogEntry
{
    public long Id { get; }
    public DateTime Time { get; }
    public int ThreadId { get; }
    public string Message { get; }
    public string? Title { get; }
    public string Group { get; }
    public string TimeText { get; }

    internal LogEntry(long id, string message, string? title, string group)
    {
        Id = id;
        Time = DateTime.Now;
        ThreadId = Environment.CurrentManagedThreadId;
        Message = message;
        Title = title;
        Group = group;
        TimeText = Time.ToString("HH:mm:ss.fff");
    }
}

/// <summary>Thread-safe ring-ish buffer. The window polls it (see <see cref="Poll"/>), so logging never touches the UI thread.</summary>
public sealed class LogStore
{
    public static LogStore Instance { get; } = new();

    public const int MaxEntries = 20_000;
    private const int TrimBatch = 2_000;

    private readonly object _lock = new();
    private readonly List<LogEntry> _entries = new();
    private long _nextId = 1;
    private int _generation;
    private long _version;

    private LogStore() { }

    /// <summary>Changes on every Add / Clear: a cheap "anything new?" check for the window's timer.</summary>
    public long Version => System.Threading.Volatile.Read(ref _version);

    internal void Add(string message, string? title, string? group)
    {
        string g = string.IsNullOrWhiteSpace(group) ? SparkyLogger.DefaultGroup : group.Trim();
        string? t = string.IsNullOrWhiteSpace(title) ? null : title.Trim();

        lock (_lock)
        {
            _entries.Add(new LogEntry(_nextId++, message ?? string.Empty, t, g));

            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveRange(0, _entries.Count - (MaxEntries - TrimBatch));
                _generation++; // the window reloads instead of patching its copy
            }

            _version++;
        }
    }

    internal void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _generation++;
            _version++;
        }
    }

    /// <summary>
    /// Returns what the window does not have yet. When the store was cleared / trimmed since <paramref name="knownGeneration"/>,
    /// <paramref name="reset"/> is true and the result is the complete content.
    /// </summary>
    internal List<LogEntry> Poll(int knownGeneration, long afterId, out int generation, out bool reset, out long version)
    {
        lock (_lock)
        {
            generation = _generation;
            version = _version;
            reset = generation != knownGeneration;

            if (reset)
                return new List<LogEntry>(_entries);

            var result = new List<LogEntry>();
            for (int i = _entries.Count - 1; i >= 0 && _entries[i].Id > afterId; i--)
                result.Add(_entries[i]);
            result.Reverse();
            return result;
        }
    }
}
