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

    private static readonly object FileLock = new();
    private static string? s_crashLogPath;

    /// <summary>Where the ShadowProxy group is also written, line by line, so the last line survives a native crash (the logger window dies with the process).</summary>
    public static string CrashLogPath => s_crashLogPath ??= System.IO.Path.Combine(AppContext.BaseDirectory, "ShadowProxy.log");

    private static void WriteCrashSafe(string line)
    {
        try
        {
            lock (FileLock)
                System.IO.File.AppendAllText(CrashLogPath, line + Environment.NewLine); // opened and closed per line: flushed to disk at once
        }
        catch
        {
            // a log file must never break the app
        }
    }

    public static void Log(string message, string? title = null, string? group = null)
    {
        if (string.Equals(group, "ShadowProxy", StringComparison.OrdinalIgnoreCase))
            WriteCrashSafe($"{DateTime.Now:HH:mm:ss.fff} [T{Environment.CurrentManagedThreadId}] {(string.IsNullOrWhiteSpace(title) ? "" : title + ": ")}{message}");
        LogStore.Instance.Add(message, title, group);
        Debug.WriteLine(title is { Length: > 0 }
            ? $"[{(string.IsNullOrWhiteSpace(group) ? DefaultGroup : group)}] {title}: {message}"
            : $"[{(string.IsNullOrWhiteSpace(group) ? DefaultGroup : group)}] {message}");
        try
        {
            CrashReportService.Instance.ObserveLogEntry(message, title, group);
        }
        catch
        {
            // Logging must never throw.
        }
    }

    public static void LogError(string message, Exception? ex = null, string? title = null, string? group = null)
    {
        string full = ex == null ? message : $"{message}: {ex.Message}";
        Log(full, title, group);
        try
        {
            if (ex != null)
            {
                CrashReportService.Instance.ReportNonFatalException(ex, "logged_error");
            }
            else
            {
                string cleanGroup = string.IsNullOrWhiteSpace(group) ? DefaultGroup : group.Trim();
                string combined = string.IsNullOrWhiteSpace(title) ? message : $"{title}: {message}";
                CrashReportService.Instance.ReportDiagnosticError("logged_error", $"Log.{cleanGroup}", combined);
            }
        }
        catch
        {
            // Logging must never throw.
        }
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

    /// <summary>
    /// The entries also have a SIZE limit (characters of all messages). The performance reports are tens of KB each: 20 000 of them kept alive was hundreds of MB of strings that every
    /// gen 2 collection had to walk (and that fragmented the heap). Past the limit the oldest entries go, whatever their number.
    /// </summary>
    private const long MaxChars = 4_000_000;
    private long _chars;

    private readonly object _lock = new();
    private readonly List<LogEntry> _entries = new();
    private long _nextId = 1;
    private int _generation;
    private long _version;

    private LogStore() { }

    /// <summary>Entries held right now (diagnostics).</summary>
    public int Count { get { lock (_lock) return _entries.Count; } }

    /// <summary>Changes on every Add / Clear: a cheap "anything new?" check for the window's timer.</summary>
    public long Version => System.Threading.Volatile.Read(ref _version);

    internal void Add(string message, string? title, string? group)
    {
        string g = string.IsNullOrWhiteSpace(group) ? SparkyLogger.DefaultGroup : group.Trim();
        string? t = string.IsNullOrWhiteSpace(title) ? null : title.Trim();

        lock (_lock)
        {
            var entry = new LogEntry(_nextId++, message ?? string.Empty, t, g);
            _entries.Add(entry);
            _chars += entry.Message.Length;

            if (_entries.Count > MaxEntries || _chars > MaxChars)
            {
                int keep = Math.Min(_entries.Count, MaxEntries - TrimBatch);
                // drop the oldest until the entries are few enough AND small enough (a quarter below the limit, so it does not trim again at once)
                long chars = 0;
                int start = _entries.Count;
                while (start > 0 && _entries.Count - (start - 1) <= keep && chars + _entries[start - 1].Message.Length <= MaxChars * 3 / 4)
                {
                    start--;
                    chars += _entries[start].Message.Length;
                }
                if (start == _entries.Count) // the newest entry alone is over the limit: it stays
                {
                    start--;
                    chars = _entries[start].Message.Length;
                }
                _entries.RemoveRange(0, start);
                _chars = chars;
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
            _chars = 0;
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

    /// <summary>Returns up to <paramref name="maxCount"/> most recent entries without mutating the store.</summary>
    internal List<LogEntry> GetRecent(int maxCount)
    {
        if (maxCount <= 0)
            return [];

        lock (_lock)
        {
            int count = Math.Min(maxCount, _entries.Count);
            int start = _entries.Count - count;
            var result = new List<LogEntry>(count);
            for (int i = start; i < _entries.Count; i++)
                result.Add(_entries[i]);
            return result;
        }
    }
}
