namespace SparkyEdit.Mcp;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal enum McpMode { Simple, Full }

/// <summary>What the command line / environment asked for. The server and input tools are ON by default unless disabled.</summary>
internal sealed record McpOptions(bool Enabled, int Port, bool AllowInput, string? Token, McpMode Mode = McpMode.Simple, bool AllowCode = false)
{
    /// <summary>
    /// Enabled by default (--no-mcp or SPARKY_MCP=0 turns the server off); --mcp-port=N (or SPARKY_MCP_PORT) changes the port;
    /// --mcp-mode=simple|full (or SPARKY_MCP_MODE; default simple = 10 generic tools, full = all 54 tools);
    /// --mcp-allow-code (or SPARKY_MCP_ALLOW_CODE=1) enables opt-in python/node clip scripts;
    /// mouse / keyboard tools are enabled by default (--no-mcp-input or SPARKY_MCP_INPUT=0 turns them off); SPARKY_MCP_TOKEN makes a bearer token mandatory.
    /// </summary>
    public static McpOptions Parse(string[]? args)
    {
        args ??= [];

        bool Flag(string name) => args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        string? Value(string name) => args.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))?.Substring(name.Length + 1);
        static bool EnvOff(string name)
        {
            string? v = Environment.GetEnvironmentVariable(name);
            return v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
        }
        static bool EnvOn(string name)
        {
            string? v = Environment.GetEnvironmentVariable(name);
            return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }

        bool enabled = !Flag("--no-mcp") && !EnvOff("SPARKY_MCP");
        int port = McpServer.DefaultPort;
        string? portText = Value("--mcp-port") ?? Environment.GetEnvironmentVariable("SPARKY_MCP_PORT");
        if (portText != null && int.TryParse(portText, out int parsed) && parsed is > 1023 and < 65536)
            port = parsed;

        bool input = !Flag("--no-mcp-input") && !EnvOff("SPARKY_MCP_INPUT");
        string? token = Environment.GetEnvironmentVariable("SPARKY_MCP_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
            token = null;

        string? modeText = Value("--mcp-mode") ?? Environment.GetEnvironmentVariable("SPARKY_MCP_MODE");
        McpMode mode = string.Equals(modeText, "full", StringComparison.OrdinalIgnoreCase) ? McpMode.Full : McpMode.Simple;
        bool allowCode = Flag("--mcp-allow-code") || EnvOn("SPARKY_MCP_ALLOW_CODE");

        return new McpOptions(enabled, port, input, token, mode, allowCode);
    }
}

/// <summary>
/// A Model Context Protocol server inside the editor: lets an AI client (Claude Code directly, Claude Desktop through mcp_bridge.py) edit the open project and look at the result.
///
/// Transport: MCP "Streamable HTTP", the simple form: every JSON-RPC message is a POST to /mcp and gets a plain JSON answer (no server pushed events, no sessions).
/// It listens on the loopback address only. Requests are refused when their Host or Origin header is not loopback (a web page in the user's browser must not be able to
/// drive the editor: "DNS rebinding" in the MCP transport spec), when the body is not application/json (a browser cannot send that cross-site without a preflight that
/// this server never answers), and, when SPARKY_MCP_TOKEN is set, when the bearer token is missing.
/// </summary>
public sealed class McpServer
{
    public const string ServerName = "sparkyedit";
    public const string ServerVersion = "0.1.0";
    public const int DefaultPort = 47600;

    private const int MaxBodyBytes = 8 * 1024 * 1024;
    private static readonly string[] SupportedProtocolVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    private const string SimpleInstructions =
        "You are directing SparkyEdit, a real-time GPU video studio. You have 11 generic tools.\n" +
        "THE PROJECT FOLDER IS YOUR UNRESTRICTED WORKSHOP: call `state` to get `projectDir`. " +
        "Write real code in ANY language (C++, CUDA, Python, Rust, C#, Node, HLSL, GLSL, FFmpeg, Blender) inside `<projectDir>/gen/`, " +
        "output media (.mp4 with `-g 15` for fast seeking, .wav, .png, .glb) or shaders (.hlsl/.speffect) into `<projectDir>/media/` or `<projectDir>/fx/`, " +
        "and call `import` to load or hot-reload them in-place on the timeline.\n" +
        "STAGE & INSPECT: use `place` (declarative JSON in pixels, timeline seconds, CSS easings) to arrange/animate clips, " +
        "`preview` (contact strip with `show_beats: true`, or 1:1 `crop`) and `listen` to check your work, `roto` for native AI rotoscoping (SAM-MT), `undo` to experiment fearlessly, and `export` to render.";

    private const string Instructions =
        "SparkyEdit is a video editor. You can plan, build, check and export finished animated videos with these tools. " +
        "FIRST: get_state -> describe_project -> get_catalog (every valid effect / parameter / transition / text preset / font name) -> get_script_guide (the API AND the production playbook: read all of it before starting a video). " +
        "TOOL GROUPS: edit = run_script (ONE C# script against the Sparky API; one undo step; rolled back completely on any error; times are seconds), history, playback; " +
        "look = screenshot_frame, screenshot_strip (many frames in one picture), motion_report (flags static / invisible / off-screen / clipped / overlapping clips), screenshot_window, list_windows; " +
        "hear = listen (the mix, a range or single clips), analyze_audio (tempo, beats, loudness); " +
        "make pictures = create_image / preview_image (JSON shapes), create_html_image / preview_html (HTML + CSS), generate_ai_image; " +
        "make 3D = create_model / preview_model, build_scene, scene_report, get_skeleton, preview_pose, check_z_fighting; make looks = preview_effect / create_effect, preview_transition / create_transition, create_particle (read get_creator_guide first; preview several directions before creating); " +
        "make sound = generate_speech, design_voice, list_tts_voices, transcribe_audio (captions); roto = roto (native SAM-MT rotoscoping on Video/Image clips); fonts = search_fonts, install_font (needs an editor restart before text can use it), remove_font, list_text_fonts, show_fonts_panel; " +
        "project = new_project, open_project, save_project, export_video; hands (only if enabled) = mouse_click, mouse_drag, mouse_scroll, key_press, type_text. " +
        "WORK LIKE THIS: plan the shots with times -> make sound first (narration sets the timing) -> make pictures -> assemble in one script -> animate in a second script (every move eased) -> polish in a third -> " +
        "after EVERY edit check with describe_project, screenshot_strip, motion_report and listen, fix, and only then save_project and export_video. Never guess a name or claim a result you have not looked at. " +
        "Some things have no script call (placing a particle preset, masks, roto, the record panel): the playbook says how to do them with the hands tools or to tell the user.";

    public static McpServer? Instance { get; private set; }

    private readonly McpOptions _options;
    private readonly McpTools _tools;
    private readonly CancellationTokenSource _cts = new();
    private HttpListener? _listener;

    private McpServer(McpOptions options)
    {
        _options = options;
        _tools = new McpTools(options);
    }

    /// <summary>Called once at startup (UI thread). Starts the server by default unless disabled via --no-mcp / SPARKY_MCP=0. Never throws.</summary>
    public static void StartIfRequested(string[]? args)
    {
        McpOptions options = McpOptions.Parse(args);
        if (!options.Enabled || Instance != null)
            return;

        try
        {
            var server = new McpServer(options);
            server.Start();
            Instance = server;
        }
        catch (Exception ex)
        {
            Log($"The MCP server could not start on port {options.Port}: {ex.Message}");
        }
    }

    public void Stop()
    {
        try
        {
            _cts.Cancel();
            _listener?.Stop();
            _listener?.Close();
        }
        catch (Exception)
        {
            // shutting down anyway
        }
    }

    internal static void Log(string message)
    {
        try
        {
            SparkyLogger.Log(message, "MCP", "Mcp");
        }
        catch (Exception)
        {
            // the log window may not exist (yet)
        }
        System.Diagnostics.Debug.WriteLine("[MCP] " + message);
    }

    // ---------------------------------------------------------------- listener

    private void Start()
    {
        // "localhost" too (clients that resolve it to ::1 still reach us), then plain 127.0.0.1 alone if the system refuses the name without admin rights
        string[][] prefixSets =
        [
            [$"http://127.0.0.1:{_options.Port}/", $"http://localhost:{_options.Port}/"],
            [$"http://127.0.0.1:{_options.Port}/"],
        ];

        Exception? last = null;
        foreach (string[] prefixes in prefixSets)
        {
            var listener = new HttpListener();
            foreach (string prefix in prefixes)
                listener.Prefixes.Add(prefix);
            try
            {
                listener.Start();
                _listener = listener;
                break;
            }
            catch (Exception ex)
            {
                last = ex;
                try { listener.Close(); } catch (Exception) { }
            }
        }

        if (_listener == null)
            throw last ?? new InvalidOperationException("no listener could be opened");

        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
        _ = Task.Run(AcceptLoopAsync);

        string extras = $" [{_options.Mode.ToString().ToLowerInvariant()}]" + (_options.AllowInput ? ", mouse/keyboard tools ON" : string.Empty) + (_options.Token != null ? ", token required" : string.Empty);
        Log($"MCP server listening on http://127.0.0.1:{_options.Port}/mcp{extras}");
    }

    private async Task AcceptLoopAsync()
    {
        HttpListener listener = _listener!;
        while (!_cts.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception) when (_cts.IsCancellationRequested || !listener.IsListening)
            {
                break;
            }
            catch (Exception ex)
            {
                Log("Accepting a request failed: " + ex.Message);
                await Task.Delay(100);
                continue;
            }

            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;
        HttpListenerResponse response = context.Response;
        try
        {
            if (!HostAllowed(request) || !OriginAllowed(request))
            {
                await ReplyTextAsync(response, 403, "Forbidden");
                return;
            }

            if (_options.Token != null && !TokenMatches(request))
            {
                response.AddHeader("WWW-Authenticate", "Bearer");
                await ReplyTextAsync(response, 401, "Unauthorized");
                return;
            }

            string path = request.Url?.AbsolutePath ?? "/";
            if (path != "/" && path != "/mcp" && path != "/mcp/")
            {
                await ReplyTextAsync(response, 404, "Not found. The MCP endpoint is /mcp");
                return;
            }

            if (request.HttpMethod != "POST")
            {
                // GET would be the optional server-sent-events stream, which this server does not offer
                response.AddHeader("Allow", "POST");
                await ReplyTextAsync(response, 405, "Use POST");
                return;
            }

            if (request.ContentType == null || !request.ContentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            {
                await ReplyTextAsync(response, 415, "Content-Type must be application/json");
                return;
            }

            if (request.ContentLength64 > MaxBodyBytes)
            {
                await ReplyTextAsync(response, 413, "Request too large");
                return;
            }

            string body = await ReadBodyAsync(request);
            JToken message;
            try
            {
                message = JToken.Parse(body);
            }
            catch (JsonReaderException)
            {
                await ReplyJsonAsync(response, Error(null, -32700, "Parse error"));
                return;
            }

            JToken? reply = await DispatchAsync(message);
            if (reply == null)
            {
                // notifications and client responses get no answer body
                response.StatusCode = 202;
                response.ContentLength64 = 0;
                response.Close();
                return;
            }

            await ReplyJsonAsync(response, reply);
        }
        catch (Exception ex)
        {
            Log("A request failed: " + ex.Message);
            try { await ReplyTextAsync(response, 500, "Internal error"); } catch (Exception) { }
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest request)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.InputStream.ReadAsync(chunk, 0, chunk.Length)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBodyBytes)
                throw new InvalidOperationException("The request is too large.");
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static async Task ReplyTextAsync(HttpListenerResponse response, int status, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        response.StatusCode = status;
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        response.Close();
    }

    private static async Task ReplyJsonAsync(HttpListenerResponse response, JToken json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json.ToString(Formatting.None));
        response.StatusCode = 200;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        response.Close();
    }

    // ---------------------------------------------------------------- request checks

    private static bool IsLoopbackName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "[::1]" || host == "::1";

    private static bool HostAllowed(HttpListenerRequest request)
    {
        string host = request.UserHostName ?? string.Empty;
        int colon = host.LastIndexOf(':');
        if (colon > 0 && !host.EndsWith("]", StringComparison.Ordinal))
            host = host.Substring(0, colon);
        return IsLoopbackName(host);
    }

    private static bool OriginAllowed(HttpListenerRequest request)
    {
        string? origin = request.Headers["Origin"];
        if (string.IsNullOrEmpty(origin))
            return true; // programs (not browsers) send no Origin
        return Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) && IsLoopbackName(uri.Host);
    }

    private bool TokenMatches(HttpListenerRequest request)
    {
        string header = request.Headers["Authorization"] ?? string.Empty;
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        byte[] given = Encoding.UTF8.GetBytes(header.Substring(prefix.Length).Trim());
        byte[] expected = Encoding.UTF8.GetBytes(_options.Token ?? string.Empty);
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }

    // ---------------------------------------------------------------- JSON-RPC

    private static JObject Result(JToken? id, JToken result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone() ?? JValue.CreateNull(),
        ["result"] = result,
    };

    private static JObject Error(JToken? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone() ?? JValue.CreateNull(),
        ["error"] = new JObject { ["code"] = code, ["message"] = message },
    };

    private async Task<JToken?> DispatchAsync(JToken message)
    {
        if (message is JArray batch)
        {
            var replies = new JArray();
            foreach (JToken item in batch)
            {
                JToken? one = await HandleMessageAsync(item);
                if (one != null)
                    replies.Add(one);
            }
            return replies.Count == 0 ? null : replies;
        }
        return await HandleMessageAsync(message);
    }

    private async Task<JToken?> HandleMessageAsync(JToken token)
    {
        if (token is not JObject message)
            return Error(null, -32600, "Invalid Request");

        JToken? id = message["id"];
        bool isRequest = id != null && id.Type != JTokenType.Null;
        string? method = message["method"]?.Type == JTokenType.String ? (string?)message["method"] : null;

        if (method == null)
        {
            // an answer from the client to something we asked: nothing to do (this server asks nothing)
            if (message["result"] != null || message["error"] != null)
                return null;
            return Error(id, -32600, "Invalid Request");
        }

        try
        {
            if (method == "tools/call")
                return isRequest ? await CallToolAsync(id, message["params"] as JObject) : null;

            JObject? result = method switch
            {
                "initialize" => Initialize(message["params"] as JObject),
                "ping" => new JObject(),
                "tools/list" => new JObject { ["tools"] = _tools.ListJson() },
                "resources/list" => new JObject { ["resources"] = new JArray() },
                "prompts/list" => new JObject { ["prompts"] = new JArray() },
                _ => null,
            };

            if (result != null)
                return isRequest ? Result(id, result) : null;

            if (method.StartsWith("notifications/", StringComparison.Ordinal) || !isRequest)
                return null;
            return Error(id, -32601, "Method not found: " + method);
        }
        catch (Exception ex)
        {
            return isRequest ? Error(id, -32603, ex.Message) : null;
        }
    }

    private JObject Initialize(JObject? parameters)
    {
        string requested = parameters?["protocolVersion"]?.Type == JTokenType.String ? (string)parameters["protocolVersion"]! : string.Empty;
        string version = SupportedProtocolVersions.Contains(requested) ? requested : SupportedProtocolVersions[0];
        return new JObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JObject { ["tools"] = new JObject { ["listChanged"] = false } },
            ["serverInfo"] = new JObject { ["name"] = ServerName, ["version"] = ServerVersion },
            ["instructions"] = _options.Mode == McpMode.Simple ? SimpleInstructions : Instructions,
        };
    }

    private async Task<JToken> CallToolAsync(JToken? id, JObject? parameters)
    {
        string? name = parameters?["name"]?.Type == JTokenType.String ? (string?)parameters["name"] : null;
        JObject arguments = parameters?["arguments"] as JObject ?? new JObject();
        if (string.IsNullOrEmpty(name) || !_tools.Has(name))
            return Error(id, -32602, "Unknown tool: " + name);

        McpResult outcome = await _tools.CallAsync(name, arguments, _cts.Token);
        return Result(id, outcome.ToJson());
    }
}
