namespace SparkyEdit.Mcp;

using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Newtonsoft.Json.Linq;
using SparkyEdit.Features;
using SparkyEdit.ScriptPanel;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>What a tool hands back: text and / or images (the MCP "content" list) and whether it failed.</summary>
public sealed class McpResult
{
    private readonly List<JObject> _content = [];

    public bool IsError { get; private init; }

    public static McpResult Text(string text) => new McpResult().AddText(text);

    public static McpResult Error(string text) => new McpResult { IsError = true }.AddText(text);

    public McpResult AddText(string text)
    {
        _content.Add(new JObject { ["type"] = "text", ["text"] = text });
        return this;
    }

    public McpResult AddImage(byte[] png)
    {
        _content.Add(new JObject { ["type"] = "image", ["data"] = Convert.ToBase64String(png), ["mimeType"] = "image/png" });
        return this;
    }

    /// <summary>A picture that is not a PNG (a JPEG thumbnail from the web, for example), sent as it is.</summary>
    public McpResult AddImage(byte[] data, string mimeType)
    {
        _content.Add(new JObject { ["type"] = "image", ["data"] = Convert.ToBase64String(data), ["mimeType"] = mimeType });
        return this;
    }

    /// <summary>A standard MCP audio content block (MCP 2025-03-26 and later). Pass a complete WAV file.</summary>
    public McpResult AddAudio(byte[] wav)
    {
        _content.Add(new JObject { ["type"] = "audio", ["data"] = Convert.ToBase64String(wav), ["mimeType"] = "audio/wav" });
        return this;
    }

    /// <summary>The text blocks of the result joined with line breaks (what a script shows).</summary>
    public string TextContent() => string.Join("\n", System.Linq.Enumerable.Select(System.Linq.Enumerable.Where(_content, c => (string?)c["type"] == "text"), c => (string?)c["text"] ?? string.Empty));

    public JObject ToJson() => new()
    {
        ["content"] = new JArray(_content),
        ["isError"] = IsError,
    };
}

internal sealed record McpTool(string Name, string Description, JObject Schema, Func<JObject, CancellationToken, Task<McpResult>> Handler, bool ReadOnly = false, bool Destructive = false);

/// <summary>Lenient argument reading (models sometimes send "5" for 5).</summary>
internal static class Args
{
    public static string? Str(JObject a, string key) => a[key]?.Type == JTokenType.String ? (string?)a[key] : null;

    public static double? Num(JObject a, string key)
    {
        JToken? t = a[key];
        if (t == null)
            return null;
        if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float)
            return (double)t;
        if (t.Type == JTokenType.String && double.TryParse((string?)t, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            return d;
        return null;
    }

    public static int? Int(JObject a, string key)
    {
        double? d = Num(a, key);
        return d == null ? null : (int)Math.Round(d.Value);
    }

    public static bool? Bool(JObject a, string key)
    {
        JToken? t = a[key];
        if (t == null)
            return null;
        if (t.Type == JTokenType.Boolean)
            return (bool)t;
        if (t.Type == JTokenType.String && bool.TryParse((string?)t, out bool b))
            return b;
        return null;
    }
}

/// <summary>
/// The tools the AI sees. Editing goes through the editor's own script API (<see cref="ScriptHost"/>): one script = one undo step, rolled back whole if it fails,
/// with line numbered errors. Everything that touches the editor's model runs on the UI thread.
/// </summary>
internal sealed class McpTools
{
    private readonly McpOptions _options;
    private readonly ScriptHost _host = new();
    private readonly SemaphoreSlim _editGate = new(1, 1);
    private readonly Dictionary<string, McpTool> _tools = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private readonly Dictionary<string, McpTool> _publicTools = new(StringComparer.Ordinal);
    private readonly List<string> _publicOrder = [];

    public McpTools(McpOptions options)
    {
        _options = options;
        RegisterAll();
        if (_options.Mode == McpMode.Simple)
            SparkyEdit.Mcp.Simple.SimpleMcpTools.Register(this, AddPublic);
    }

    private Dictionary<string, McpTool> ActiveTools => _options.Mode == McpMode.Simple ? _publicTools : _tools;
    private List<string> ActiveOrder => _options.Mode == McpMode.Simple ? _publicOrder : _order;

    internal McpOptions Options => _options;

    public bool Has(string name) => ActiveTools.ContainsKey(name);

    internal bool HasInternal(string name) => _tools.ContainsKey(name);

    internal Task<McpResult> CallInternalAsync(string name, JObject args, CancellationToken ct) =>
        _tools.TryGetValue(name, out McpTool? tool) ? RunToolAsync(tool, args, ct) : Task.FromResult(McpResult.Error("Unknown internal tool: " + name));

    public JArray ListJson()
    {
        var list = new JArray();
        Dictionary<string, McpTool> tools = ActiveTools;
        foreach (string name in ActiveOrder)
        {
            McpTool t = tools[name];
            list.Add(new JObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["inputSchema"] = t.Schema.DeepClone(),
                ["annotations"] = new JObject
                {
                    ["readOnlyHint"] = t.ReadOnly,
                    ["destructiveHint"] = t.Destructive,
                    ["openWorldHint"] = false,
                },
            });
        }
        return list;
    }

    public Task<McpResult> CallAsync(string name, JObject args, CancellationToken ct) =>
        RunToolAsync(ActiveTools[name], args, ct);

    private static async Task<McpResult> RunToolAsync(McpTool tool, JObject args, CancellationToken ct)
    {
        try
        {
            return await tool.Handler(args, ct);
        }
        catch (OperationCanceledException)
        {
            return McpResult.Error("Cancelled.");
        }
        catch (Exception ex)
        {
            McpServer.Log($"{tool.Name} failed: {ex}");
            return McpResult.Error($"{tool.Name} failed: {ex.Message}");
        }
    }

    private void Add(string name, string description, string schemaJson, Func<JObject, CancellationToken, Task<McpResult>> handler, bool readOnly = false, bool destructive = false)
    {
        _tools[name] = new McpTool(name, description, JObject.Parse(schemaJson), handler, readOnly, destructive);
        _order.Add(name);
    }

    private void AddPublic(string name, string description, string schemaJson, Func<JObject, CancellationToken, Task<McpResult>> handler, bool readOnly = false, bool destructive = false)
    {
        _publicTools[name] = new McpTool(name, description, JObject.Parse(schemaJson), handler, readOnly, destructive);
        _publicOrder.Add(name);
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<T> OnUi<T>(Func<T> work) => await Dispatcher.UIThread.InvokeAsync<T>(work);

    private static async Task<T> OnUiAsync<T>(Func<Task<T>> work) => await Dispatcher.UIThread.InvokeAsync<T>(work);

    /// <summary>UI thread only.</summary>
    private static TlTimeline? ActiveTimeline => TimelineContext.Instance.ActiveTimeline;

    private static McpResult NoProject() =>
        McpResult.Error("No project is open in the editor. If SparkyEdit is showing its startup window, a project has to be opened or created first (open_project / new_project work once the editor is open).");

    private static string Seconds(double s) => s.ToString("0.###", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- registration

    private void RegisterAll()
    {
        Add("get_state",
            "Where things stand: is a project open, its name / path / unsaved changes, timeline size, frame rate, duration, playhead, whether it is playing, undo/redo availability, " +
            "whether an export is running, and the state of the video viewer. Call this first.",
            """{ "type": "object", "properties": {} }""",
            (_, _) => GetStateAsync(), readOnly: true);

        Add("describe_project",
            "A text snapshot of the open project: timeline settings, tracks, every clip (id, track, start-end, effects), markers, assets and transitions. Look at this before editing and again after.",
            """{ "type": "object", "properties": {} }""",
            (_, _) => DescribeAsync(catalog: false), readOnly: true);

        Add("get_catalog",
            "Everything that can be used in a script by name: every effect with its parameters, audio effects, transitions, text presets, 3D shapes and fonts. Never guess a name; look it up here.",
            """{ "type": "object", "properties": {} }""",
            (_, _) => DescribeAsync(catalog: true), readOnly: true);

        Add("get_script_guide",
            "The guide to the C# editing script API (Sparky.Timeline, Sparky.Assets, clip.Effect(...).Key(...), easing, Sparky.Motion moves, beats, blend modes, transitions, text, tracking, ...) PLUS the production playbook: all tools grouped, the order of work for a video, motion and sound quality rules, how to check every edit, recipes, and what scripts cannot do. Read ALL of it once before the first run_script or before starting any video.",
            """{ "type": "object", "properties": {} }""",
            (_, _) => Task.FromResult(McpResult.Text(McpGuide.Text)), readOnly: true);

        Add("run_script",
            "Edits the project by running ONE C# script against the editor's Sparky API (see get_script_guide). The whole run is a single undo step; if the script fails (compile error, runtime error, stopped) " +
            "EVERYTHING it did is rolled back and the error names the script line. Log(...) output comes back. Optionally pass preview_at (seconds) to get a picture of the result at that time.",
            """
            {
              "type": "object",
              "properties": {
                "code": { "type": "string", "description": "The complete C# script (top-level statements, no class/Main)." },
                "preview_at": { "type": "number", "description": "Optional: after a successful run, also return a screenshot of the timeline at this time in seconds." }
              },
              "required": ["code"]
            }
            """,
            RunScriptAsync);

        Add("history",
            "Undo or redo editing steps (each run_script is one step).",
            """
            {
              "type": "object",
              "properties": {
                "action": { "type": "string", "enum": ["undo", "redo"] },
                "steps": { "type": "integer", "minimum": 1, "maximum": 50, "description": "How many steps (default 1)." }
              },
              "required": ["action"]
            }
            """,
            (a, _) => HistoryAsync(a), destructive: true);

        Add("playback",
            "Controls the playhead and playback. Use seek to put the playhead at a time; play / pause to run it. Always pause again after play.",
            """
            {
              "type": "object",
              "properties": {
                "action": { "type": "string", "enum": ["play", "pause", "toggle", "seek", "step_forward", "step_back", "go_start", "go_end"] },
                "time": { "type": "number", "description": "Seconds, for seek." },
                "frames": { "type": "integer", "description": "Frames, for step_forward / step_back (default 1)." }
              },
              "required": ["action"]
            }
            """,
            (a, _) => PlaybackAsync(a));

        Add("screenshot_frame",
            "Renders the timeline at a time exactly as an export would (project resolution, no editor controls, nothing else on screen) and returns it as an image. " +
            "This does not move the playhead and does not disturb the viewer. Use it after every edit to check the result.",
            """
            {
              "type": "object",
              "properties": {
                "time": { "type": "number", "description": "Seconds on the timeline. Default: the playhead." },
                "max_width": { "type": "integer", "description": "Downscale to at most this width in pixels (default 1280)." },
                "use_proxy": { "type": "boolean", "description": "Use the lower resolution proxy media (faster). Default false: the originals, like an export." }
              }
            }
            """,
            ScreenshotFrameAsync, readOnly: true);

        Add("list_windows",
            "Lists the editor's windows (main editor, Scene Viewer, Export, log, ...) that screenshot_window can capture.",
            """{ "type": "object", "properties": {} }""",
            (_, _) => ListWindowsAsync(), readOnly: true);

        Add("screenshot_window",
            "A screenshot of an editor window as the user sees it: panels, the timeline, effect controls, dialogs. (To judge the VIDEO use screenshot_frame instead: it is exact.) " +
            "method: auto / print (works even if another window covers the editor) / screen (copies the screen: needs the window in front, so use bring_to_front). " +
            "If the video or timeline area is black with method print, try method screen.",
            """
            {
              "type": "object",
              "properties": {
                "window": { "type": "string", "description": "Part of the window title (see list_windows). Default: the main editor window." },
                "max_width": { "type": "integer", "description": "Downscale to at most this width (default 1600)." },
                "method": { "type": "string", "enum": ["auto", "print", "screen"] },
                "bring_to_front": { "type": "boolean", "description": "Raise and restore the window first (default false)." }
              }
            }
            """,
            ScreenshotWindowAsync, readOnly: true);

        Add("save_project",
            "Saves the open project to its file. A project that has never been saved cannot be saved from here (the editor would show a file dialog): ask the user to save it once, or use new_project, which creates a saved project.",
            """{ "type": "object", "properties": {} }""",
            (_, _) => SaveProjectAsync());

        Add("open_project",
            "Opens a .sparky project file. Refused while the open project has unsaved changes (the editor would show a Save / Don't save dialog that nobody can answer): call save_project first.",
            """
            {
              "type": "object",
              "properties": { "path": { "type": "string", "description": "Full path of the .sparky file." } },
              "required": ["path"]
            }
            """,
            (a, _) => OpenProjectAsync(a), destructive: true);

        Add("new_project",
            "Creates a new project (saved straight away into the user's SparkyEdit projects folder, in a folder named like the project). Refused while the open project has unsaved changes: call save_project first.",
            """
            {
              "type": "object",
              "properties": {
                "name": { "type": "string" },
                "frame_rate": { "type": "number", "description": "10, 12, 12.5, 15, 23.976, 24, 25, 29.95, 29.97, 30, 50, 59.94, 60, 90 or 120. Default 30." },
                "width": { "type": "integer", "description": "Default 1920." },
                "height": { "type": "integer", "description": "Default 1080." }
              },
              "required": ["name"]
            }
            """,
            (a, _) => NewProjectAsync(a), destructive: true);

        Add("export_video",
            "Renders the timeline to a video file in Documents\\SparkyEdit\\MCP Exports (the folder is fixed; you choose the file name). action start returns at once; poll with action status; cancel stops it. " +
            "While an export runs the project cannot be edited.",
            """
            {
              "type": "object",
              "properties": {
                "action": { "type": "string", "enum": ["start", "status", "cancel"], "description": "Default start." },
                "filename": { "type": "string", "description": "File name without folder (the extension follows the codec). Required for start." },
                "start": { "type": "number", "description": "Seconds. Default 0." },
                "end": { "type": "number", "description": "Seconds, exclusive. Default: the end of the last clip." },
                "codec": { "type": "string", "enum": ["h264", "h265", "prores", "vp9"], "description": "Default h264." },
                "quality": { "type": "string", "enum": ["high", "medium", "low"], "description": "Default high." },
                "include_audio": { "type": "boolean", "description": "Default true." }
              }
            }
            """,
            (a, _) => ExportAsync(a));

        McpCreate.Register(this);
        McpRoto.Register(this);
        McpTrack.Register(this);

        if (_options.AllowInput && OperatingSystem.IsWindows())
            McpInput.Register(this);
    }

    /// <summary>Runs a script exactly like the run_script tool (one undo step, rolled back whole on failure).</summary>
    internal Task<McpResult> RunScriptCodeAsync(string code, double? previewAt, CancellationToken ct)
    {
        var args = new JObject { ["code"] = code };
        if (previewAt != null)
            args["preview_at"] = previewAt.Value;
        return RunScriptAsync(args, ct);
    }

    internal void AddExternal(string name, string description, string schemaJson, Func<JObject, CancellationToken, Task<McpResult>> handler, bool readOnly = false) =>
        Add(name, description, schemaJson, handler, readOnly);

    // ---------------------------------------------------------------- state

    private static Task<McpResult> GetStateAsync() => OnUi(() =>
    {
        var desktop = Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var state = new JObject
        {
            ["editorReady"] = desktop?.MainWindow is MainWindow,
            ["projectOpen"] = ActiveTimeline != null,
            ["exportRunning"] = ExportJob.IsRunning,
            ["mcp"] = new JObject { ["version"] = McpServer.ServerVersion },
        };

        if (ActiveTimeline != null)
        {
            var api = new TimelineApi();
            state["projectName"] = ProjectContext.Instance.Name;
            state["projectPath"] = ProjectContext.Instance.Path;
            state["unsavedChanges"] = SaveService.Instance.IsDirty;
            state["timeline"] = new JObject
            {
                ["name"] = api.Name,
                ["width"] = api.Width,
                ["height"] = api.Height,
                ["fps"] = api.FrameRate,
                ["durationSeconds"] = Math.Round(api.Duration, 3),
                ["playheadSeconds"] = Math.Round(api.Playhead, 3),
                ["tracks"] = api.TrackCount,
            };
            state["isPlaying"] = PlaybackManager.Instance.IsPlaying;
            state["canUndo"] = History.Instance.CanUndo();
            state["undoLabel"] = History.Instance.UndoLabel;
            state["canRedo"] = History.Instance.CanRedo();
            state["redoLabel"] = History.Instance.RedoLabel;
        }

        VideoSurface? surface = CameraViewerWindow.Current?.Surface;
        if (surface != null)
        {
            state["viewer"] = new JObject
            {
                ["state"] = surface.State.ToString(),
                ["backend"] = surface.BackendName,
                ["failure"] = surface.FailureReason,
            };
        }

        return McpResult.Text(state.ToString(Newtonsoft.Json.Formatting.Indented));
    });

    private Task<McpResult> DescribeAsync(bool catalog) => OnUi(() =>
    {
        if (!catalog && ActiveTimeline == null)
            return NoProject();
        return McpResult.Text(catalog ? _host.DescribeCatalog() : _host.DescribeProject());
    });

    // ---------------------------------------------------------------- run_script

    private async Task<McpResult> RunScriptAsync(JObject args, CancellationToken ct)
    {
        string code = Args.Str(args, "code") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(code))
            return McpResult.Error("code is empty.");
        double? previewAt = Args.Num(args, "preview_at");

        if (!await _editGate.WaitAsync(0, ct))
            return McpResult.Error("Another script is still running. Wait for it to finish.");

        try
        {
            string? blocked = await OnUi(() =>
            {
                if (ActiveTimeline == null)
                    return "No project is open in the editor.";
                if (ExportJob.IsRunning)
                    return "An export is running: the project cannot be edited until it is finished (export_video status).";
                return null;
            });
            if (blocked != null)
                return McpResult.Error(blocked);

            using CancellationTokenRegistration stopOnShutdown = ct.Register(() => Dispatcher.UIThread.Post(() => _host.Stop()));
            ScriptRunResult run = await OnUiAsync(() => _host.RunAsync(code));

            var text = new StringBuilder();
            if (run.Success)
            {
                text.AppendLine(run.ChangedProject
                    ? "Script ran. The project changed (one undo step; use the history tool to undo it)."
                    : "Script ran. It changed nothing.");
            }
            else if (run.Cancelled)
            {
                text.AppendLine("The script was stopped. Nothing was changed.");
            }
            else
            {
                text.AppendLine("The script FAILED and was rolled back: the project is exactly as it was before.");
                if (!string.IsNullOrEmpty(run.Error))
                    text.AppendLine(run.Error);
            }

            if (!string.IsNullOrWhiteSpace(run.Output))
            {
                text.AppendLine();
                text.AppendLine(run.Success ? "Output:" : "Output before the failure:");
                text.AppendLine(run.Output.TrimEnd());
            }

            McpResult result = run.Success ? McpResult.Text(text.ToString().TrimEnd()) : McpResult.Error(text.ToString().TrimEnd());

            if (run.Success && previewAt != null)
            {
                ShotResult shot = await FrameCapture.CaptureAsync(previewAt, 1280, useProxy: false);
                if (shot.Png != null)
                    result.AddText(shot.Description).AddImage(shot.Png);
                else
                    result.AddText("(No preview: " + shot.Error + ")");
            }

            return result;
        }
        finally
        {
            _editGate.Release();
        }
    }

    // ---------------------------------------------------------------- history / playback

    private Task<McpResult> HistoryAsync(JObject args) => OnUi(() =>
    {
        if (ActiveTimeline == null)
            return NoProject();
        if (_host.IsRunning || ExportJob.IsRunning)
            return McpResult.Error("A script or an export is running; try again when it has finished.");

        bool redo = string.Equals(Args.Str(args, "action"), "redo", StringComparison.OrdinalIgnoreCase);
        int steps = Math.Clamp(Args.Int(args, "steps") ?? 1, 1, 50);
        int done = 0;
        string? lastLabel = null;
        while (done < steps)
        {
            lastLabel = redo ? History.Instance.RedoLabel : History.Instance.UndoLabel;
            bool ok = redo ? History.Instance.Redo() : History.Instance.Undo();
            if (!ok)
                break;
            done++;
        }

        if (done == 0)
            return McpResult.Text(redo ? "Nothing to redo." : "Nothing to undo.");

        string next = (redo ? History.Instance.RedoLabel : History.Instance.UndoLabel) ?? "nothing more";
        return McpResult.Text($"{(redo ? "Redid" : "Undid")} {done} step(s) (last: {lastLabel}). {(redo ? "Next redo" : "Next undo")}: {next}.");
    });

    private Task<McpResult> PlaybackAsync(JObject args) => OnUi(() =>
    {
        if (ActiveTimeline == null)
            return NoProject();
        if (ExportJob.IsRunning)
            return McpResult.Error("An export is running.");

        PlaybackManager playback = PlaybackManager.Instance;
        string action = (Args.Str(args, "action") ?? string.Empty).ToLowerInvariant();
        int frames = Math.Max(1, Args.Int(args, "frames") ?? 1);
        switch (action)
        {
            case "play": playback.StartPlayback(); break;
            case "pause": playback.StopPlayback(); break;
            case "toggle": playback.TogglePlayPause(); break;
            case "step_forward": playback.StepForward(frames); break;
            case "step_back": playback.StepBackward(frames); break;
            case "go_start": playback.GoToStart(); break;
            case "go_end": playback.GoToEnd(); break;
            case "seek":
            {
                double? time = Args.Num(args, "time");
                if (time == null)
                    return McpResult.Error("seek needs time (seconds).");
                playback.SetPlayheadFrame(Math.Max(0, ApiUtil.ToFrames(time.Value)));
                break;
            }
            default:
                return McpResult.Error("Unknown action. Use play, pause, toggle, seek, step_forward, step_back, go_start or go_end.");
        }

        return McpResult.Text($"Playhead at {Seconds(new TimelineApi().Playhead)} s, {(playback.IsPlaying ? "playing" : "paused")}.");
    });

    // ---------------------------------------------------------------- screenshots

    private static async Task<McpResult> ScreenshotFrameAsync(JObject args, CancellationToken ct)
    {
        int maxWidth = Math.Clamp(Args.Int(args, "max_width") ?? 1280, 64, 4096);
        ShotResult shot = await FrameCapture.CaptureAsync(Args.Num(args, "time"), maxWidth, Args.Bool(args, "use_proxy") ?? false);
        if (shot.Png == null)
            return McpResult.Error(shot.Error ?? "The frame could not be captured.");
        return McpResult.Text(shot.Description).AddImage(shot.Png);
    }

    private static async Task<McpResult> ScreenshotWindowAsync(JObject args, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return McpResult.Error("Window screenshots are only available on Windows.");
        int maxWidth = Math.Clamp(Args.Int(args, "max_width") ?? 1600, 64, 4096);
        ShotResult shot = await WindowCapture.CaptureAsync(Args.Str(args, "window"), maxWidth, Args.Str(args, "method") ?? "auto", Args.Bool(args, "bring_to_front") ?? false);
        if (shot.Png == null)
            return McpResult.Error(shot.Error ?? "The window could not be captured.");
        return McpResult.Text(shot.Description).AddImage(shot.Png);
    }

    private static async Task<McpResult> ListWindowsAsync()
    {
        if (!OperatingSystem.IsWindows())
            return McpResult.Error("Only available on Windows.");
        return McpResult.Text(await WindowCapture.ListAsync());
    }

    // ---------------------------------------------------------------- project files

    private async Task<McpResult> SaveProjectAsync()
    {
        string? problem = await OnUi(() =>
        {
            if (ActiveTimeline == null)
                return "No project is open in the editor.";
            if (SaveService.Instance.IsBusy)
                return "The editor is busy saving or loading; try again in a moment.";
            if (ExportJob.IsRunning)
                return "An export is running.";
            if (SaveService.Instance.CurrentPath == null)
                return "This project has never been saved, so saving it would open a file dialog in the editor. Ask the user to save it once (Ctrl+S), then this tool works.";
            return (string?)null;
        });
        if (problem != null)
            return McpResult.Error(problem);

        SaveResult saved = await OnUiAsync(() => SaveService.Instance.SaveAsync());
        return saved.Outcome == SaveOutcome.Saved
            ? McpResult.Text("Saved: " + saved.Path)
            : McpResult.Error("The project was not saved" + (saved.Error != null ? ": " + saved.Error.Message : "."));
    }

    private async Task<McpResult> OpenProjectAsync(JObject args)
    {
        string? path = Args.Str(args, "path");
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".sparky", StringComparison.OrdinalIgnoreCase))
            return McpResult.Error("path must be the full path of a .sparky file.");
        if (!File.Exists(path))
            return McpResult.Error("That file does not exist: " + path);

        string? problem = await GuardReplaceProject();
        if (problem != null)
            return McpResult.Error(problem);

        LoadResult loaded = await OnUiAsync(() => SaveService.Instance.OpenAsync(path));
        string warnings = loaded.Warnings is { Count: > 0 } w ? $" ({w.Count} warning(s): something was dropped or is offline; see describe_project)" : string.Empty;
        return loaded.Outcome switch
        {
            LoadOutcome.Loaded or LoadOutcome.LoadedWithWarnings => McpResult.Text("Opened " + path + warnings),
            LoadOutcome.Cancelled => McpResult.Error("Opening was cancelled."),
            _ => McpResult.Error("The project could not be opened (the previous project is still open)."),
        };
    }

    private async Task<McpResult> NewProjectAsync(JObject args)
    {
        string name = (Args.Str(args, "name") ?? string.Empty).Trim();
        if (name.Length == 0)
            return McpResult.Error("name is required.");

        double fps = Args.Num(args, "frame_rate") ?? 30;
        FrameRate? rate = FrameRateFrom(fps);
        if (rate == null)
            return McpResult.Error("frame_rate must be one of 10, 12, 12.5, 15, 23.976, 24, 25, 29.95, 29.97, 30, 50, 59.94, 60, 90, 120.");

        int width = Args.Int(args, "width") ?? ProjectResolution.DefaultWidth;
        int height = Args.Int(args, "height") ?? ProjectResolution.DefaultHeight;
        if (!ProjectResolution.IsValid(width, height))
            return McpResult.Error($"width and height must be between {ProjectResolution.Min} and {ProjectResolution.Max}.");

        string? problem = await GuardReplaceProject();
        if (problem != null)
            return McpResult.Error(problem);

        var options = new NewProjectOptions(name, rate.Value, SparkyPaths.ProjectsRoot, width, height);
        bool ok = await OnUiAsync(() => SaveService.Instance.NewProjectAsync(options));
        if (!ok)
            return McpResult.Error("The project could not be created.");
        string? created = await OnUi(() => ProjectContext.Instance.Path);
        return McpResult.Text($"Created project '{name}' ({width}x{height}, {Seconds(fps)} fps). Path: {created}");
    }

    /// <summary>Opening or creating a project asks "save changes?" when there are any, and nobody can answer that dialog: refuse instead.</summary>
    private Task<string?> GuardReplaceProject() => OnUi<string?>(() =>
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow })
            return "The editor is not open yet (SparkyEdit is probably showing its startup window).";
        if (SaveService.Instance.IsBusy)
            return "The editor is busy saving or loading; try again in a moment.";
        if (ExportJob.IsRunning || _host.IsRunning)
            return "A script or an export is running.";
        if (SaveService.Instance.IsDirty)
            return "The open project has unsaved changes and the editor would ask what to do with them in a dialog. Call save_project first (or ask the user).";
        return null;
    });

    private static FrameRate? FrameRateFrom(double fps)
    {
        (double Value, FrameRate Rate)[] table =
        [
            (10, FrameRate.Fps10), (12, FrameRate.Fps12), (12.5, FrameRate.Fps12_5), (15, FrameRate.Fps15), (23.976, FrameRate.Fps23_976), (24, FrameRate.Fps24),
            (25, FrameRate.Fps25), (29.95, FrameRate.Fps29_95), (29.97, FrameRate.Fps29_97), (30, FrameRate.Fps30), (50, FrameRate.Fps50), (59.94, FrameRate.Fps59_94),
            (60, FrameRate.Fps60), (90, FrameRate.Fps90), (120, FrameRate.Fps120),
        ];
        foreach ((double value, FrameRate rate) in table)
        {
            if (Math.Abs(value - fps) < 0.0051)
                return rate;
        }
        return null;
    }

    // ---------------------------------------------------------------- export

    private readonly object _exportLock = new();
    private CancellationTokenSource? _exportCts;
    private ExportProgress? _exportProgress;
    private ExportResult? _exportResult;
    private string? _exportPath;

    public static string ExportFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SparkyEdit", "MCP Exports");

    private static readonly string[] ReservedNames =
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    private static string SafeFileName(string raw)
    {
        var sb = new StringBuilder();
        foreach (char c in Path.GetFileNameWithoutExtension(raw.Trim()))
        {
            if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '.')
                sb.Append(c);
        }
        string name = sb.ToString().Trim().Trim('.');
        if (name.Length == 0 || Array.IndexOf(ReservedNames, name.ToUpperInvariant()) >= 0)
            name = "export-" + name;
        return name.Length > 100 ? name.Substring(0, 100) : name;
    }

    private async Task<McpResult> ExportAsync(JObject args)
    {
        string action = (Args.Str(args, "action") ?? "start").ToLowerInvariant();
        if (action == "status")
            return ExportStatus();
        if (action == "cancel")
        {
            CancellationTokenSource? cts;
            lock (_exportLock)
                cts = _exportResult == null ? _exportCts : null;
            if (cts == null)
                return McpResult.Text("No export is running.");
            cts.Cancel();
            return McpResult.Text("Cancelling the export.");
        }
        if (action != "start")
            return McpResult.Error("action must be start, status or cancel.");

        string? filename = Args.Str(args, "filename");
        if (string.IsNullOrWhiteSpace(filename))
            return McpResult.Error("filename is required.");

        ExportCodec codec = (Args.Str(args, "codec") ?? "h264").ToLowerInvariant() switch
        {
            "h265" => ExportCodec.H265,
            "prores" => ExportCodec.ProRes,
            "vp9" => ExportCodec.VP9,
            _ => ExportCodec.H264,
        };
        ExportQuality quality = (Args.Str(args, "quality") ?? "high").ToLowerInvariant() switch
        {
            "medium" => ExportQuality.Medium,
            "low" => ExportQuality.Low,
            _ => ExportQuality.High,
        };
        bool audio = Args.Bool(args, "include_audio") ?? true;
        double startSeconds = Math.Max(0, Args.Num(args, "start") ?? 0);
        double? endSeconds = Args.Num(args, "end");

        (string? problem, ExportSettings? settings) = await OnUi<(string?, ExportSettings?)>(() =>
        {
            if (ActiveTimeline == null)
                return ("No project is open in the editor.", null);
            if (ExportJob.IsRunning || _host.IsRunning)
                return ("A script or an export is already running.", null);

            double duration = new TimelineApi().Duration;
            int startFrame = ApiUtil.ToFrames(startSeconds);
            int endFrame = ApiUtil.ToFrames(endSeconds ?? duration);
            if (endFrame <= startFrame)
                return ("The range is empty (the timeline is " + Seconds(duration) + " s long).", null);

            Directory.CreateDirectory(ExportFolder);
            string path = Path.Combine(ExportFolder, SafeFileName(filename) + ExportFormats.Extension(codec));
            return (null, new ExportSettings { OutputPath = path, StartFrame = startFrame, EndFrame = endFrame, Codec = codec, Quality = quality, IncludeAudio = audio });
        });
        if (problem != null || settings == null)
            return McpResult.Error(problem ?? "The export could not be planned.");

        var exportCts = new CancellationTokenSource();
        lock (_exportLock)
        {
            _exportCts = exportCts;
            _exportProgress = null;
            _exportResult = null;
            _exportPath = settings.OutputPath;
        }

        // Runs on the UI thread (it plans every frame from the live timeline); this call returns right away and the AI polls.
        _ = OnUiAsync(() => ExportJob.RunAsync(settings, p => { lock (_exportLock) _exportProgress = p; }, exportCts.Token)).ContinueWith(t =>
        {
            ExportResult outcome = t.IsFaulted
                ? new ExportResult(ExportOutcome.Failed, t.Exception?.GetBaseException().Message ?? "The export failed.")
                : t.IsCanceled ? new ExportResult(ExportOutcome.Cancelled, "The export was cancelled.") : t.Result;
            lock (_exportLock)
                _exportResult = outcome;
        });

        return McpResult.Text($"Export started: {settings.OutputPath} ({settings.FrameCount} frames). Poll with export_video action=status.");
    }

    private McpResult ExportStatus()
    {
        lock (_exportLock)
        {
            if (_exportCts == null)
                return McpResult.Text("No export has been started in this session.");

            if (_exportResult is { } result)
            {
                string text = $"{result.Outcome}: {result.Message}" + (result.Path != null ? "\nFile: " + result.Path : string.Empty);
                return result.Outcome == ExportOutcome.Done ? McpResult.Text(text) : McpResult.Error(text);
            }

            if (_exportProgress is { } p)
            {
                string left = p.Remaining is { } r ? $", about {(int)r.TotalSeconds} s left" : string.Empty;
                return McpResult.Text($"Running: {p.Phase}, {p.FramesDone}/{p.FramesTotal} frames ({p.Fraction:P0}), {(int)p.Elapsed.TotalSeconds} s elapsed{left}. File: {_exportPath}");
            }

            return McpResult.Text("Starting... File: " + _exportPath);
        }
    }
}
