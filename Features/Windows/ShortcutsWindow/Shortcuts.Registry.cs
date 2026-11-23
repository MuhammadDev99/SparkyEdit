namespace SparkyEdit.Features;

using Avalonia.Input;
using Newtonsoft.Json;
using SparkyEdit.EffectControlsPanel;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>One action a shortcut can trigger, as the shortcuts window lists it.</summary>
public sealed record ShortcutInfo(string Name, string Label, string Category);

/// <summary>One row of a panel's default key table: the action, where it is listed, and its default keys (the FIRST key is the one shown as a hint in menus and tooltips).</summary>
public sealed class ShortcutDef<TAction>
    where TAction : struct, Enum
{
    public ShortcutDef(TAction action, string category, string label, KeyGesture[] keys)
    {
        Action = action;
        Category = category;
        Label = label;
        Keys = keys;
    }

    public TAction Action { get; }
    public string Category { get; }
    public string Label { get; }
    public KeyGesture[] Keys { get; }
}

/// <summary>Text form of key combinations: how they are saved ("Ctrl+Shift+OemCloseBrackets"), shown ("Ctrl+Shift+]") and read back.</summary>
public static class ShortcutKeys
{
    private const KeyModifiers Relevant = KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift | KeyModifiers.Meta;

    public static KeyGesture Make(Key key, KeyModifiers modifiers) => new(key, modifiers & Relevant);

    /// <summary>Ctrl, Shift, Alt and Windows keys on their own are never a shortcut: the capture waits for the real key.</summary>
    public static bool IsModifierKey(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

    public static bool IsBindable(Key key) => key != Key.None && key != Key.System && !IsModifierKey(key);

    /// <summary>Stable text for the settings file. Uses the Key enum names, so it does not depend on the keyboard layout or the display names below.</summary>
    public static string Serialize(KeyGesture gesture)
    {
        var parts = new List<string>(5);
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Control))
            parts.Add("Ctrl");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Alt))
            parts.Add("Alt");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Shift))
            parts.Add("Shift");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Meta))
            parts.Add("Meta");
        parts.Add(gesture.Key.ToString());
        return string.Join("+", parts);
    }

    public static bool TryParse(string? text, out KeyGesture gesture)
    {
        gesture = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        KeyModifiers modifiers = KeyModifiers.None;
        Key? key = null;
        foreach (string raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= KeyModifiers.Control;
                    break;
                case "alt":
                    modifiers |= KeyModifiers.Alt;
                    break;
                case "shift":
                    modifiers |= KeyModifiers.Shift;
                    break;
                case "meta":
                case "win":
                    modifiers |= KeyModifiers.Meta;
                    break;
                default:
                    if (key != null || !Enum.TryParse(raw, true, out Key parsed) || !IsBindable(parsed))
                        return false;
                    key = parsed;
                    break;
            }
        }

        if (key is not { } k)
            return false;
        gesture = new KeyGesture(k, modifiers);
        return true;
    }

    /// <summary>How a key combination reads in the window, in menus and in tooltips: "Ctrl+Shift+Z", "Del", "]".</summary>
    public static string Display(KeyGesture gesture)
    {
        var parts = new List<string>(5);
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Control))
            parts.Add("Ctrl");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Alt))
            parts.Add("Alt");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Shift))
            parts.Add("Shift");
        if (gesture.KeyModifiers.HasFlag(KeyModifiers.Meta))
            parts.Add("Win");
        parts.Add(KeyLabel(gesture.Key));
        return string.Join("+", parts);
    }

    public static string KeyLabel(Key key)
    {
        int k = (int)key;
        if (k >= (int)Key.D0 && k <= (int)Key.D9)
            return (k - (int)Key.D0).ToString();
        if (k >= (int)Key.NumPad0 && k <= (int)Key.NumPad9)
            return "Num " + (k - (int)Key.NumPad0);

        return key switch
        {
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemSemicolon => ";",
            Key.OemQuotes => "'",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemBackslash => "\\",
            Key.OemPipe => "\\",
            Key.OemMinus => "-",
            Key.OemPlus => "=",
            Key.OemTilde => "`",
            Key.OemQuestion => "/",
            Key.Back => "Backspace",
            Key.Delete => "Del",
            Key.Escape => "Esc",
            Key.Enter => "Enter",
            _ => key.ToString(),
        };
    }
}

/// <summary>Key combinations the window as a whole already uses (MainWindow's own handler sees them before any panel does), so a panel shortcut on them would never fire.</summary>
internal static class ShortcutReserved
{
    private const KeyModifiers Ctrl = KeyModifiers.Control;
    private const KeyModifiers CtrlShift = KeyModifiers.Control | KeyModifiers.Shift;

    private static readonly Dictionary<(Key, KeyModifiers), string> Map = new()
    {
        [(Key.OemComma, Ctrl)] = "Settings",
        [(Key.E, Ctrl)] = "Export",
        [(Key.S, Ctrl)] = "Save project",
        [(Key.S, CtrlShift)] = "Save project as",
        [(Key.O, Ctrl)] = "Open project",
        [(Key.N, Ctrl)] = "New project",
        [(Key.V, CtrlShift)] = "Scene Viewer",
        [(Key.M, CtrlShift)] = "Sketchfab",
        [(Key.F, CtrlShift)] = "Fonts",
        [(Key.L, CtrlShift)] = "Log window",
        [(Key.K, CtrlShift)] = "Keyboard Shortcuts",
        [(Key.F7, KeyModifiers.None)] = "Performance recording",
    };

    /// <summary>What the app already does with this combination (null = free).</summary>
    public static string? Reason(KeyGesture gesture) => Map.TryGetValue((gesture.Key, gesture.KeyModifiers), out string? reason) ? reason : null;
}

/// <summary>What the shortcuts window (and the hints in menus) needs from one panel's key table, without knowing the panel's action enum.</summary>
public interface IShortcutScope
{
    string Id { get; }
    string Title { get; }
    string Description { get; }
    IReadOnlyList<ShortcutInfo> Actions { get; }

    /// <summary>The keys that trigger the action right now (default or the user's own). Empty = unassigned.</summary>
    IReadOnlyList<KeyGesture> Bindings(string action);

    IReadOnlyList<KeyGesture> DefaultBindings(string action);
    bool IsCustomized(string action);
    bool AnyCustomized { get; }

    /// <summary>The action (other than <paramref name="exceptAction"/>) that uses this key combination, or null.</summary>
    ShortcutInfo? FindOwner(KeyGesture gesture, string exceptAction);

    /// <summary>Replaces the keys of an action. A key another action of this panel uses is taken away from that action.</summary>
    void SetBindings(string action, IReadOnlyList<KeyGesture> gestures);

    /// <summary>Back to the default keys of one action (takes them back from any action that was given them since).</summary>
    void Reset(string action);

    void ResetAll();

    event Action? Changed;

    /// <summary>Only what differs from the defaults: action name to its keys as text.</summary>
    Dictionary<string, string[]> ExportOverrides();

    void ImportOverrides(IReadOnlyDictionary<string, string[]> data);
}

/// <summary>
/// The keys of one panel: defaults from a table plus the user's changes. <see cref="Active"/> is the map the panel's shortcut manager looks keys up in
/// (a new snapshot after every change, so a loop over the old one is never disturbed). An action may have several keys, or none.
/// </summary>
public sealed class ShortcutScope<TAction> : IShortcutScope
    where TAction : struct, Enum
{
    private readonly record struct Chord(Key Key, KeyModifiers Modifiers)
    {
        public KeyGesture ToGesture() => new(Key, Modifiers);
    }

    private const KeyModifiers Relevant = KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift | KeyModifiers.Meta;

    private readonly List<TAction> _order = new();
    private readonly List<ShortcutInfo> _infos = new();
    private readonly Dictionary<string, TAction> _byName = new();
    private readonly Dictionary<TAction, List<Chord>> _defaults = new();
    private readonly Dictionary<TAction, List<Chord>> _custom = new();
    private IReadOnlyDictionary<KeyGesture, TAction> _active = new Dictionary<KeyGesture, TAction>();

    public ShortcutScope(string id, string title, string description, IEnumerable<ShortcutDef<TAction>> table)
    {
        Id = id;
        Title = title;
        Description = description;

        foreach (ShortcutDef<TAction> def in table)
        {
            string name = def.Action.ToString();
            _order.Add(def.Action);
            _infos.Add(new ShortcutInfo(name, def.Label, def.Category));
            _byName[name] = def.Action;

            var chords = new List<Chord>();
            foreach (KeyGesture gesture in def.Keys)
            {
                Chord chord = ToChord(gesture);
                if (!chords.Contains(chord))
                    chords.Add(chord);
            }
            _defaults[def.Action] = chords;
        }

        Rebuild();
    }

    public string Id { get; }
    public string Title { get; }
    public string Description { get; }
    public IReadOnlyList<ShortcutInfo> Actions => _infos;
    public bool AnyCustomized => _custom.Count > 0;
    public event Action? Changed;

    /// <summary>The map to match key presses against (key combination to action).</summary>
    public IReadOnlyDictionary<KeyGesture, TAction> Active => _active;

    // ---- What the menus and tooltips show ----

    /// <summary>The first key of the action, or null when it has none.</summary>
    public KeyGesture? PrimaryOf(TAction action)
    {
        List<Chord> chords = Effective(action);
        return chords.Count > 0 ? chords[0].ToGesture() : null;
    }

    /// <summary>The first key of the action as text ("Shift+Del"), or null when it has none.</summary>
    public string? HintFor(TAction action) => PrimaryOf(action) is { } gesture ? ShortcutKeys.Display(gesture) : null;

    // ---- IShortcutScope ----

    public IReadOnlyList<KeyGesture> Bindings(string action) => _byName.TryGetValue(action, out TAction a) ? ToGestures(Effective(a)) : [];

    public IReadOnlyList<KeyGesture> DefaultBindings(string action) => _byName.TryGetValue(action, out TAction a) ? ToGestures(_defaults[a]) : [];

    public bool IsCustomized(string action) => _byName.TryGetValue(action, out TAction a) && _custom.ContainsKey(a);

    public ShortcutInfo? FindOwner(KeyGesture gesture, string exceptAction)
    {
        Chord chord = ToChord(gesture);
        for (int i = 0; i < _order.Count; i++)
        {
            if (_infos[i].Name == exceptAction)
                continue;
            if (Effective(_order[i]).Contains(chord))
                return _infos[i];
        }
        return null;
    }

    public void SetBindings(string action, IReadOnlyList<KeyGesture> gestures)
    {
        if (!_byName.TryGetValue(action, out TAction target))
            return;

        var wanted = new List<Chord>();
        foreach (KeyGesture gesture in gestures)
        {
            Chord chord = ToChord(gesture);
            if (!wanted.Contains(chord))
                wanted.Add(chord);
        }

        // One key does one thing per panel: whoever had it loses it
        foreach (TAction other in _order)
        {
            if (EqualityComparer<TAction>.Default.Equals(other, target))
                continue;
            List<Chord> current = Effective(other);
            if (!current.Exists(wanted.Contains))
                continue;
            Store(other, current.Where(c => !wanted.Contains(c)).ToList());
        }

        Store(target, wanted);
        Rebuild();
        Changed?.Invoke();
    }

    public void Reset(string action)
    {
        if (_byName.TryGetValue(action, out TAction a))
            SetBindings(action, ToGestures(_defaults[a]));
    }

    public void ResetAll()
    {
        if (_custom.Count == 0)
            return;
        _custom.Clear();
        Rebuild();
        Changed?.Invoke();
    }

    public Dictionary<string, string[]> ExportOverrides()
    {
        var result = new Dictionary<string, string[]>();
        foreach (TAction action in _order)
        {
            if (_custom.TryGetValue(action, out List<Chord>? chords))
                result[action.ToString()] = chords.Select(c => ShortcutKeys.Serialize(c.ToGesture())).ToArray();
        }
        return result;
    }

    public void ImportOverrides(IReadOnlyDictionary<string, string[]> data)
    {
        _custom.Clear();
        foreach ((string name, string[] keys) in data)
        {
            // An action that no longer exists, or a key that does not read, is skipped: the file may come from another version
            if (!_byName.TryGetValue(name, out TAction action) || keys == null)
                continue;

            var chords = new List<Chord>();
            foreach (string text in keys)
            {
                if (ShortcutKeys.TryParse(text, out KeyGesture gesture) && ToChord(gesture) is var chord && !chords.Contains(chord))
                    chords.Add(chord);
            }
            Store(action, chords);
        }
        Rebuild();
        Changed?.Invoke();
    }

    // ---- Internals ----

    private List<Chord> Effective(TAction action) => _custom.TryGetValue(action, out List<Chord>? custom) ? custom : _defaults[action];

    private static Chord ToChord(KeyGesture gesture) => new(gesture.Key, gesture.KeyModifiers & Relevant);

    private static List<KeyGesture> ToGestures(List<Chord> chords) => chords.Select(c => c.ToGesture()).ToList();

    /// <summary>Keeps the user's list, unless it is the same set of keys as the default (then the action is simply "not customized").</summary>
    private void Store(TAction action, List<Chord> chords)
    {
        if (new HashSet<Chord>(chords).SetEquals(_defaults[action]))
            _custom.Remove(action);
        else
            _custom[action] = chords;
    }

    /// <summary>Builds the lookup. The user's keys are placed first, so should a hand-edited file give one key to two actions, the user's choice beats a default.</summary>
    private void Rebuild()
    {
        var next = new Dictionary<KeyGesture, TAction>();
        var claimed = new HashSet<Chord>();

        void Claim(TAction action, List<Chord> chords)
        {
            foreach (Chord chord in chords)
            {
                if (claimed.Add(chord))
                    next[chord.ToGesture()] = action;
            }
        }

        foreach (TAction action in _order)
        {
            if (_custom.TryGetValue(action, out List<Chord>? custom))
                Claim(action, custom);
        }
        foreach (TAction action in _order)
        {
            if (!_custom.ContainsKey(action))
                Claim(action, _defaults[action]);
        }

        _active = next;
    }
}

/// <summary>The key tables of the three panels that have shortcuts. Defaults live in <see cref="ShortcutDefaults"/>.</summary>
public static class ShortcutRegistry
{
    public static ShortcutScope<ShortcutAction> Timeline { get; } = new(
        "timeline",
        "Timeline",
        "Work while the Timeline has focus. Play / pause, stepping, go to start / end, playback speed and undo / redo also work while another panel has focus.",
        ShortcutDefaults.Timeline()
    );

    public static ShortcutScope<EffectShortcutAction> Effects { get; } = new(
        "effects",
        "Effect Controls",
        "Work while the Effect Controls panel has focus. They act on the active parameter: the row you last hovered or clicked.",
        ShortcutDefaults.Effects()
    );

    public static ShortcutScope<ViewerShortcutAction> Viewer { get; } = new(
        "viewer",
        "Viewer",
        "Work while the Viewer has focus. G / S / R style keys act on the picture under the mouse. In the Viewer, these keys come before the Timeline's play / step keys.",
        ShortcutDefaults.Viewer()
    );

    public static IReadOnlyList<IShortcutScope> Scopes { get; } = [Timeline, Effects, Viewer];

    static ShortcutRegistry()
    {
        foreach (IShortcutScope scope in Scopes)
            scope.Changed += ShortcutStore.NotifyChanged;
    }
}

/// <summary>
/// Saves the user's shortcut changes as JSON in <c>%AppData%/SparkyEdit/shortcuts.json</c> (only what differs from the defaults, so new
/// default keys of a later version still reach everyone who never touched that action). Same save pattern as <see cref="SettingsStore"/>:
/// debounced after a change, once more on exit.
/// </summary>
public static class ShortcutStore
{
    private const int SaveDelayMs = 400;

    private static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SparkyEdit", "shortcuts.json");
    private static readonly object SaveLock = new();
    private static CancellationTokenSource? _pendingSave;
    private static bool _loading;

    private sealed class FileModel
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, Dictionary<string, string[]>> Scopes { get; set; } = new();
    }

    public static async Task LoadAsync()
    {
        try
        {
            if (!File.Exists(FilePath))
                return;

            string text = await File.ReadAllTextAsync(FilePath); // resumes on the caller's (UI) thread
            FileModel? model = JsonConvert.DeserializeObject<FileModel>(text);
            if (model?.Scopes == null)
                return;

            _loading = true; // applying the file is not a change to save again
            try
            {
                foreach (IShortcutScope scope in ShortcutRegistry.Scopes)
                {
                    if (model.Scopes.TryGetValue(scope.Id, out Dictionary<string, string[]>? data) && data != null)
                        scope.ImportOverrides(data);
                }
            }
            finally
            {
                _loading = false;
            }
        }
        catch (Exception ex)
        {
            // Missing / unreadable / hand-edited-wrong file: keep the defaults, not an error for the user
            Debug.WriteLine($"[Shortcuts] Could not load '{FilePath}': {ex.Message}");
        }
    }

    /// <summary>Writes right now, blocking. Used when the app closes so a change made a split second ago is not lost.</summary>
    public static void Flush()
    {
        bool changed;
        lock (SaveLock)
        {
            changed = _pendingSave != null;
            _pendingSave?.Cancel();
            _pendingSave = null;
        }

        // Nothing was changed this session: leave the file alone (a file that could not be read must not be overwritten with defaults)
        if (changed)
            WriteFile();
    }

    internal static void NotifyChanged()
    {
        if (_loading)
            return;

        CancellationTokenSource cts = new();
        lock (SaveLock)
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

    private static void WriteFile()
    {
        try
        {
            var model = new FileModel();
            foreach (IShortcutScope scope in ShortcutRegistry.Scopes)
            {
                Dictionary<string, string[]> overrides = scope.ExportOverrides();
                if (overrides.Count > 0)
                    model.Scopes[scope.Id] = overrides;
            }

            string json = JsonConvert.SerializeObject(model, Formatting.Indented);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);

            // Write to a temp file first so a crash mid-write never leaves a half-written file
            string temp = FilePath + ".tmp";
            lock (SaveLock)
            {
                File.WriteAllText(temp, json);
                File.Move(temp, FilePath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Shortcuts] Could not save '{FilePath}': {ex.Message}");
        }
    }
}
