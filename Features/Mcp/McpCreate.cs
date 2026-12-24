namespace SparkyEdit.Mcp;

using Avalonia.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Mcp.Creator;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using AssetPlacement = global::SparkyEdit.TimelinePanel.Features.AssetPlacement;

/// <summary>
/// The "make new things" tools of the MCP server: the AI writes a shader effect, a transition, a particle preset or a 3D model, and it appears in the editor's own panels
/// (Effects, Transitions, Particles, Assets) ready to use, and is kept on disk for the next start. Each tool checks its work and sends back a picture, so the AI can iterate.
/// <list type="bullet">
/// <item>effects and transitions: HLSL is registered live (<c>EffectLibrary.UpsertRuntime</c>), drawn by the same GPU renderer the cards use, and rolled back when it does not compile;</item>
/// <item>particles: a <c>.spparticle</c> file in the user's folder, then the library reads its folder again;</item>
/// <item>models: a JSON description (see <see cref="ModelBuilder"/>) becomes a .glb file that is imported like any model file.</item>
/// </list>
/// Everything that touches the editor runs on the UI thread. These tools never edit the timeline: the AI does that with run_script, as before.
/// </summary>
internal static class McpCreate
{
    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9_-]{0,47}$", RegexOptions.Compiled);

    public static string ModelFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SparkyEdit", "MCP Models");

    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static void Register(McpTools tools)
    {
        tools.AddExternal("get_creator_guide",
            "READ THIS BEFORE create_effect / create_transition / create_particle / create_model / preview_model / create_image / preview_image. The contract of the HLSL (what the shader receives, how parameters arrive, examples), the " +
            "particle preset format, and the full model description language (box, sphere, cylinder, capsule, torus, extrude, lathe, mesh, groups, repeat / instances, mirror) with a keyboard example, and the 2D picture language (shapes, text, gradients, shadows, defs, repeat) of create_image.",
            """{ "type": "object", "properties": {} }""",
            (_, _) => Task.FromResult(McpResult.Text(CreatorGuide.Text)));

        tools.AddExternal("create_effect",
            "Makes a NEW picture effect from HLSL and adds it to the Effects panel (kept for next time, usable on any clip with clip.Effect(\"<id>\").Set(...) in run_script). " +
            "The shader is compiled by the real renderer and drawn on a sample picture at three moments: you get the picture back, or the compile error (and nothing is added). " +
            "Calling it again with the same id replaces your own effect, so iterate until it looks right. Does not touch the timeline. Read get_creator_guide first.",
            EffectSchema(previewOnly: false),
            (a, ct) => RunGated(() => CreateEffectAsync(a), ct));

        tools.AddExternal("preview_effect",
            "Draws an effect from HLSL WITHOUT adding or saving anything (same arguments as create_effect; id and description are optional). Use it to try 3 or 4 genuinely different directions cheaply, " +
            "then call create_effect for the best one. Pass \"preview\" to look at motion (up to 24 moments), on a portrait, a city, a cut-out with transparency, an image asset or a clip of the project, " +
            "with your own parameter values, and \"compare\" to put built-in effects under it as rows. The text under the picture says what kind of shader it is, a cost hint and whether it visibly animates. Read get_creator_guide first.",
            EffectSchema(previewOnly: true),
            (a, ct) => RunGated(() => CreateEffectAsync(a, previewOnly: true), ct));

        tools.AddExternal("create_transition",
            "Makes a NEW transition between two clips from HLSL and adds it to the Transitions panel (kept for next time). It is drawn by the real renderer between two sample pictures at five moments; " +
            "you get the picture back, or the compile error (and nothing is added). Same id again replaces your own transition. Read get_creator_guide first.",
            TransitionSchema(previewOnly: false),
            (a, ct) => RunGated(() => CreateTransitionAsync(a), ct));

        tools.AddExternal("preview_transition",
            "Draws a transition from HLSL WITHOUT adding or saving anything (same arguments as create_transition; id and description are optional). Use it to try several directions, then create_transition for the best one. " +
            "Pass \"preview\" to choose the two pictures (source = the leaving picture, sourceB = the arriving one: sample, portrait, city, alpha, asset:<name> or clip:<id>), the number of moments (up to 24), " +
            "parameter values and the size, and \"compare\" to put built-in transitions under it as rows, so you can check it is not a copy. Read get_creator_guide first.",
            TransitionSchema(previewOnly: true),
            (a, ct) => RunGated(() => CreateTransitionAsync(a, previewOnly: true), ct));

        tools.AddExternal("list_effect_textures",
            "Lists the image sets an effect or transition can read (leaks, burns, dust, grain, lensdirt, bokeh, noise, bluenoise, LUTs ...) with a contact sheet so you can choose with your eyes. " +
            "Pass \"folder\" to see every image of one set, numbered by slice. Use a set in create_effect / create_transition / preview_* with \"textures\": [ { \"name\": \"leak\", \"from\": \"builtin:leaks\" } ] (the HLSL then has SPARKY_TEX_LEAK); " +
            "your own pictures work too (from: asset:<name>, image:<name made by create_image>, file:<absolute path>). Read get_creator_guide (TEXTURES) first.",
            """{ "type": "object", "properties": { "folder": { "type": "string", "description": "Optional: one set name (for example leaks) to see all its images." } } }""",
            (a, _) => Task.FromResult(EffectTextureSources.ListTextures(Args.Str(a, "folder"))),
            readOnly: true);

        tools.AddExternal("create_particle",
            "Makes a NEW particle preset (a button in the Particles panel, kept for next time) from a settings object. Start from an existing preset with \"extends\" (for example fire, smoke, snow, sparks, explosion) " +
            "and change what you need. Unknown setting names are reported. Read get_creator_guide for the settings.",
            """
            {
              "type": "object",
              "properties": {
                "id": { "type": "string", "description": "Lower case letters, digits, - and _ (max 48)." },
                "name": { "type": "string" },
                "category": { "type": "string", "description": "Group of the button (default \"Custom\")." },
                "description": { "type": "string", "description": "REQUIRED. What the preset looks like and when to use it, in one or two plain sentences." },
                "extends": { "type": "string", "description": "Id or name of the preset to start from." },
                "settings": { "type": "object", "description": "Particle settings, e.g. { \"shape\": \"Ring\", \"launch\": \"Outward\", \"rate\": 200, \"colorStart\": \"#FFD35A\", \"additive\": true }." }
              },
              "required": ["id", "name", "description", "settings"]
            }
            """,
            (a, ct) => RunGated(() => CreateParticleAsync(a), ct));

        tools.AddExternal("preview_model",
            "Builds a 3D model from a JSON description and returns pictures of it from several sides (3/4, front, right, top by default) WITHOUT adding anything to the project. " +
            "Use it to design: describe, look, fix, repeat; then call create_model with the same description. Also reports size, triangles and mistakes in the description. Read get_creator_guide first.",
            ModelSchema(withViews: true),
            (a, ct) => RunGated(() => PreviewModelAsync(a), ct));

        tools.AddExternal("create_model",
            "Builds a 3D model from a JSON description and adds it to the project's asset panel as a normal 3D model (a file in Documents\\SparkyEdit\\MCP Models). " +
            "Put it on the timeline afterwards with run_script: Sparky.Timeline.AddClip(Sparky.Assets.Find(\"<name>\"), track, start). If a model with that name exists and no clip uses it, it is replaced; " +
            "otherwise the new one gets a number after its name. Returns pictures of the result. Read get_creator_guide first.",
            ModelSchema(withViews: false),
            (a, ct) => RunGated(() => CreateModelAsync(a), ct));

        McpScene.Register(tools);
        McpImage.Register(tools);
        McpAiImage.Register(tools);
        McpAudio.Register(tools);
        McpListen.Register(tools);
        McpMotion.Register(tools);
        McpBeats.Register(tools);
        McpFonts.Register(tools);
        McpSketchfab.Register(tools);
        McpWebImages.Register(tools);
    }

    /// <summary>The <c>preview</c> and <c>compare</c> arguments of the four preview-capable tools (VFX Unlock, Stage 02), as schema properties.</summary>
    private static JObject PreviewProperties() => JObject.Parse("""
        {
          "preview": {
            "type": "object",
            "description": "Optional. How to look at the result; without it you get the fixed pictures of old. { source: 'sample'|'portrait'|'city'|'alpha'|'clip:<clip id>'|'asset:<asset name>' (default sample; alpha = a cut-out with transparency), sourceB (transitions: the arriving picture), frames: 3..24 moments (default 12), times: explicit moments (effect: seconds 0..5, transition: progress 0..1), params: { key: value } to preview with instead of the defaults (effects: the keys listed in the reply or 'strength'; transitions: the parameter name or p0..p3), size: 'small'|'medium' (medium = twice as large cells), layout: 'grid'|'strip' }.",
            "properties": {
              "source": { "type": "string" },
              "sourceB": { "type": "string" },
              "frames": { "type": "integer" },
              "times": { "type": "array", "items": { "type": "number" } },
              "params": { "type": "object" },
              "size": { "type": "string" },
              "layout": { "type": "string" }
            }
          },
          "compare": {
            "type": "array",
            "description": "Optional: ids of up to 3 built-in effects / transitions drawn at their defaults as extra rows under yours, to check yours is not a near copy (with this the sheet shows at most as many moments as fit one row).",
            "items": { "type": "string" }
          }
        }
        """);

    private static string EffectSchema(bool previewOnly)
    {
        JObject o = JObject.Parse("""
            {
              "type": "object",
              "properties": {
                "id": { "type": "string", "description": "Lower case letters, digits, - and _ (max 48). Also what run_script uses: clip.Effect('my_glow')." },
                "name": { "type": "string", "description": "Name on the card in the Effects panel." },
                "category": { "type": "string", "description": "Group in the panel (default 'Custom')." },
                "description": { "type": "string", "description": "REQUIRED. What the effect does and when to use it, in one or two plain sentences, and what its params do. Future AI sessions read this in get_catalog to know the effect exists." },
                "hlsl": { "type": "string", "description": "HLSL that defines float4 Effect(EffectInput e) (and any helper functions)." },
                "passes": { "type": "array", "description": "Optional, makes the effect MULTI PASS (real bloom, anamorphic streaks, lens blur, glass: get_creator_guide, MULTI PASS). Up to 8 passes, each { name, entry, scale (0.0625..1, relative to the effect's size), input ('source' or an EARLIER pass), extra (up to 3 earlier pass names), format ('rgba16f' default | 'r11g11b10f' for opaque blur pyramids) }. The hlsl then has NO Effect function: one float4 Entry(EffectInput e) per pass. Inside a pass Fetch(uv) = its input, FetchPass(SPARKY_PASS_<NAME>, uv) = an extra, PassTexel() = one texel of the pass's own texture. The LAST pass is the effect's output. Intermediates keep values above 1.0 (HDR).", "items": { "type": "object" } },
                "textures": { "type": "array", "description": "Optional images the shader can read (max 4). Each { name, from }: from = 'builtin:<set>' (a whole built-in set: leaks, burns, dust, grain, lensdirt, bokeh, noise, bluenoise, luts, paper), 'builtin:luts/tealorange.cube' (one file of a set), 'asset:<image asset name>', 'image:<picture made by create_image / create_html_image>' or 'file:<absolute path>'. The HLSL then has SPARKY_TEX_<NAME> (name in upper case): read it with FxTexLod / FxTexAutoLod and the Sp texture helpers (get_creator_guide, TEXTURES). Optional per entry: kind (images|lut|hdr), channels (1|4), srgb, gain, maxSize. list_effect_textures shows the built-in sets with pictures.", "items": { "type": "object" } },
                "params": {
                  "type": "array",
                  "description": "Sliders etc. for the Effect Controls panel, in the order the shader reads them (e.values.x, .y, .z, .w, then e.values2 ...). Each: { name, type: slider|number|checkbox|dropdown|color|point, default, min, max, step, unit, choices }.",
                  "items": { "type": "object" }
                }
              },
              "required": ["id", "name", "description", "hlsl"]
            }
            """);
        return FinishSchema(o, previewOnly);
    }

    private static string TransitionSchema(bool previewOnly)
    {
        JObject o = JObject.Parse("""
            {
              "type": "object",
              "properties": {
                "id": { "type": "string", "description": "Lower case letters, digits, - and _ (max 48)." },
                "name": { "type": "string" },
                "category": { "type": "string", "description": "Default 'Custom'." },
                "description": { "type": "string", "description": "REQUIRED. What the transition looks like and when to use it, in one or two plain sentences. Future AI sessions read this in get_catalog." },
                "mode": { "type": "string", "enum": ["layer", "pair", "scene"], "description": "'layer' (default): per-clip HLSL float4 Transition(TransitionInput t). 'pair': ONE pass seeing both clips (FetchFrom / FetchTo) with float4 Transition(PairInput t). 'scene': Stage 11 3D mini-scene built from a C# template ('template' argument) using SceneTransitionContext (ctx, Mesh.*, BakePhysics). Prefer 'pair' for 2D mixes and 'scene' for true 3D transitions (cube, page curl, shatter, fly-through, fold)." },
                "hlsl": { "type": "string", "description": "Required for mode 'layer' or 'pair': HLSL defining float4 Transition(TransitionInput t) or float4 Transition(PairInput t)." },
                "template": { "type": "string", "description": "Required for mode 'scene': sandboxed C# template using ctx (SceneTransitionContext), Mesh (Plane, Grid, CubeFaces, VoronoiShards), SceneEase, and System.Numerics. See get_creator_guide (SCENE TRANSITIONS)." },
                "textures": { "type": "array", "description": "Optional images the shader can read (max 4). Each { name, from }: from = 'builtin:<set>' (a whole built-in set: leaks, burns, dust, grain, lensdirt, bokeh, noise, bluenoise, luts, paper), 'builtin:luts/tealorange.cube' (one file of a set), 'asset:<image asset name>', 'image:<picture made by create_image / create_html_image>' or 'file:<absolute path>'. The HLSL then has SPARKY_TEX_<NAME> (name in upper case): read it with FxTexLod / FxTexAutoLod and the Sp texture helpers (get_creator_guide, TEXTURES). Optional per entry: kind (images|lut|hdr), channels (1|4), srgb, gain, maxSize. list_effect_textures shows the built-in sets with pictures.", "items": { "type": "object" } },
                "params": { "type": "array", "description": "{ name, type: slider|number|checkbox|dropdown, default, min, max, step, unit, choices }. Layer mode: at most 4, they arrive as t.values.x .y .z .w. Pair / Scene mode: at most 15 (scene templates read them with ctx.Param(index, fallback)).", "items": { "type": "object" } }
              },
              "required": ["id", "name", "description"]
            }
            """);
        return FinishSchema(o, previewOnly, requireHlslOnPreview: false);
    }

    /// <summary>Adds the preview properties; for a preview-only tool nothing but the shader (or scene template) is required (nothing is kept, so no id, name or description).</summary>
    private static string FinishSchema(JObject schema, bool previewOnly, bool requireHlslOnPreview = true)
    {
        var props = (JObject)schema["properties"]!;
        foreach (JProperty extra in PreviewProperties().Properties())
            props[extra.Name] = extra.Value;
        if (previewOnly)
        {
            schema["required"] = requireHlslOnPreview ? new JArray("hlsl") : new JArray();
            props["id"]!["description"] = "Ignored: a preview never keeps anything.";
            props["description"]!["description"] = "Optional for a preview (required by create_*).";
        }
        return schema.ToString(Formatting.None);
    }

    private static string ModelSchema(bool withViews) =>
        """
        {
          "type": "object",
          "properties": {
            "spec": {
              "type": "object",
              "description": "{ \"name\": \"Keyboard\", \"parts\": [ { \"type\": \"box\", \"size\": [15, 0.8, 5.5], \"bevel\": 0.2, \"color\": \"#2b2d33\" }, ... ] }. Part types: box, sphere, cylinder, cone, capsule, torus, plane, extrude, lathe, mesh, group. Every part may have position, rotation (degrees), scale, color, opacity, pivot, children, repeat, instances, mirror. See get_creator_guide."
            }
        """
        + (withViews
            ? """
              ,
                  "views": { "type": "array", "description": "Optional: your own camera angles as [rotationX, rotationY, rotationZ] in degrees, up to 6. Default: 3/4, front, right, top.", "items": { "type": "array", "items": { "type": "number" } } },
                  "cell": { "type": "integer", "description": "Pixels per view (default 360, 128-640)." }
              """
            : "")
        + """
          },
          "required": ["spec"]
        }
        """;

    /// <summary>One creating tool at a time (they all use the one preview renderer and the library registers).</summary>
    internal static async Task<McpResult> RunGated(Func<Task<McpResult>> work, CancellationToken ct)
    {
        if (!await Gate.WaitAsync(TimeSpan.FromSeconds(60), ct))
            return McpResult.Error("Another create / preview call is still running. Try again in a moment.");
        try
        {
            return await work();
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<T> OnUi<T>(Func<T> work) => await Dispatcher.UIThread.InvokeAsync<T>(work);

    internal static async Task<T> OnUiAsync<T>(Func<Task<T>> work) => await Dispatcher.UIThread.InvokeAsync<T>(work);

    // ------------------------------------------------------------------ shared: reading the arguments

    private static string? CleanId(JObject a, out string? problem)
    {
        problem = null;
        string id = (Args.Str(a, "id") ?? string.Empty).Trim().ToLowerInvariant().Replace(' ', '-');
        if (!IdPattern.IsMatch(id))
        {
            problem = "id has to be 1 to 48 characters: lower case letters, digits, - and _ (it starts with a letter or digit), e.g. \"neon-pulse\".";
            return null;
        }
        return id;
    }

    /// <summary>Models sometimes send an object as a string, or params as a string: accept both.</summary>
    private static JToken? Json(JObject a, string key)
    {
        JToken? t = a[key];
        if (t is { Type: JTokenType.String })
        {
            try
            {
                return JToken.Parse((string)t!);
            }
            catch (JsonException)
            {
                return t;
            }
        }
        return t;
    }

    private static JObject Definition(JObject a, string id, string shaderKey, out string? problem)
    {
        problem = null;
        string name = (Args.Str(a, "name") ?? id).Trim();
        string hlsl = Args.Str(a, "hlsl") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(hlsl))
            problem = "hlsl is empty.";

        var def = new JObject
        {
            ["id"] = id,
            ["name"] = name.Length > 0 ? name : id,
            ["description"] = Args.Str(a, "description") ?? string.Empty,
            ["category"] = string.IsNullOrWhiteSpace(Args.Str(a, "category")) ? "Custom" : Args.Str(a, "category")!.Trim(),
            [shaderKey] = hlsl.Replace("\r\n", "\n"),
        };

        JToken? p = Json(a, "params");
        if (p is JArray arr)
            def["params"] = arr;
        else if (p != null && p.Type != JTokenType.Null)
            problem ??= "params has to be an array of { name, type, default, min, max } objects.";
        return def;
    }

    /// <summary>
    /// After a create / preview with a <c>"textures"</c> argument: a preview takes its copies back, a failed create takes back the copies it made in a folder that was new, and a successful one says what each
    /// texture is and which macro reads it (and warns about one the HLSL never reads).
    /// </summary>
    private static McpResult FinishTextures(McpResult result, EffectTextureSources.Materialized tex, string id, string runtimeRoot, bool folderExisted, bool previewOnly, string hlsl)
    {
        if (tex.Textures.Count == 0)
            return result;
        if (previewOnly || (result.IsError && !folderExisted))
            EffectTextureSources.DeleteFolder(runtimeRoot, id);
        if (result.IsError)
            return result;

        var sb = new StringBuilder();
        sb.AppendLine("Textures (" + (previewOnly ? "used for this preview only" : "saved with the " + (runtimeRoot.Contains("Transitions") ? "transition" : "effect")) + "):");
        foreach (string note in tex.Notes)
            sb.AppendLine("  " + note);
        foreach (JToken t in tex.Textures)
        {
            string name = (string?)t["name"] ?? string.Empty;
            string macro = "SPARKY_TEX_" + name.ToUpperInvariant();
            if (!hlsl.Contains(macro, StringComparison.Ordinal))
                sb.AppendLine($"Warning: the texture '{name}' is declared but the HLSL never reads {macro}.");
        }
        return result.AddText(sb.ToString().TrimEnd());
    }

    private static string DescribeParams(IEnumerable<(string Key, string Name, string Kind, string Detail)> rows)
    {
        var sb = new StringBuilder();
        foreach ((string key, string name, string kind, string detail) in rows)
            sb.AppendLine($"  {key}  \"{name}\"  {kind}  {detail}");
        return sb.ToString().TrimEnd();
    }

    internal static string Num(double d) => d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ pictures

    /// <summary>Frames side by side (BGRA, all the same size) as one PNG.</summary>
    private static byte[] Strip(List<byte[]> frames, int width, int height, int perRow)
    {
        int cols = Math.Min(perRow, frames.Count);
        int rows = (frames.Count + cols - 1) / cols;
        int outW = cols * width + (cols - 1) * 4;
        int outH = rows * height + (rows - 1) * 4;
        var rgb = new byte[outW * outH * 3];
        Array.Fill(rgb, (byte)0x30);

        for (int f = 0; f < frames.Count; f++)
        {
            int ox = (f % cols) * (width + 4);
            int oy = (f / cols) * (height + 4);
            byte[] src = frames[f];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int s = (y * width + x) * 4;
                    int d = ((oy + y) * outW + ox + x) * 3;
                    byte alpha = src[s + 3];
                    // over a checker (so a see-through result is visible as such)
                    int checker = (((x >> 3) + (y >> 3)) & 1) == 0 ? 0x50 : 0x70;
                    rgb[d] = (byte)((src[s + 2] * alpha + checker * (255 - alpha)) / 255);
                    rgb[d + 1] = (byte)((src[s + 1] * alpha + checker * (255 - alpha)) / 255);
                    rgb[d + 2] = (byte)((src[s] * alpha + checker * (255 - alpha)) / 255);
                }
            }
        }
        return Png.EncodeRgb(rgb, outW, outH);
    }

    // ------------------------------------------------------------------ effects

    /// <summary>For the Script panel (<c>Sparky.Effects.Create</c>): the same checked create as the MCP tool (compiles the shader, rolls back on error, saves to AppData).</summary>
    internal static Task<McpResult> CreateEffectForScript(JObject a) => CreateEffectAsync(a, keepInProject: true);

    /// <summary>For the Script panel (<c>Sparky.Transitions.Create</c>).</summary>
    internal static Task<McpResult> CreateTransitionForScript(JObject a) => CreateTransitionAsync(a, keepInProject: true);

    private const string TempEffectId = "preview-tmp";
    private const string TempTransitionId = "preview-tmp";

    private static async Task<McpResult> CreateEffectAsync(JObject a, bool keepInProject = false, bool previewOnly = false)
    {
        if (previewOnly)
        {
            a = (JObject)a.DeepClone();
            a["id"] = TempEffectId; // never the caller's id: a preview must not touch (or be refused because of) a real effect
            if (string.IsNullOrWhiteSpace((string?)a["description"]))
                a["description"] = "Temporary preview, never saved.";
            if (string.IsNullOrWhiteSpace((string?)a["name"]))
                a["name"] = "Preview";
        }

        string? id = CleanId(a, out string? idProblem);
        if (id == null)
            return McpResult.Error(idProblem!);
        if (!previewOnly && string.IsNullOrWhiteSpace((string?)a["description"]))
            return McpResult.Error("\"description\" is required: say in one or two plain sentences what it does and when to use it. Future AI sessions read it in get_catalog to know it exists.");
        JObject def = Definition(a, id, "shaderSource", out string? problem);
        if (problem != null)
            return McpResult.Error(problem);
        string hlsl = (string)def["shaderSource"]!;
        // Stage 06: "passes" makes it a MULTI PASS effect: no Effect function, every pass names its own entry. EffectLibrary.Parse checks the table and names the offending pass.
        JToken? passesArg = Json(a, "passes");
        if (passesArg is JArray { Count: > 0 })
            def["passes"] = passesArg;
        else if (passesArg != null && passesArg.Type != JTokenType.Null && passesArg is not JArray)
            return McpResult.Error("\"passes\" has to be an array of { name, entry, scale, input, extra, format } objects (get_creator_guide, MULTI PASS).");
        if (def["passes"] == null && !Regex.IsMatch(hlsl, @"\bfloat4\s+Effect\s*\("))
            return McpResult.Error("The HLSL has to define float4 Effect(EffectInput e) (or the effect lists \"passes\": one float4 Entry(EffectInput e) per pass). See get_creator_guide for the contract and an example.");

        PreviewOptions? options = PreviewOptions.Parse(a, transition: false, out string? optionProblem);
        if (options == null)
            return McpResult.Error(optionProblem!);

        double[] progress = options.IsDefault ? [0.0, 0.5, 1.0] : options.Resolve(EffectPreviewRenderer.Seconds).Select(t => t / EffectPreviewRenderer.Seconds).ToArray();
        progress = ThinForCompare(progress, options, EffectPreviewRenderer.Width);

        IReadOnlyList<PreviewPicture>? pictures = null;
        string pictureText = "the built-in sample landscape";
        if (!options.IsDefault)
        {
            (pictures, string? loadError, pictureText) = await PreviewPictures.LoadAsync(options.Source, progress, EffectPreviewRenderer.Width * options.Scale);
            if (loadError != null)
                return McpResult.Error(loadError);
        }

        // textures (Stage 04): built-in sets are named, everything else is copied to Effects\AI\<id>\<name>\ and the saved definition names that relative folder
        string runtimeRoot = EffectLibrary.RuntimeFolder;
        bool folderExisted = Directory.Exists(Path.Combine(runtimeRoot, id));
        (EffectTextureSources.Materialized? tex, string? texProblem) = await EffectTextureSources.MaterializeAsync(Json(a, "textures"), id, runtimeRoot);
        if (tex == null)
            return McpResult.Error(texProblem!);
        if (tex.Textures.Count > 0)
            def["textures"] = tex.Textures;

        McpResult made = await OnUi(() => CreateEffectOnUi(id, def, keepInProject, options, progress, pictures, pictureText, previewOnly));
        return FinishTextures(made, tex, id, runtimeRoot, folderExisted, previewOnly, hlsl);
    }

    private static McpResult CreateEffectOnUi(string id, JObject def, bool keepInProject, PreviewOptions options, double[] progress, IReadOnlyList<PreviewPicture>? pictures, string pictureText, bool previewOnly)
    {
        ShaderEffectDefinition made;
        ShaderEffectDefinition? previous;
        try
        {
            made = EffectLibrary.UpsertRuntime(def, out previous);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or JsonException or IOException)
        {
            return McpResult.Error((previewOnly ? "The effect could not be previewed: " : "The effect was not added: ") + ex.Message);
        }

        try
        {
            return CreateEffectRegistered(id, def, made, previous, keepInProject, options, progress, pictures, pictureText, previewOnly);
        }
        finally
        {
            // A preview leaves nothing behind: the temporary effect is taken out again whatever happened
            if (previewOnly)
                EffectLibrary.RevertRuntime(id, null);
        }
    }

    private static McpResult CreateEffectRegistered(string id, JObject def, ShaderEffectDefinition made, ShaderEffectDefinition? previous, bool keepInProject, PreviewOptions options, double[] progress, IReadOnlyList<PreviewPicture>? pictures, string pictureText, bool previewOnly)
    {
        var warnings = new List<string>();
        int wanted = def["params"] is JArray pa ? pa.Count : 0;
        if (made.Params.Count < wanted)
            warnings.Add($"{wanted - made.Params.Count} parameter(s) did not fit: an effect has room for {ShaderEffectDefinition.MaxParamFloats} floats (slider 1, point 2, colour 4) and the later ones were left out.");

        // preview.params: the keys have to exist (a misspelt key would silently preview the defaults)
        Dictionary<string, double[]> values = new(StringComparer.Ordinal);
        foreach ((string key, double[] v) in options.Params)
        {
            string? real = ResolveEffectKey(made, key);
            if (real == null)
            {
                EffectLibrary.RevertRuntime(id, previous);
                string keys = string.Join(", ", made.Params.Select(p => p.Key));
                return McpResult.Error($"preview.params has the key '{key}', but this effect has no such parameter. Its keys: {(keys.Length > 0 ? keys : "none")} (and \"strength\").");
            }
            values[real] = v;
        }

        ShaderDiagnostics.Forget("effect", id);
        var frames = new List<byte[]>();
        var frameMs = new List<double>();
        var compareRows = new List<(string Id, List<byte[]> Frames)>();
        string? renderFailure = null;
        int cellW = EffectPreviewRenderer.Width * options.Scale, cellH = EffectPreviewRenderer.Height * options.Scale;
        if (!OperatingSystem.IsWindows())
        {
            renderFailure = "effect previews need Windows";
        }
        else
        {
            EffectPreviewRenderer preview = EffectPreviewRenderer.Instance;
            for (int i = 0; i < progress.Length; i++)
            {
                byte[]? bgra = null;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                bool ok;
                if (options.IsDefault)
                {
                    ok = preview.TryRender(made, progress[i], ref bgra);
                    renderFailure = ok ? null : preview.Error ?? "the preview renderer could not draw";
                }
                else
                {
                    ok = preview.TryRenderCustom(made, progress[i], PictureFor(pictures, i), values, options.Scale, ref bgra, out renderFailure);
                }
                if (!ok || bgra == null)
                {
                    renderFailure ??= "the preview renderer could not draw";
                    break;
                }
                frameMs.Add(System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                frames.Add(bgra);
            }

            // compare: the same moments of built-in effects (at their defaults, on the same picture), so the AI sees whether its look is a copy
            if (renderFailure == null && !options.IsDefault)
            {
                foreach (string other in options.Compare)
                {
                    ShaderEffectDefinition? builtIn = EffectLibrary.FindById(other);
                    if (builtIn == null || builtIn.IsAudio)
                    {
                        warnings.Add($"compare: there is no picture effect with the id '{other}' (ids are listed by get_catalog); that row was left out.");
                        continue;
                    }
                    List<byte[]>? row = new();
                    for (int i = 0; i < progress.Length; i++)
                    {
                        byte[]? bgra = null;
                        if (!preview.TryRenderCustom(builtIn, progress[i], PictureFor(pictures, i), new Dictionary<string, double[]>(), options.Scale, ref bgra, out string? rowError) || bgra == null)
                        {
                            warnings.Add($"compare: '{other}' could not be drawn: {rowError}");
                            row = null;
                            break;
                        }
                        row.Add(bgra);
                    }
                    if (row != null)
                        compareRows.Add((other, row));
                }
            }
        }

        string? compileError = ShaderDiagnostics.Take("effect", id);
        if (compileError != null)
        {
            EffectLibrary.RevertRuntime(id, previous);
            return McpResult.Error(
                "The shader did NOT compile, so the effect was not " + (previewOnly ? "previewed" : "added") + (previous != null && !previewOnly ? " (your earlier version of it is still in place)" : string.Empty) + ".\n" +
                "Compiler message (line numbers count the host's own header lines too; look at the quoted code):\n" + compileError.Trim() +
                "\n\nCommon causes: a missing semicolon or type, 'float' vs 'float2' mixed up, a helper function used before it is declared, a name that is already used by the host (EffectInput, Fetch, Effect), " +
                "a parameter read from e.values that does not exist, a name that starts with Sp (reserved for the standard library).");
        }

        var text = new StringBuilder();
        if (previewOnly)
        {
            text.AppendLine($"Preview of '{made.Name}': nothing was added to the Effects panel or saved. Call create_effect with the same arguments to keep it.");
        }
        else
        {
            string saved;
            try
            {
                if (keepInProject)
                {
                    // A script-made effect belongs to the open project: it is saved in the project file (Documents), not in AppData
                    EffectLibrary.MarkProjectCustom(id);
                    saved = "the project file (it is saved with the project)";
                }
                else
                {
                    saved = EffectLibrary.PersistRuntime(def);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                saved = "(not saved to disk: " + ex.Message + "; it works until the editor is closed)";
            }

            text.AppendLine(keepInProject ? $"Custom effect '{made.Name}' (id \"{id}\", category \"{made.Category}\") is made and saved in {saved}. It is not in the built-in list of the Effects panel: it is in its Library (the books icon beside the magnifier)." : $"Effect '{made.Name}' (id \"{id}\") is in the Effects panel under \"{made.Category}\" and saved to {saved}.");
            text.AppendLine(previous != null ? "It replaced your earlier version of this id." : "It is new.");
        }
        text.AppendLine();
        text.AppendLine("Parameters (besides the automatic \"Strength\"):");
        text.AppendLine(made.Params.Count == 0
            ? "  none"
            : DescribeParams(made.Params.Select(p => (p.Key, p.Name, p.Kind.ToString().ToLowerInvariant(), $"default {string.Join(",", p.Default.Select(Num))}, range {Num(p.Min)}..{Num(p.Max)}, floats {p.Offset}..{p.Offset + p.Count - 1}"))));
        if (!previewOnly)
        {
            text.AppendLine();
            text.AppendLine($"Use it: run_script  ->  clip.Effect(\"{id}\").Set(\"{(made.Params.Count > 0 ? made.Params[0].Key : "strength")}\", value);  (creates it on the clip the first time you set something).");
        }
        foreach (string w in warnings)
            text.AppendLine("Warning: " + w);

        McpResult result = McpResult.Text(text.ToString().TrimEnd());
        if (frames.Count > 0)
        {
            string source = (string)def["shaderSource"]!;
            if (options.IsDefault)
            {
                result.AddText("Preview on a sample landscape at the start, middle and end of a 5 second clip, with the parameters at their defaults:");
                result.AddImage(Strip(frames, EffectPreviewRenderer.Width, EffectPreviewRenderer.Height, 3));
            }
            else
            {
                string valueText = values.Count == 0 ? "the parameters at their defaults" : "parameters " + string.Join(", ", values.Select(kv => kv.Key + "=" + string.Join("/", kv.Value.Select(Num))));
                result.AddText($"Preview on {pictureText}: {frames.Count} moments from {Num(progress[0] * EffectPreviewRenderer.Seconds)} s to {Num(progress[^1] * EffectPreviewRenderer.Seconds)} s of a {Num(EffectPreviewRenderer.Seconds)} s clip, {valueText}." +
                    (compareRows.Count > 0 ? " Rows from the top: yours, then " + string.Join(", ", compareRows.Select(r => r.Id)) + " (built-in, at their defaults)." : string.Empty));
                var labels = progress.Select(p => Num(p * EffectPreviewRenderer.Seconds) + "s").ToArray();
                result.AddImage(Sheet(frames, compareRows.Select(r => r.Frames).ToList(), cellW, cellH, labels, options));
            }

            double[] steps = PreviewPictures.MotionScores(frames);
            var notes = new List<string>
            {
                PreviewAnalysis.Classify(source),
                PreviewAnalysis.Animation(steps, PreviewPictures.SpreadFromFirst(frames), PreviewAnalysis.ReadsTime(source), frames.Count),
            };
            if (source.Contains("sparky:backdrop", StringComparison.Ordinal))
                notes.Add("Backdrop: this effect reads the picture UNDER its layer (sparky:backdrop). The preview puts it on a rounded panel (soft alpha) in the middle of the frame, over the preview picture, so look at the panel: " +
                          "the picture inside it is the effect, the picture around it is the plain backdrop. In a project put the effect LAST in the layer's list; it shows the plain layer on an adjustment layer, inside a transition and with a blend mode.");
            result.AddText(PreviewAnalysis.Report("picture effect", source, Median(frameMs), frames.Count, cellW, cellH, notes));
        }
        else
        {
            result.AddText("Not checked: " + renderFailure + ". Apply it to a clip and use screenshot_frame; a shader that does not compile leaves the clip unchanged and is reported in the editor's log window.");
        }
        return result;
    }

    /// <summary>The key of the parameter the caller means: an exact key, the same ignoring case and spaces, or "strength".</summary>
    private static string? ResolveEffectKey(ShaderEffectDefinition made, string key)
    {
        string wanted = key.Replace(" ", string.Empty).Replace("_", string.Empty);
        if (wanted.Equals("strength", StringComparison.OrdinalIgnoreCase) || key == ShaderEffectDefinition.StrengthKey)
            return ShaderEffectDefinition.StrengthKey;
        foreach (ShaderEffectParam p in made.Params)
        {
            if (p.Key == key || p.Key.Replace(" ", string.Empty).Replace("_", string.Empty).Equals(wanted, StringComparison.OrdinalIgnoreCase)
                || p.Name.Replace(" ", string.Empty).Equals(wanted, StringComparison.OrdinalIgnoreCase))
                return p.Key;
        }
        return null;
    }

    private static PreviewPicture? PictureFor(IReadOnlyList<PreviewPicture>? pictures, int frame) =>
        pictures == null || pictures.Count == 0 ? null : pictures[Math.Min(frame, pictures.Count - 1)];

    private static double Median(List<double> values)
    {
        if (values.Count == 0)
            return 0;
        double[] sorted = values.OrderBy(v => v).ToArray();
        return sorted[sorted.Length / 2];
    }

    /// <summary>With compare rows every row has the same moments in the same columns, so they must fit one row of the sheet: take evenly spread ones when there are more.</summary>
    private static double[] ThinForCompare(double[] moments, PreviewOptions options, int baseCellWidth)
    {
        if (options.IsDefault || options.Compare.Count == 0)
            return moments;
        int fit = Math.Max(1, (PreviewOptions.MaxSheetWidth - 4) / (baseCellWidth * options.Scale + 4));
        if (moments.Length <= fit)
            return moments;
        var thin = new double[fit];
        for (int i = 0; i < fit; i++)
            thin[i] = moments[(int)Math.Round(i * (moments.Length - 1) / (double)Math.Max(1, fit - 1))];
        return thin;
    }

    /// <summary>
    /// The contact sheet: every moment of the new look in a grid (or one strip), each cell labelled with its time, then one row per compared built-in.
    /// With compare rows every row is one line of the sheet (same moments, same columns).
    /// </summary>
    private static byte[] Sheet(List<byte[]> frames, List<List<byte[]>> compareRows, int cellW, int cellH, string[] labels, PreviewOptions options)
    {
        int columns = compareRows.Count > 0 ? frames.Count : options.Columns(frames.Count, cellW);
        var cells = new List<StripCell>(frames.Count * (1 + compareRows.Count));
        for (int i = 0; i < frames.Count; i++)
            cells.Add(ToCell(frames[i], cellW, cellH, labels[i]));
        foreach (List<byte[]> row in compareRows)
        {
            for (int i = 0; i < row.Count; i++)
                cells.Add(ToCell(row[i], cellW, cellH, labels[i]));
        }
        byte[] rgb = StripComposer.Compose(cells, columns, out int w, out int h);
        return Png.EncodeRgb(rgb, w, h);
    }

    /// <summary>One BGRA cell over the same checker the plain strips use (a see-through result shows as such).</summary>
    private static StripCell ToCell(byte[] bgra, int w, int h, string label)
    {
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int s = (y * w + x) * 4, d = (y * w + x) * 3;
                byte alpha = bgra[s + 3];
                int checker = (((x >> 3) + (y >> 3)) & 1) == 0 ? 0x50 : 0x70;
                rgb[d] = (byte)((bgra[s + 2] * alpha + checker * (255 - alpha)) / 255);
                rgb[d + 1] = (byte)((bgra[s + 1] * alpha + checker * (255 - alpha)) / 255);
                rgb[d + 2] = (byte)((bgra[s] * alpha + checker * (255 - alpha)) / 255);
            }
        }
        return new StripCell(rgb, w, h, label);
    }

    // ------------------------------------------------------------------ transitions

    private static async Task<McpResult> CreateTransitionAsync(JObject a, bool keepInProject = false, bool previewOnly = false)
    {
        if (previewOnly)
        {
            a = (JObject)a.DeepClone();
            a["id"] = TempTransitionId;
            if (string.IsNullOrWhiteSpace((string?)a["description"]))
                a["description"] = "Temporary preview, never saved.";
            if (string.IsNullOrWhiteSpace((string?)a["name"]))
                a["name"] = "Preview";
        }

        string? id = CleanId(a, out string? idProblem);
        if (id == null)
            return McpResult.Error(idProblem!);
        if (!previewOnly && string.IsNullOrWhiteSpace((string?)a["description"]))
            return McpResult.Error("\"description\" is required: say in one or two plain sentences what it does and when to use it. Future AI sessions read it in get_catalog to know it exists.");
        string modeNorm = (Args.Str(a, "mode") ?? "layer").Trim().ToLowerInvariant();
        JObject def;
        string hlsl = string.Empty;
        if (modeNorm == "scene")
        {
            string? template = Args.Str(a, "template") ?? Args.Str(a, "templateSource");
            if (string.IsNullOrWhiteSpace(template))
                return McpResult.Error("mode \"scene\" requires a \"template\" (C# source using ctx / Mesh / SceneEase). See get_creator_guide (SCENE TRANSITIONS).");
            string? compileErr = SparkyEdit.SceneTransitions.SceneTransitionCompiler.Validate(template);
            if (compileErr != null)
                return McpResult.Error("The 3D scene transition template failed to compile:\n" + compileErr);
            def = new JObject
            {
                ["id"] = id,
                ["name"] = Args.Str(a, "name") ?? id,
                ["category"] = Args.Str(a, "category") ?? "3D",
                ["description"] = Args.Str(a, "description") ?? string.Empty,
                ["mode"] = "scene",
                ["templateSource"] = template,
            };
            if (Json(a, "params") is JArray pArr)
                def["params"] = pArr;
        }
        else
        {
            def = Definition(a, id, "shaderSource", out string? problem);
            if (problem != null)
                return McpResult.Error(problem);
            hlsl = (string)def["shaderSource"]!;
            if (Args.Str(a, "mode") is { Length: > 0 } modeArg)
                def["mode"] = modeArg.Trim().ToLowerInvariant(); // "layer" (default) or "pair": TransitionLibrary.Parse validates it and the entry point that goes with it
            if (!Regex.IsMatch(hlsl, @"\bfloat4\s+Transition\s*\("))
                return McpResult.Error("The HLSL has to define float4 Transition(TransitionInput t) (mode layer) or float4 Transition(PairInput t) (mode pair). See get_creator_guide for the contract and an example.");
        }

        PreviewOptions? options = PreviewOptions.Parse(a, transition: true, out string? optionProblem);
        if (options == null)
            return McpResult.Error(optionProblem!);

        double[] progress = options.IsDefault ? [0.0, 0.25, 0.5, 0.75, 1.0] : options.Resolve(1.0);
        progress = ThinForCompare(progress, options, TransitionPreviewRenderer.Width);

        IReadOnlyList<PreviewPicture>? picturesA = null, picturesB = null;
        string textA = "the built-in blue \"A\" picture", textB = "the built-in orange \"B\" picture";
        if (!options.IsDefault)
        {
            int loadWidth = TransitionPreviewRenderer.Width * options.Scale;
            (picturesA, string? errorA, textA) = await PreviewPictures.LoadAsync(options.Source, progress, loadWidth);
            if (errorA != null)
                return McpResult.Error(errorA);
            if (options.SourceB != null)
            {
                (picturesB, string? errorB, textB) = await PreviewPictures.LoadAsync(options.SourceB, progress, loadWidth);
                if (errorB != null)
                    return McpResult.Error(errorB);
            }
        }

        string runtimeRoot = TransitionLibrary.RuntimeFolder;
        bool folderExisted = Directory.Exists(Path.Combine(runtimeRoot, id));
        (EffectTextureSources.Materialized? tex, string? texProblem) = await EffectTextureSources.MaterializeAsync(Json(a, "textures"), id, runtimeRoot);
        if (tex == null)
            return McpResult.Error(texProblem!);
        if (tex.Textures.Count > 0)
            def["textures"] = tex.Textures;

        McpResult made = await OnUi(() => CreateTransitionOnUi(id, def, keepInProject, options, progress, picturesA, picturesB, textA, textB, previewOnly));
        return FinishTextures(made, tex, id, runtimeRoot, folderExisted, previewOnly, hlsl);
    }

    private static McpResult CreateTransitionOnUi(string id, JObject def, bool keepInProject, PreviewOptions options, double[] progress, IReadOnlyList<PreviewPicture>? picturesA, IReadOnlyList<PreviewPicture>? picturesB, string textA, string textB, bool previewOnly)
    {
        TransitionDefinition made;
        TransitionDefinition? previous;
        try
        {
            made = TransitionLibrary.UpsertRuntime(def, out previous);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or JsonException or IOException)
        {
            return McpResult.Error((previewOnly ? "The transition could not be previewed: " : "The transition was not added: ") + ex.Message);
        }

        try
        {
            return CreateTransitionRegistered(id, def, made, previous, keepInProject, options, progress, picturesA, picturesB, textA, textB, previewOnly);
        }
        finally
        {
            if (previewOnly)
                TransitionLibrary.RevertRuntime(id, null);
        }
    }

    private static McpResult CreateTransitionRegistered(string id, JObject def, TransitionDefinition made, TransitionDefinition? previous, bool keepInProject, PreviewOptions options, double[] progress, IReadOnlyList<PreviewPicture>? picturesA, IReadOnlyList<PreviewPicture>? picturesB, string textA, string textB, bool previewOnly)
    {
        // preview.params: by parameter name (any case, spaces ignored) or p0..p3
        float[]? values = null;
        if (options.Params.Count > 0)
        {
            values = (float[])made.DefaultParams.Clone();
            foreach ((string key, double[] v) in options.Params)
            {
                int index = ResolveTransitionIndex(made, key);
                if (index < 0)
                {
                    TransitionLibrary.RevertRuntime(id, previous);
                    string names = string.Join(", ", made.Params.Select((p, i) => $"\"{p.Name}\" (p{i})"));
                    return McpResult.Error($"preview.params has the key '{key}', but this transition has no such parameter. Its parameters: {(names.Length > 0 ? names : "none")}.");
                }
                values[index] = made.Params[index].Constrain(v[0]);
            }
        }

        ShaderDiagnostics.Forget("transition", id);
        var frames = new List<byte[]>();
        var frameMs = new List<double>();
        var compareRows = new List<(string Id, List<byte[]> Frames)>();
        var warnings = new List<string>();
        if (def["params"] is JArray askedParams && askedParams.Count > made.Params.Count)
            warnings.Add($"{askedParams.Count - made.Params.Count} parameter(s) were left out: a {made.Mode.ToString().ToLowerInvariant()} transition has room for {TransitionDefinition.ParamLimit(made.Mode)}.");
        string? renderFailure = null;
        int cellW = TransitionPreviewRenderer.Width * options.Scale, cellH = TransitionPreviewRenderer.Height * options.Scale;
        if (!OperatingSystem.IsWindows())
        {
            renderFailure = "transition previews need Windows";
        }
        else
        {
            TransitionPreviewRenderer preview = TransitionPreviewRenderer.Instance;
            for (int i = 0; i < progress.Length; i++)
            {
                byte[]? bgra = null;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                bool ok;
                if (options.IsDefault)
                {
                    ok = preview.TryRender(made, progress[i], ref bgra);
                    renderFailure = ok ? null : preview.Error ?? "the preview renderer could not draw";
                }
                else
                {
                    ok = preview.TryRenderCustom(made, progress[i], PictureFor(picturesA, i), PictureFor(picturesB, i), values, options.Scale, ref bgra, out renderFailure);
                }
                if (!ok || bgra == null)
                {
                    renderFailure ??= "the preview renderer could not draw";
                    break;
                }
                frameMs.Add(System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                frames.Add(bgra);
            }

            if (renderFailure == null && !options.IsDefault)
            {
                foreach (string other in options.Compare)
                {
                    TransitionDefinition? builtIn = TransitionLibrary.Find(other);
                    if (builtIn == null || builtIn.IsAudio)
                    {
                        warnings.Add($"compare: there is no picture transition with the id '{other}' (ids are listed by get_catalog); that row was left out.");
                        continue;
                    }
                    List<byte[]>? row = new();
                    for (int i = 0; i < progress.Length; i++)
                    {
                        byte[]? bgra = null;
                        if (!preview.TryRenderCustom(builtIn, progress[i], PictureFor(picturesA, i), PictureFor(picturesB, i), null, options.Scale, ref bgra, out string? rowError) || bgra == null)
                        {
                            warnings.Add($"compare: '{other}' could not be drawn: {rowError}");
                            row = null;
                            break;
                        }
                        row.Add(bgra);
                    }
                    if (row != null)
                        compareRows.Add((other, row));
                }
            }
        }

        string? compileError = ShaderDiagnostics.Take("transition", id);
        if (compileError != null)
        {
            TransitionLibrary.RevertRuntime(id, previous);
            return McpResult.Error(
                "The shader did NOT compile, so the transition was not " + (previewOnly ? "previewed" : "added") + (previous != null && !previewOnly ? " (your earlier version of it is still in place)" : string.Empty) + ".\n" +
                "Compiler message (line numbers count the host's own header lines too):\n" + compileError.Trim() +
                "\n\nA name that starts with Sp is reserved for the standard library: do not define one.");
        }

        var text = new StringBuilder();
        if (previewOnly)
        {
            text.AppendLine($"Preview of '{made.Name}': nothing was added to the Transitions panel or saved. Call create_transition with the same arguments to keep it.");
        }
        else
        {
            string saved;
            try
            {
                if (keepInProject)
                {
                    TransitionLibrary.MarkProjectCustom(id);
                    saved = "the project file (it is saved with the project)";
                }
                else
                {
                    saved = TransitionLibrary.PersistRuntime(def);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                saved = "(not saved to disk: " + ex.Message + "; it works until the editor is closed)";
            }

            text.AppendLine(keepInProject ? $"Custom transition '{made.Name}' (id \"{id}\", category \"{made.Category}\") is made and saved in {saved}. It is not in the built-in list of the Transitions panel: it is in its Library (the books icon beside the magnifier)." : $"Transition '{made.Name}' (id \"{id}\") is in the Transitions panel under \"{made.Category}\" and saved to {saved}.");
            text.AppendLine(previous != null ? "It replaced your earlier version of this id." : "It is new.");
        }
        if (made.Params.Count > 0)
            text.AppendLine("Parameters (t.values.x, .y, .z, .w in this order): " + string.Join(", ", made.Params.Select((p, i) => $"{i}:{p.Name}")));
        if (!previewOnly)
            text.AppendLine($"Put it between two touching clips (same track, a.End == b.Start) with run_script:  Sparky.Transitions.Between(a, b, \"{id}\", seconds: 1);");
        foreach (string w in warnings)
            text.AppendLine("Warning: " + w);

        McpResult result = McpResult.Text(text.ToString().TrimEnd());
        if (frames.Count > 0)
        {
            string source = (string)def["shaderSource"]!;
            if (options.IsDefault)
            {
                result.AddText("Preview between two sample pictures at 0 %, 25 %, 50 %, 75 % and 100 % of the transition:");
                result.AddImage(Strip(frames, TransitionPreviewRenderer.Width, TransitionPreviewRenderer.Height, 5));
            }
            else
            {
                string valueText = options.Params.Count == 0 ? "the parameters at their defaults" : "parameters " + string.Join(", ", options.Params.Select(kv => kv.Key + "=" + Num(kv.Value[0])));
                result.AddText($"Preview from {textA} to {textB}: {frames.Count} moments from progress {Num(progress[0])} to {Num(progress[^1])}, {valueText}." +
                    (compareRows.Count > 0 ? " Rows from the top: yours, then " + string.Join(", ", compareRows.Select(r => r.Id)) + " (built-in, at their defaults)." : string.Empty));
                var labels = progress.Select(p => Num(p)).ToArray();
                result.AddImage(Sheet(frames, compareRows.Select(r => r.Frames).ToList(), cellW, cellH, labels, options));
            }

            double[] steps = PreviewPictures.MotionScores(frames);
            var notes = new List<string>
            {
                PreviewAnalysis.Animation(steps, PreviewPictures.SpreadFromFirst(frames), true, frames.Count),
                "A transition is judged on its middle: the first moment should equal the leaving picture and the last the arriving one.",
            };
            result.AddText(PreviewAnalysis.Report("transition (layer mode: it runs once per clip and changes that clip's alpha)", source, Median(frameMs), frames.Count, cellW, cellH, notes));
        }
        else
        {
            result.AddText("Not checked: " + renderFailure + ". Apply it between two clips and use screenshot_frame; a shader that does not compile plays as a cross dissolve and is reported in the log window.");
        }
        return result;
    }

    private static int ResolveTransitionIndex(TransitionDefinition made, string key)
    {
        string wanted = key.Replace(" ", string.Empty).Replace("_", string.Empty);
        if (wanted.Length is >= 2 and <= 4 && (wanted[0] is 'p' or 'P') && int.TryParse(wanted.AsSpan(1), out int pIndex) && pIndex >= 0 && pIndex < TransitionDefinition.MaxPairParams)
            return pIndex < made.Params.Count ? pIndex : -1; // p0..p127
        for (int i = 0; i < made.Params.Count; i++)
        {
            if (made.Params[i].Name.Replace(" ", string.Empty).Replace("_", string.Empty).Equals(wanted, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    // ------------------------------------------------------------------ particles

    private static async Task<McpResult> CreateParticleAsync(JObject a)
    {
        string? id = CleanId(a, out string? idProblem);
        if (id == null)
            return McpResult.Error(idProblem!);
        if (string.IsNullOrWhiteSpace((string?)a["description"]))
            return McpResult.Error("\"description\" is required: say in one or two plain sentences what it does and when to use it. Future AI sessions read it in get_catalog to know it exists.");

        if (Json(a, "settings") is not JObject settings)
            return McpResult.Error("settings has to be an object, e.g. { \"shape\": \"Disc\", \"rate\": 120, \"colorStart\": \"#FFD35A\" }.");

        string name = (Args.Str(a, "name") ?? id).Trim();
        var file = new JObject
        {
            ["id"] = id,
            ["name"] = name.Length > 0 ? name : id,
            ["description"] = Args.Str(a, "description") ?? string.Empty,
            ["category"] = string.IsNullOrWhiteSpace(Args.Str(a, "category")) ? "Custom" : Args.Str(a, "category")!.Trim(),
        };
        string? extends = Args.Str(a, "extends");
        if (!string.IsNullOrWhiteSpace(extends))
            file["extends"] = extends.Trim();
        file["settings"] = settings;

        return await OnUi(() =>
        {
            string folder = Path.Combine(ParticleLibrary.UserFolder, "AI");
            string path = Path.Combine(folder, id + ".spparticle");
            bool ours = File.Exists(path);
            if (!ours && ParticleLibrary.Find(id) != null)
                return McpResult.Error($"The id '{id}' is already used by another particle preset. Choose another id.");
            if (!string.IsNullOrWhiteSpace(extends) && ParticleLibrary.Find(extends) == null)
                return McpResult.Error($"There is no preset '{extends}' to extend. Presets: {string.Join(", ", ParticleLibrary.All.Select(p => p.Id).Take(60))}.");

            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PropertyInfo p in typeof(ParticleSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
                known.Add(p.Name);
            foreach (FieldInfo f in typeof(ParticleSettings).GetFields(BindingFlags.Public | BindingFlags.Instance))
                known.Add(f.Name);
            string[] unknown = settings.Properties().Select(p => p.Name).Where(n => known.Count > 0 && !known.Contains(n)).ToArray();

            string? previousText = ours ? File.ReadAllText(path) : null;
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(path, file.ToString(Formatting.Indented), new UTF8Encoding(false));
                ParticleLibrary.Reload();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return McpResult.Error("The preset could not be saved: " + ex.Message);
            }

            if (ParticleLibrary.Find(id) == null)
            {
                if (previousText != null)
                    File.WriteAllText(path, previousText, new UTF8Encoding(false));
                else
                    File.Delete(path);
                ParticleLibrary.Reload();
                return McpResult.Error("The editor did not accept the preset (see its log window for the reason). It was not added.");
            }

            var text = new StringBuilder();
            text.AppendLine($"Particle preset '{name}' (id \"{id}\") is in the Particles panel under \"{file["category"]}\" and saved to {path}.");
            if (unknown.Length > 0)
                text.AppendLine("Warning: these settings are not known and are ignored: " + string.Join(", ", unknown) + ". Names are in get_creator_guide.");
            text.AppendLine($"Add it to the timeline with run_script: Sparky.Timeline.AddParticle(\"{id}\", start: 0, duration: 5); then use screenshot_frame to see it.");
            return McpResult.Text(text.ToString().TrimEnd());
        });
    }

    // ------------------------------------------------------------------ models

    private static JObject? ReadSpec(JObject a, out string? problem)
    {
        problem = null;
        JToken? t = Json(a, "spec");
        if (t is JObject o)
            return o;
        problem = "spec has to be an object: { \"name\": \"...\", \"parts\": [ { \"type\": \"box\", \"size\": [1,1,1] } ] }. See get_creator_guide.";
        return null;
    }

    internal static readonly Vector3[] DefaultViews = [new(25, -35, 0), new(0, 0, 0), new(0, -90, 0), new(90, 0, 0)];

    internal static BuiltModel? TryBuild(JObject spec, out McpResult? error)
    {
        error = null;
        try
        {
            return ModelBuilder.Build(spec);
        }
        catch (ModelSpecException ex)
        {
            error = McpResult.Error("The model description has a problem: " + ex.Message);
        }
        return null;
    }

    internal static string Describe(BuiltModel m)
    {
        var sb = new StringBuilder();
        Vector3 s = m.Size;
        sb.AppendLine($"'{m.Name}': {m.Parts} parts, {m.Triangles:N0} triangles, {m.Materials} colour(s). Size {Num(s.X)} x {Num(s.Y)} x {Num(s.Z)} (x, y = up, z = toward the viewer); " +
                      $"from ({Num(m.Min.X)}, {Num(m.Min.Y)}, {Num(m.Min.Z)}) to ({Num(m.Max.X)}, {Num(m.Max.Y)}, {Num(m.Max.Z)}).");
        if (m.Textures > 0)
            sb.AppendLine($"{m.Textures} texture(s), {m.TextureBytes / 1024.0 / 1024.0:0.#} MB.");
        if (m.TopSurfaces.Count > 0)
            sb.AppendLine("Upward facing surfaces (height y, area): " + string.Join("; ", m.TopSurfaces.Select(t => $"y={Num(t.Y)} ({Num(t.Area)})")) + " - things can be put down there.");
        sb.AppendLine("Anchors (model coordinates): " + string.Join("; ", m.Anchors.Select(a => $"{a.Key} ({Num(a.Value.X)}, {Num(a.Value.Y)}, {Num(a.Value.Z)})")));
        foreach (string w in m.Warnings)
            sb.AppendLine("Warning: " + w);
        return sb.ToString().TrimEnd();
    }

    /// <summary>The model drawn from several sides by the editor's own software rasterizer, as one picture (views left to right, then down).</summary>
    private static byte[]? RenderViews(BuiltModel model, IReadOnlyList<Vector3> views, int cell, out string? error)
    {
        error = null;
        string temp = Path.Combine(Path.GetTempPath(), "sparkyedit-mcp-" + Guid.NewGuid().ToString("N") + ".glb");
        try
        {
            File.WriteAllBytes(temp, model.Glb);
            ModelData data = GltfLoader.Load(temp);

            return ComposeViews(data, views, cell);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            error = ex.Message;
            return null;
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>An already parsed model drawn from several sides by the editor's own software rasterizer, as one PNG (views left to right, then down).</summary>
    internal static byte[] ComposeViews(ModelData data, IReadOnlyList<Vector3> views, int cell)
    {
        int cols = views.Count <= 1 ? 1 : 2;
        int rows = (views.Count + cols - 1) / cols;
        int w = cols * cell, h = rows * cell;
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            byte shade = (byte)(0x58 + 0x18 * y / Math.Max(1, h - 1));
            for (int x = 0; x < w; x++)
            {
                int d = (y * w + x) * 3;
                rgb[d] = rgb[d + 1] = rgb[d + 2] = shade;
            }
        }

        for (int v = 0; v < views.Count; v++)
        {
            byte[] bgra = ModelRasterizer.Render(data, views[v], cell, perspective: true);
            int ox = (v % cols) * cell, oy = (v / cols) * cell;
            for (int y = 0; y < cell; y++)
            {
                for (int x = 0; x < cell; x++)
                {
                    int s = (y * cell + x) * 4;
                    int d = ((oy + y) * w + ox + x) * 3;
                    int alpha = bgra[s + 3];
                    rgb[d] = (byte)((bgra[s + 2] * alpha + rgb[d] * (255 - alpha)) / 255);
                    rgb[d + 1] = (byte)((bgra[s + 1] * alpha + rgb[d + 1] * (255 - alpha)) / 255);
                    rgb[d + 2] = (byte)((bgra[s] * alpha + rgb[d + 2] * (255 - alpha)) / 255);
                }
            }
        }
        return Png.EncodeRgb(rgb, w, h);
    }

    internal static List<Vector3> ReadViews(JObject a)
    {
        var list = new List<Vector3>();
        if (Json(a, "views") is JArray arr)
        {
            foreach (JToken t in arr.Take(6))
            {
                if (t is JArray { Count: >= 2 } v)
                    list.Add(new Vector3((float)(Args.Num(new JObject { ["n"] = v[0] }, "n") ?? 0), (float)(Args.Num(new JObject { ["n"] = v[1] }, "n") ?? 0), v.Count > 2 ? (float)(Args.Num(new JObject { ["n"] = v[2] }, "n") ?? 0) : 0f));
            }
        }
        return list.Count > 0 ? list : [.. DefaultViews];
    }

    private static async Task<McpResult> PreviewModelAsync(JObject a)
    {
        JObject? spec = ReadSpec(a, out string? problem);
        if (spec == null)
            return McpResult.Error(problem!);

        BuildOutcome model = await Task.Run(() =>
        {
            BuiltModel? m = TryBuild(spec, out McpResult? err);
            return m != null ? Ok(m) : new BuildOutcome(null, err);
        });
        if (model.Error != null)
            return model.Error;

        int cell = Math.Clamp(Args.Int(a, "cell") ?? 360, 128, 640);
        List<Vector3> views = ReadViews(a);
        byte[]? png = await Task.Run(() => RenderViews(model.Model!, views, cell, out _));
        string? renderError = null;
        if (png == null)
            await Task.Run(() => RenderViews(model.Model!, views, 128, out renderError));

        McpResult result = McpResult.Text(Describe(model.Model!));
        if (png != null)
            result.AddText("Views, left to right then down: " + string.Join("; ", views.Select(v => $"rotation ({Num(v.X)}, {Num(v.Y)}, {Num(v.Z)})")) + ". (Defaults: 3/4, front, right side, top.)").AddImage(png);
        else
            result.AddText("The picture could not be drawn: " + renderError);
        return result;
    }

    private sealed record BuildOutcome(BuiltModel? Model, McpResult? Error);

    internal sealed record ImportOutcome(ModelAsset? Asset, string? Problem, string Name);

    private static BuildOutcome Ok(BuiltModel m) => new(m, null);

    private static async Task<McpResult> CreateModelAsync(JObject a)
    {
        JObject? spec = ReadSpec(a, out string? problem);
        if (spec == null)
            return McpResult.Error(problem!);

        BuildOutcome outcome = await Task.Run(() =>
        {
            BuiltModel? m = TryBuild(spec, out McpResult? err);
            return m != null ? Ok(m) : new BuildOutcome(null, err);
        });
        if (outcome.Error != null)
            return outcome.Error;
        BuiltModel model = outcome.Model!;

        ImportOutcome imported = await ImportModelAsync(model);
        if (imported.Asset == null)
            return McpResult.Error(imported.Problem ?? "The model could not be added.");
        ModelAsset asset = imported.Asset;
        string finalName = imported.Name;

        var text = new StringBuilder();
        text.AppendLine($"Model added to the asset panel as \"{asset.Name}\" (asset #{asset.Id}); the file is {Path.Combine(ModelFolder, finalName + ".glb")}.");
        text.AppendLine(Describe(model));
        text.AppendLine($"Put it on the timeline: build_scene (several models at once, placed in metres) or run_script  ->  Sparky.Timeline.AddClip(Sparky.Assets.Get({asset.Id}), track: 1, start: 0);  then screenshot_frame.");

        McpResult result = McpResult.Text(text.ToString().TrimEnd());
        byte[]? png = await Task.Run(() => RenderViews(model, DefaultViews, 360, out _));
        if (png != null)
            result.AddText("Views: 3/4, front, right side, top.").AddImage(png);
        return result;
    }

    /// <summary>Writes the .glb into the MCP model folder and imports it as a model asset (replacing an unused model of the same name, else numbering the new one).</summary>
    internal static async Task<ImportOutcome> ImportModelAsync(BuiltModel model)
    {
        string baseName = SafeName(model.Name);
        return await OnUiAsync(async () =>
        {
            Directory.CreateDirectory(ModelFolder);

            string name = baseName;
            string path = Path.Combine(ModelFolder, name + ".glb");
            for (int n = 2; ; n++)
            {
                Asset? existing = AssetsApi.Pool().FirstOrDefault(x => x.SourcePath.Length > 0 && string.Equals(Path.GetFullPath(x.SourcePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                    break;
                if (!AssetPlacement.IsInUse(existing))
                {
                    AssetCore.Instance.Delete([existing]);
                    break;
                }
                name = baseName + " " + n;
                path = Path.Combine(ModelFolder, name + ".glb");
                if (n > 200)
                    return new ImportOutcome(null, "Too many versions of this model are in use on the timeline. Choose another name.", name);
            }

            File.WriteAllBytes(path, model.Glb);
            AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([path]);
            ModelAsset? made = loaded.Models.FirstOrDefault();
            return made == null ? new ImportOutcome(null, "The editor could not import the generated model file.", name) : new ImportOutcome(made, null, name);
        });
    }

    internal static string SafeName(string raw)
    {
        var sb = new StringBuilder();
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')
                sb.Append(c);
        }
        string name = sb.ToString().Trim();
        if (name.Length == 0)
            name = "AI model";
        return name.Length > 60 ? name[..60].Trim() : name;
    }
}
