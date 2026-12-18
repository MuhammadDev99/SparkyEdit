namespace SparkyEdit.Features;

using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The recent projects list, saved as JSON in <c>%AppData%/SparkyEdit/recent.json</c> (next to settings.json, same way of writing:
/// debounced, temp file + move, flushed on exit). It is bookkeeping only: it never reads a project file and never deletes anything.
/// <see cref="Start"/> hooks <see cref="ProjectContext"/>, so every project that becomes current (open, new, save as) is remembered.
/// </summary>
public sealed class RecentProjectsStore : IRecentProjectsOperations, ISingleton<RecentProjectsStore>
{
    public static RecentProjectsStore Instance { get; } = new();

    private const int SaveDelayMs = 400;
    private const int FileVersion = 1;

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SparkyEdit", "recent.json");

    private static readonly JsonSerializerSettings Json = new()
    {
        Formatting = Formatting.Indented,
        Converters = { new StringEnumConverter() },
    };

    /// <summary>The file as it is on disk.</summary>
    private sealed class RecentFile
    {
        public int Version { get; set; } = FileVersion;
        public FrameRate LastFrameRate { get; set; } = FrameRate.Fps30;
        public List<RecentProject> Items { get; set; } = [];
    }

    private readonly object _saveLock = new();
    private volatile IReadOnlyList<RecentProject> _items = [];
    private FrameRate _lastFrameRate = FrameRate.Fps30;
    private CancellationTokenSource? _pendingSave;
    private volatile bool _dirty;
    private bool _unreadable; // the file exists but could not be understood: it is kept as recent.json.bak before it is overwritten
    private bool _started;
    private string? _lastContextPath;

    private RecentProjectsStore() { }

    public IReadOnlyList<RecentProject> Items => _items;

    public event Action? Changed;

    public FrameRate LastFrameRate
    {
        get => _lastFrameRate;
        set
        {
            if (_lastFrameRate == value)
                return;

            _lastFrameRate = value;
            _dirty = true;
            ScheduleSave();
        }
    }

    // =========================================================================
    // HOOK: every project that becomes current is remembered
    // =========================================================================

    /// <summary>Call once on the UI thread, before the first project is opened. Safe to call again.</summary>
    public void Start()
    {
        if (_started)
            return;

        _started = true;
        ProjectContext.Instance.Changed += OnProjectContextChanged;
    }

    private void OnProjectContextChanged()
    {
        string? path = ProjectContext.Instance.Path;
        if (path == null)
        {
            _lastContextPath = null; // a new unsaved project: opening the previous one again must count again
            return;
        }

        if (string.Equals(path, _lastContextPath, StringComparison.OrdinalIgnoreCase))
            return; // only the name changed

        _lastContextPath = path;
        Touch(path);
    }

    // =========================================================================
    // LIST
    // =========================================================================

    public void Touch(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string full = NormalizePath(path);
        RecentProject? existing = _items.FirstOrDefault(i => Same(i.Path, full));
        var entry = new RecentProject
        {
            Path = full,
            Name = System.IO.Path.GetFileNameWithoutExtension(full),
            LastOpenedUtc = DateTime.UtcNow.ToString("O"),
            IsPinned = existing?.IsPinned ?? false,
        };

        Commit(_items.Where(i => !Same(i.Path, full)).Append(entry));
    }

    /// <summary>The project file was renamed / moved: the entry follows it (keeps its pin and last-opened time). No entry for the old path = nothing to do.</summary>
    public void Replace(string oldPath, string newPath)
    {
        string oldFull = NormalizePath(oldPath);
        string newFull = NormalizePath(newPath);
        RecentProject? existing = _items.FirstOrDefault(i => Same(i.Path, oldFull));
        if (existing == null)
            return;

        RecentProject moved = existing with { Path = newFull, Name = System.IO.Path.GetFileNameWithoutExtension(newFull) };
        Commit(_items.Where(i => !Same(i.Path, oldFull) && !Same(i.Path, newFull)).Append(moved));
    }

    public void Remove(string path)
    {
        string full = NormalizePath(path);
        if (_items.All(i => !Same(i.Path, full)))
            return;

        Commit(_items.Where(i => !Same(i.Path, full)));
    }

    public void SetPinned(string path, bool pinned)
    {
        string full = NormalizePath(path);
        if (_items.All(i => !Same(i.Path, full) || i.IsPinned == pinned))
            return;

        Commit(_items.Select(i => Same(i.Path, full) ? i with { IsPinned = pinned } : i));
    }

    private void Commit(IEnumerable<RecentProject> next)
    {
        _items = Arrange(next);
        _dirty = true;
        Changed?.Invoke();
        ScheduleSave();
    }

    /// <summary>Pinned first, then newest first. Unpinned entries beyond <see cref="RecentLimits.Max"/> are dropped (oldest first).</summary>
    private static IReadOnlyList<RecentProject> Arrange(IEnumerable<RecentProject> items)
    {
        List<RecentProject> ordered = items
            .OrderByDescending(i => i.IsPinned)
            .ThenByDescending(i => i.LastOpenedUtc, StringComparer.Ordinal)
            .ToList();

        var result = new List<RecentProject>(ordered.Count);
        int unpinned = 0;
        foreach (RecentProject item in ordered)
        {
            if (!item.IsPinned && ++unpinned > RecentLimits.Max)
                continue;
            result.Add(item);
        }
        return result;
    }

    /// <summary>The full path, so the same file reached two ways is one entry. A path that cannot be resolved is returned as it is.</summary>
    internal static string NormalizePath(string path)
    {
        try
        {
            return System.IO.Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // =========================================================================
    // FILE
    // =========================================================================

    public async Task LoadAsync()
    {
        try
        {
            if (!File.Exists(FilePath))
                return;

            string text = await File.ReadAllTextAsync(FilePath); // resumes on the caller's (UI) thread, so Changed fires there
            RecentFile? file = JsonConvert.DeserializeObject<RecentFile>(text, Json);
            if (file == null || file.Version > FileVersion)
            {
                _unreadable = true;
                return;
            }

            _lastFrameRate = Enum.IsDefined(file.LastFrameRate) ? file.LastFrameRate : FrameRate.Fps30;
            _items = Arrange(
                file.Items
                    .Where(i => i != null && !string.IsNullOrWhiteSpace(i.Path))
                    .Select(i => i with { Path = NormalizePath(i.Path) })
                    .DistinctBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
            );
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            // Unreadable / hand-edited-wrong file: start with an empty list, not an error for the user.
            _unreadable = true;
            Debug.WriteLine($"[Recent] Could not load '{FilePath}': {ex.Message}");
        }
    }

    /// <summary>Writes right now, blocking, but only when something changed. Used when the app closes.</summary>
    public void Flush()
    {
        lock (_saveLock)
        {
            _pendingSave?.Cancel();
            _pendingSave = null;
        }

        if (_dirty)
            WriteFile();
    }

    private void ScheduleSave()
    {
        CancellationTokenSource cts = new();
        lock (_saveLock)
        {
            _pendingSave?.Cancel();
            _pendingSave = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SaveDelayMs, cts.Token).ConfigureAwait(false);
                WriteFile();
            }
            catch (OperationCanceledException) { }
        });
    }

    private void WriteFile()
    {
        _dirty = false; // a change made while writing sets it again
        try
        {
            var snapshot = new RecentFile { LastFrameRate = _lastFrameRate, Items = _items.ToList() };
            string json = JsonConvert.SerializeObject(snapshot, Json);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);

            lock (_saveLock)
            {
                if (_unreadable && File.Exists(FilePath))
                {
                    File.Copy(FilePath, FilePath + ".bak", overwrite: true); // do not silently lose a file we could not read
                    _unreadable = false;
                }

                // Write to a temp file first so a crash mid-write never leaves a half-written file.
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, FilePath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _dirty = true;
            Debug.WriteLine($"[Recent] Could not save '{FilePath}': {ex.Message}");
        }
    }
}
