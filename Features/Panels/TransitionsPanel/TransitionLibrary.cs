namespace SparkyEdit.TransitionsPanel;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.EffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

/// <summary>How the Transition Controls panel shows a parameter. The shader always receives a float: a checkbox is 0 / 1, a dropdown is the index of the chosen entry.</summary>
public enum TransitionParamKind
{
    /// <summary>A slider with a number field beside it (the default).</summary>
    Slider,

    /// <summary>Just a number field you can drag or type in.</summary>
    Number,

    /// <summary>On / off (0 / 1).</summary>
    Checkbox,

    /// <summary>One of <see cref="TransitionParam.Choices"/> (0, 1, 2 ...).</summary>
    Dropdown,
}

/// <summary>
/// One adjustable value of a shader transition (at most <see cref="TransitionDefinition.MaxParams"/> per transition; they reach the shader as <c>t.values</c>).
/// <paramref name="Step"/>: 0 = continuous, otherwise the value snaps to multiples of it from <paramref name="Min"/> (1 = whole numbers). Checkbox and dropdown are always whole numbers.
/// </summary>
public sealed record TransitionParam(
    string Name,
    float Default,
    float Min,
    float Max,
    TransitionParamKind Kind = TransitionParamKind.Slider,
    IReadOnlyList<string>? Choices = null,
    float Step = 0f,
    string Unit = ""
)
{
    /// <summary>The value brought into the range and onto the step (NaN / infinity: the default).</summary>
    public float Constrain(double value)
    {
        if (!double.IsFinite(value))
            return Default;
        double lo = Math.Min(Min, Max);
        double hi = Math.Max(Min, Max);
        double v = Math.Clamp(value, lo, hi);
        if (Step > 0f)
            v = Math.Clamp(lo + (Math.Round((v - lo) / Step) * Step), lo, hi);
        return (float)v;
    }
}

/// <summary>How a picture transition runs. <see cref="Layer"/> = per-clip HLSL shader; <see cref="Pair"/> = Stage 03 single-pass HLSL seeing both clips; <see cref="Scene"/> = Stage 11 3D mini-scene driven by a C# template.</summary>
public enum TransitionMode
{
    Layer,
    Pair,
    Scene,
}

/// <summary>
/// One transition the panel offers, described as data: HLSL that runs per pixel on the GPU (the contract is in <c>Native/SceneRenderer/Shaders/LayerShaders.h</c>,
/// kPSTransitionHead). EVERY transition is one <c>.sptrans</c> file (JSON, see <see cref="TransitionLibrary"/>) with its <c>.hlsl</c> in the <c>Transitions</c> folder,
/// the basic ones (cross dissolve, slide, zoom) included: no transition lives in code.
/// </summary>
public sealed class TransitionDefinition
{
    /// <summary>The base constant-buffer parameters of a LAYER transition (<c>t.values</c>) and the limit for AUDIO transitions.</summary>
    public const int MaxParams = 4;

    /// <summary>Floats one picture transition (layer, pair, or scene) can take IN TOTAL: 128. Keep in step with <c>kFxTotalFloats</c> (<c>SR_TransitionFloatLimit</c>).</summary>
    public const int TotalFloats = 128;

    /// <summary>The most parameters a picture transition can declare (all 128 slots).</summary>
    public const int MaxPairParams = TotalFloats;

    /// <summary>The parameter limit of a picture mode: 128 for layer, pair, and scene transitions.</summary>
    public static int ParamLimit(TransitionMode mode) => TotalFloats;

    /// <summary>Stable and unique: what a project saves to say which transition a clip uses. Never change it once projects exist.</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>
    /// What the transition looks like and when to use it, in plain words. REQUIRED (the compiler refuses a definition without one): the AI connected through MCP reads it in get_catalog,
    /// so a transition without it is one the AI does not know how to choose. A transition made with create_transition is refused without it; a .sptrans file without one is loaded but logged.
    /// </summary>
    public required string Description { get; init; }
    public string Category { get; init; } = "General";

    /// <summary>The HLSL text defining <c>float4 Transition(TransitionInput t)</c> (layer mode) or <c>float4 Transition(PairInput t)</c> (pair mode). Null for audio and scene transitions.</summary>
    public string? Shader { get; init; }

    /// <summary>Stage 11: the C# template source for a <c>"mode": "scene"</c> 3D transition (loaded from <c>"template"</c> or <c>"templateSource"</c>). Null for layer/pair/audio transitions.</summary>
    public string? Template { get; init; }

    /// <summary>
    /// The image sets the transition asks for (<c>"textures"</c> in the .sptrans, Stage 04: the same entries and the same parser as an effect, see <see cref="EffectImageSet"/>); at most 4. <see cref="Shader"/> already starts with the
    /// <c>#define SPARKY_TEX_NAME g_FxTexN</c> lines for them. Layer and pair transitions share the layer layout, so the renderer only has to have the sets uploaded (DiligentRenderer.RegisterTransition).
    /// </summary>
    public IReadOnlyList<EffectImageSet> ImageSets { get; init; } = [];

    /// <summary>The HLSL exactly as written (without the lines <see cref="Shader"/> gets for its image sets): what a project file stores.</summary>
    public string RawShader { get; init; } = string.Empty;

    /// <summary>"layer" (default, the original contract) or "pair" (Stage 03: both clips in one shader, see docs/pair-transitions.md).</summary>
    public TransitionMode Mode { get; init; } = TransitionMode.Layer;

    public IReadOnlyList<TransitionParam> Params { get; init; } = [];

    /// <summary>The renderer's index for this shader (>= 1, assigned by the library, only meaningful inside one run).</summary>
    public int ShaderIndex { get; init; }

    /// <summary>The .sptrans file it was read from (null for one that came from a project file).</summary>
    public string? SourcePath { get; init; }

    public bool IsShader => Shader != null;

    /// <summary>True for a Stage 11 3D scene transition (<c>"mode": "scene"</c> with a C# template).</summary>
    public bool IsScene => Mode == TransitionMode.Scene && !string.IsNullOrWhiteSpace(Template);

    /// <summary>
    /// A CUSTOM transition: not one of the files that ship next to the exe (made with <c>Sparky.Transitions.Create</c>, from the user's own folders, or brought by a project). Kept apart from the built-in ones:
    /// <see cref="TransitionLibrary.All"/> (what the Transitions panel shows) never contains them, they live in <see cref="TransitionLibrary.Custom"/> and are saved in the project file.
    /// </summary>
    public bool IsCustom => SourcePath == null || !SourcePath.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase);

    /// <summary>An audio transition ("kind": "audio" in the file): no shader, it plays on audio clips as gain curves (see <see cref="AudioTransitionMath"/>). Params: 0 = curve, 1 = hold (dip only).</summary>
    public bool IsAudio { get; init; }

    /// <summary>"crossfade" (default) or "dip" (one clip fades out, a stretch of silence, the other fades in). Only for audio transitions.</summary>
    public string AudioMode { get; init; } = AudioTransitionMath.Crossfade;

    /// <summary>The parameter values handed to the shader: four floats for a layer transition, 15 for a pair transition (unused ones are 0).</summary>
    public float[] DefaultParams { get; init; } = new float[MaxParams];

    /// <summary>The self-contained form stored in a project file, so it opens on a machine that does not have the .sptrans file.</summary>
    public string ToEmbeddedJson()
    {
        var o = new JObject
        {
            ["id"] = Id,
            ["name"] = Name,
            ["description"] = Description,
            ["category"] = Category,
            ["params"] = new JArray(Params.Select(ParamToJson)),
        };
        if (IsAudio)
        {
            o["kind"] = "audio";
            o["audioMode"] = AudioMode;
        }
        else if (IsScene)
        {
            o["mode"] = "scene";
            o["templateSource"] = Template;
        }
        else
        {
            if (Mode == TransitionMode.Pair)
                o["mode"] = "pair";
            o["shaderSource"] = RawShader.Length > 0 ? RawShader : Shader;
            if (ImageSets.Count > 0)
                o["textures"] = EffectImageSets.ToJson(ImageSets);
        }
        return o.ToString(Newtonsoft.Json.Formatting.None);
    }

    private static JObject ParamToJson(TransitionParam p)
    {
        var o = new JObject
        {
            ["name"] = p.Name,
            ["type"] = p.Kind.ToString().ToLowerInvariant(),
            ["default"] = p.Default,
            ["min"] = p.Min,
            ["max"] = p.Max,
        };
        if (p.Step > 0f)
            o["step"] = p.Step;
        if (p.Unit.Length > 0)
            o["unit"] = p.Unit;
        if (p.Choices != null)
            o["choices"] = new JArray(p.Choices);
        return o;
    }
}

/// <summary>
/// The transitions of the editor and the link between one and the <see cref="TransitionAsset"/> a timeline transition points at.
/// <para>
/// <b>Where they come from.</b> Every transition is a <c>*.sptrans</c> file, found (recursively, so sub folders such as <c>Transitions\Basic</c> or
/// <c>Transitions\Distort</c> are fine) in <c>Transitions\</c> next to the exe and in <c>%AppData%\SparkyEdit\Transitions</c>. Nothing is built in:
/// </para>
/// <code>
/// { "id": "glitch", "name": "Glitch", "description": "...", "category": "Distort",
///   "shader": "glitch.hlsl",                       // path relative to the .sptrans file (or "shaderSource": "...hlsl text...")
///   "params": [ { "name": "Intensity", "default": 0.7, "min": 0, "max": 1 }, ... ] }   // up to four
/// </code>
/// <para>
/// <b>Audio transitions</b> are files too: <c>"kind": "audio"</c> instead of a shader, optionally <c>"audioMode": "dip"</c>. They go on audio clips (a crossfade between two,
/// a fade in at the start of a clip, a fade out at its end). Their first param is the fade curve (a dropdown: constant power, constant gain, exponential, smooth), the second the hold of a dip.
/// </para>
/// <para>
/// A param can say how it is edited with "type": "slider" (default: slider + number), "number", "checkbox" (0 / 1) or "dropdown" (needs "choices": [...], the shader gets the index).
/// "step" (0 = continuous, 1 = whole numbers) and "unit" (e.g. "°") are optional.
/// </para>
/// <para>
/// A file that cannot be read is skipped and logged: one bad file never takes the others down. Two files with the same id: the first found wins.
/// A project stores the id (and, for shader transitions, a copy of the definition), see <c>SparkyMapper</c>.
/// </para>
/// </summary>
public static class TransitionLibrary
{
    private static readonly object Gate = new();
    private static readonly List<TransitionDefinition> Defs = [];
    private static volatile Dictionary<string, TransitionDefinition> _byId = new(StringComparer.Ordinal);
    private static int _nextShaderIndex = 1;

    /// <summary>The id of the transition "apply the default transition" uses (Transitions\Basic\crossdissolve.sptrans).</summary>
    public const string DefaultId = "crossdissolve";

    /// <summary>Raised (on any thread) when a transition was added or replaced while the program runs, so the Transitions panel can show its card.</summary>
    public static event Action? Changed;

    static TransitionLibrary()
    {
        foreach (string folder in Folders())
            LoadFolder(folder);
    }

    /// <summary>The transitions in the order the panel shows them: the Basic category first, then the others by category and name.</summary>
    public static IReadOnlyList<TransitionDefinition> All
    {
        get
        {
            lock (Gate)
                return [.. Defs.Where(d => !d.IsCustom).OrderBy(d => string.Equals(d.Category, "Basic", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(d => d.Category, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>The CUSTOM transitions, by category then name. They are not in <see cref="All"/>: the built-in list of the Transitions panel never shows them, its Library (the books icon beside the magnifier) does.</summary>
    public static IReadOnlyList<TransitionDefinition> Custom
    {
        get
        {
            lock (Gate)
                return [.. Defs.Where(d => d.IsCustom).OrderBy(d => d.Category, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>Every transition there is, built-in and custom. For lookups that must find any transition by name or renderer index; never for a list shown to the user.</summary>
    public static IReadOnlyList<TransitionDefinition> Every
    {
        get
        {
            lock (Gate)
                return [.. Defs];
        }
    }

    private static readonly HashSet<string> ProjectCustomIds = new(StringComparer.Ordinal);
    private static int _customRevision;

    /// <summary>Goes up whenever the user changed the custom transitions (made, replaced), so the project knows it has unsaved changes. Loading a project does not count.</summary>
    public static int CustomRevision => Volatile.Read(ref _customRevision);

    /// <summary>The transition belongs to the open project: it is saved in the project file and goes away when another project is opened.</summary>
    internal static void MarkProjectCustom(string id)
    {
        lock (Gate)
            ProjectCustomIds.Add(id);
    }

    /// <summary>The self-contained JSON of every custom shader transition, for the project file.</summary>
    public static IReadOnlyList<string> CustomEmbeddedJson() => [.. Custom.Select(d => d.ToEmbeddedJson())];

    /// <summary>Opening a project: the custom transitions of the project that was open go away, the ones saved in the new project come in. Built-in ones and ones in the user's own folders are never touched.</summary>
    public static void ReplaceProjectCustom(IEnumerable<string> json)
    {
        lock (Gate)
        {
            foreach (string id in ProjectCustomIds.ToList())
            {
                if (_byId.TryGetValue(id, out TransitionDefinition? old) && old.IsCustom)
                {
                    EffectImageSets.Release(old.ImageSets);
                    Defs.Remove(old);
                    var copy = new Dictionary<string, TransitionDefinition>(_byId, StringComparer.Ordinal);
                    copy.Remove(id);
                    _byId = copy;
                }
            }
            ProjectCustomIds.Clear();
        }

        foreach (string text in json)
        {
            try
            {
                JObject o = JObject.Parse(text);
                string? id = (string?)o["id"];
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                lock (Gate)
                {
                    if (_byId.TryGetValue(id, out TransitionDefinition? existing))
                    {
                        if (existing.IsCustom)
                            ProjectCustomIds.Add(id);
                        continue; // a built-in transition with this id wins
                    }
                    TransitionDefinition? def = Parse(o, baseFolder: RuntimeFolder, sourcePath: null);
                    if (def == null)
                        continue;
                    Add(def);
                    ProjectCustomIds.Add(id);
                }
            }
            catch (Exception ex)
            {
                SparkyLogger.Log($"A custom transition stored in the project could not be read: {ex.Message}", "Transitions");
            }
        }
        Changed?.Invoke();
    }

    /// <summary>What "apply the default transition" puts on the clips: the cross dissolve, or (when its file is missing) the first transition there is. Null when the Transitions folder is empty.</summary>
    public static TransitionDefinition? DefaultDefinition => Find(DefaultId) ?? All.FirstOrDefault();

    /// <summary>The id a project from before transition files means by a <see cref="TransitionKind"/> (those projects have no saved id): the lower case name, which is the id of the file that replaced it.</summary>
    private static string IdOfKind(TransitionKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>The id of the transition an asset stands for: the saved one, or (projects from before transition files) the one of its legacy <see cref="TransitionAsset.Kind"/>.</summary>
    public static string IdOf(TransitionAsset asset) => asset.TextPresetId is { } preset ? TextIdPrefix + preset : asset.DefinitionId ?? IdOfKind(asset.Kind);

    /// <summary>What <see cref="IdOf"/> puts before the preset id of a text transition, so it never equals the id of a picture / audio transition (and <see cref="Find"/> finds nothing for it).</summary>
    public const string TextIdPrefix = "text:";

    public static TransitionDefinition? Find(string id) => _byId.TryGetValue(id, out TransitionDefinition? d) ? d : null;

    /// <summary>The definition behind an asset; null when it names a transition this machine does not have (and the project did not carry it).</summary>
    public static TransitionDefinition? Resolve(TransitionAsset asset) => Find(IdOf(asset));

    /// <summary>The shader behind an asset, or null when it is unknown. Called every frame by the clip resolver: a dictionary read, no lock.</summary>
    /// <summary>The audio transition an asset stands for, or null when it is a picture (shader) transition.</summary>
    public static TransitionDefinition? AudioFor(TransitionAsset asset) => _byId.TryGetValue(IdOf(asset), out TransitionDefinition? d) && d.IsAudio ? d : null;

    public static TransitionDefinition? ShaderFor(TransitionAsset asset) => _byId.TryGetValue(IdOf(asset), out TransitionDefinition? d) && (d.IsShader || d.IsScene) ? d : null;

    /// <summary>A number in 0..1 that is the same for every frame of one timeline transition: the shader's random pattern is built from it.</summary>
    public static float SeedOf(int transitionId) => (float)((uint)transitionId * 2654435761u % 100003u / 100003.0);

    /// <summary>
    /// The project's asset for a transition: the one a transition of the project already uses (so a project holds one asset per transition, not one per use),
    /// otherwise a new one. The id is made when it is first needed, after the project is open, so it cannot clash with a loaded one.
    /// </summary>
    public static TransitionAsset AssetFor(TransitionDefinition definition)
    {
        foreach (Timeline timeline in TimelineEditor.Timeline.GetAll())
        {
            foreach (Transition transition in timeline.Transitions)
            {
                if (transition.Asset is TransitionAsset existing && IdOf(existing) == definition.Id)
                    return existing;
            }
        }

        return new TransitionAsset { Name = definition.Name, DefinitionId = definition.Id };
    }

    /// <summary>The project's asset for a text transition (the preset of the Text Effects panel it plays): shared by every transition of the project that plays that preset, like <see cref="AssetFor"/>.</summary>
    public static TransitionAsset AssetForText(SparkyEdit.TextEffectsPanel.TextEffectPreset preset)
    {
        foreach (Timeline timeline in TimelineEditor.Timeline.GetAll())
        {
            foreach (Transition transition in timeline.Transitions)
            {
                if (transition.Asset is TransitionAsset { TextPresetId: { } id } existing && string.Equals(id, preset.Id, StringComparison.Ordinal))
                    return existing;
            }
        }

        return new TransitionAsset { Name = preset.TransitionName, TextPresetId = preset.Id };
    }

    /// <summary>
    /// A project carries the shader transitions it uses. When this machine does not have that id (no .sptrans file for it) the embedded copy is added for this run, so the
    /// project plays the same everywhere. A transition the machine already has wins (the user's local file may be a newer version of it). Returns false when the text is unusable.
    /// </summary>
    public static bool RegisterEmbedded(string json)
    {
        try
        {
            JObject o = JObject.Parse(json);
            string? id = (string?)o["id"];
            if (string.IsNullOrWhiteSpace(id) || _byId.ContainsKey(id))
                return !string.IsNullOrWhiteSpace(id);

            TransitionDefinition? def = Parse(o, baseFolder: RuntimeFolder, sourcePath: null); // "./folder" entries of an AI made transition are relative to Transitions\AI
            if (def == null)
                return false;
            lock (Gate)
                Add(def);
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            SparkyLogger.Log($"A transition stored in the project could not be read: {ex.Message}", "Transitions");
            return false;
        }
    }

    // ------------------------------------------------------------------ transitions made while the program runs (the MCP server)

    /// <summary>Where transitions made while the program runs are kept: <c>%AppData%\SparkyEdit\Transitions\AI</c>. They are found again at the next start like any other .sptrans.</summary>
    public static string RuntimeFolder
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(string.IsNullOrEmpty(appData) ? AppContext.BaseDirectory : appData, "SparkyEdit", "Transitions", "AI");
        }
    }

    private static bool IsRuntimeOwned(TransitionDefinition def) =>
        def.SourcePath == null || def.SourcePath.StartsWith(RuntimeFolder, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Adds (or replaces) a shader transition while the program runs: <paramref name="o"/> is the content of a .sptrans with its HLSL in "shaderSource". Same rules as
    /// <c>EffectLibrary.UpsertRuntime</c>: only a transition made this way can be replaced, nothing is written until <see cref="PersistRuntime"/>, <see cref="RevertRuntime"/> undoes it.
    /// </summary>
    public static TransitionDefinition UpsertRuntime(JObject o, out TransitionDefinition? previous)
    {
        string? id = (string?)o["id"];
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("it needs an \"id\"");

        TransitionDefinition def = Parse(o, baseFolder: null, sourcePath: Path.Combine(RuntimeFolder, id + ".sptrans"), requireDescription: true)
            ?? throw new InvalidDataException("the transition could not be read");
        if (def.IsAudio)
            throw new InvalidDataException("audio transitions cannot be made this way");

        lock (Gate)
        {
            previous = _byId.TryGetValue(id, out TransitionDefinition? existing) ? existing : null;
            if (previous != null && !IsRuntimeOwned(previous))
                throw new InvalidOperationException($"The id '{id}' belongs to a transition that ships with the program or sits in the user's Transitions folder. Choose another id.");
            if (previous != null)
                Defs.Remove(previous);
            Add(def);
        }
        EffectImageSets.Release(previous?.ImageSets); // the new definition claimed its slots in Parse
        Interlocked.Increment(ref _customRevision);
        Changed?.Invoke();
        return def;
    }

    /// <summary>Undoes <see cref="UpsertRuntime"/>: the transition before it comes back, or the id disappears when there was none.</summary>
    public static void RevertRuntime(string id, TransitionDefinition? previous)
    {
        lock (Gate)
        {
            if (_byId.TryGetValue(id, out TransitionDefinition? current))
            {
                EffectImageSets.Release(current.ImageSets);
                Defs.Remove(current);
                var copy = new Dictionary<string, TransitionDefinition>(_byId, StringComparer.Ordinal);
                copy.Remove(id);
                _byId = copy;
            }
            if (previous != null)
            {
                EffectImageSets.Retain(previous.ImageSets);
                Add(previous);
            }
        }
        Changed?.Invoke();
    }

    /// <summary>Writes the transition to <see cref="RuntimeFolder"/> (<c>id.sptrans</c> and <c>id.hlsl</c> or <c>id.cs</c>). Returns the .sptrans path.</summary>
    public static string PersistRuntime(JObject o)
    {
        string id = (string?)o["id"] ?? throw new InvalidDataException("it needs an \"id\"");
        bool isScene = string.Equals(((string?)o["mode"])?.Trim(), "scene", StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(RuntimeFolder);

        var file = (JObject)o.DeepClone();
        if (isScene)
        {
            string template = (string?)o["templateSource"] ?? (string?)o["template"] ?? throw new InvalidDataException("it needs a \"templateSource\"");
            file.Remove("templateSource");
            file["template"] = id + ".cs";
            File.WriteAllText(Path.Combine(RuntimeFolder, id + ".cs"), template, new System.Text.UTF8Encoding(false));
        }
        else
        {
            string source = (string?)o["shaderSource"] ?? throw new InvalidDataException("it needs a \"shaderSource\"");
            file.Remove("shaderSource");
            file["shader"] = id + ".hlsl";
            File.WriteAllText(Path.Combine(RuntimeFolder, id + ".hlsl"), source, new System.Text.UTF8Encoding(false));
        }
        string path = Path.Combine(RuntimeFolder, id + ".sptrans");
        File.WriteAllText(path, file.ToString(Newtonsoft.Json.Formatting.Indented), new System.Text.UTF8Encoding(false));
        return path;
    }

    // ------------------------------------------------------------------ loading

    private static IEnumerable<string> Folders()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Transitions");
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
            yield return Path.Combine(appData, "SparkyEdit", "Transitions");
    }

    private static void LoadFolder(string folder)
    {
        if (!Directory.Exists(folder))
            return;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*.sptrans", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            SparkyLogger.Log($"Could not list the transitions folder '{folder}': {ex.Message}", "Transitions");
            return;
        }

        foreach (string file in files)
        {
            try
            {
                JObject o = JObject.Parse(File.ReadAllText(file));
                TransitionDefinition? def = Parse(o, Path.GetDirectoryName(file), file);
                if (def == null)
                    continue;
                if (_byId.ContainsKey(def.Id))
                {
                    SparkyLogger.Log($"'{file}': the id '{def.Id}' is already taken, file skipped.", "Transitions");
                    continue;
                }
                Add(def);
            }
            catch (Exception ex)
            {
                SparkyLogger.Log($"'{file}' skipped: {ex.Message}", "Transitions");
            }
        }
    }

    /// <summary>The entry point of a pair transition: <c>Transition(PairInput t)</c> (any spacing / parameter name).</summary>
    private static readonly System.Text.RegularExpressions.Regex PairEntry = new(@"\bTransition\s*\(\s*PairInput\s+\w+\s*\)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex LineComment = new(@"//[^\r\n]*", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static TransitionDefinition? Parse(JObject o, string? baseFolder, string? sourcePath, bool requireDescription = false)
    {
        string? id = (string?)o["id"];
        string? name = (string?)o["name"];
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("it needs an \"id\" and a \"name\"");

        bool audio = string.Equals((string?)o["kind"], "audio", StringComparison.OrdinalIgnoreCase);
        string modeText = ((string?)o["mode"] ?? "layer").Trim().ToLowerInvariant();
        if (modeText is not ("layer" or "pair" or "scene"))
            throw new InvalidDataException($"\"mode\" is \"{modeText}\": it has to be \"layer\" (the default), \"pair\", or \"scene\"");
        TransitionMode mode = modeText switch
        {
            "pair" => TransitionMode.Pair,
            "scene" => TransitionMode.Scene,
            _ => TransitionMode.Layer,
        };

        string? source = null;
        string? template = null;
        if (!audio && mode == TransitionMode.Scene)
        {
            template = (string?)o["templateSource"];
            if (template == null && (string?)o["template"] is { Length: > 0 } templateFile)
            {
                if (baseFolder == null)
                    throw new InvalidDataException("\"template\" names a file, but there is no folder to look in");
                string full = Path.GetFullPath(Path.Combine(baseFolder, templateFile));
                template = File.ReadAllText(full);
            }
            if (string.IsNullOrWhiteSpace(template))
                throw new InvalidDataException("a \"mode\": \"scene\" transition needs a \"template\" (a .cs file next to it) or a \"templateSource\"");
        }
        else if (!audio)
        {
            source = (string?)o["shaderSource"];
            if (source == null && (string?)o["shader"] is { Length: > 0 } shaderFile)
            {
                if (baseFolder == null)
                    throw new InvalidDataException("\"shader\" names a file, but there is no folder to look in");
                string full = Path.GetFullPath(Path.Combine(baseFolder, shaderFile));
                source = File.ReadAllText(full);
            }
            if (string.IsNullOrWhiteSpace(source))
                throw new InvalidDataException("it needs a \"shader\" (a .hlsl file next to it) or a \"shaderSource\" (or \"kind\": \"audio\")");
            if (!source!.Contains("Transition(", StringComparison.Ordinal))
                throw new InvalidDataException(mode == TransitionMode.Pair ? "the shader has to define float4 Transition(PairInput t)" : "the shader has to define float4 Transition(TransitionInput t)");
            string code = LineComment.Replace(source!, string.Empty); // a comment that mentions Transition(PairInput t) must not decide the mode
            if (mode == TransitionMode.Pair && !PairEntry.IsMatch(code))
                throw new InvalidDataException("a \"mode\": \"pair\" transition has to define float4 Transition(PairInput t) (both clips: FetchFrom(uv) / FetchTo(uv)); this source does not");
            if (mode == TransitionMode.Layer && PairEntry.IsMatch(code))
                throw new InvalidDataException("the shader defines Transition(PairInput t), which is the pair contract: add \"mode\": \"pair\" to the transition (a layer transition defines Transition(TransitionInput t))");
        }

        // Every transition needs a description: it is what the AI reads in get_catalog. Made by the AI (create_transition): refused. A file on disk: loaded, but logged.
        // A copy stored in a project (RegisterEmbedded) is never judged: an older project must keep opening.
        string description = ((string?)o["description"] ?? string.Empty).Trim();
        if (description.Length == 0)
        {
            if (requireDescription)
                throw new InvalidDataException("it needs a \"description\": say in one or two plain sentences what the transition looks like and when to use it (the AI reads it in get_catalog)");
            if (sourcePath != null)
                SparkyLogger.Log($"Transition '{id}': it has no \"description\". Every transition needs one: it is what the AI reads in get_catalog to know what it looks like and when to use it.", "Transitions");
        }

        // The images the transition asks for (Stage 04), exactly as an effect does it: their macros are defined in front of the HLSL, the original text is kept for the project file.
        IReadOnlyList<EffectImageSet> imageSets = (audio || mode == TransitionMode.Scene) ? [] : EffectImageSets.Parse(o["textures"], baseFolder ?? (sourcePath != null ? Path.GetDirectoryName(sourcePath) : null));
        string rawSource = source ?? string.Empty;
        if (imageSets.Count > 0 && source != null)
            source = EffectImageSets.Prelude(imageSets) + source;

        int limit = audio ? TransitionDefinition.MaxParams : TransitionDefinition.ParamLimit(mode);
        List<TransitionParam> ps = [];
        if (o["params"] is JArray arr)
        {
            foreach (JToken t in arr.Take(limit))
                ps.Add(ParseParam(t, ps.Count));
        }

        float[] values = new float[Math.Max(ps.Count, TransitionDefinition.MaxParams)];
        for (int i = 0; i < ps.Count; i++)
            values[i] = ps[i].Default;

        int index = 0;
        if (!audio && mode != TransitionMode.Scene)
        {
            lock (Gate)
                index = _nextShaderIndex++;
        }

        return new TransitionDefinition
        {
            Id = id,
            Name = name,
            Description = description,
            Category = (string?)o["category"] ?? "General",
            Shader = source,
            Template = template,
            RawShader = rawSource,
            ImageSets = imageSets,
            Mode = audio ? TransitionMode.Layer : mode,
            IsAudio = audio,
            AudioMode = string.Equals((string?)o["audioMode"], AudioTransitionMath.Dip, StringComparison.OrdinalIgnoreCase) ? AudioTransitionMath.Dip : AudioTransitionMath.Crossfade,
            Params = ps,
            DefaultParams = values,
            ShaderIndex = index,
            SourcePath = sourcePath,
        };
    }

    /// <summary>
    /// One entry of "params": { "name", "type": "slider" (default) | "number" | "checkbox" | "dropdown", "default", "min", "max", "step", "unit", "choices": [...] }.
    /// A dropdown needs at least two choices (its range is then 0 .. count-1); a checkbox is 0 / 1. A "default" may be true / false for a checkbox.
    /// </summary>
    private static TransitionParam ParseParam(JToken t, int index)
    {
        string name = (string?)t["name"] ?? $"Param {index + 1}";
        string type = ((string?)t["type"] ?? "slider").Trim().ToLowerInvariant();
        float min = (float?)t["min"] ?? 0f;
        float max = (float?)t["max"] ?? 1f;
        float step = Math.Max(0f, (float?)t["step"] ?? 0f);
        string unit = (string?)t["unit"] ?? string.Empty;

        List<string>? choices = t["choices"] is JArray ca ? new List<string>(ca.Select(c => (string?)c ?? string.Empty)) : null;
        TransitionParamKind kind = type switch
        {
            "number" => TransitionParamKind.Number,
            "checkbox" or "toggle" or "bool" or "boolean" => TransitionParamKind.Checkbox,
            "dropdown" or "choice" or "select" => TransitionParamKind.Dropdown,
            _ => TransitionParamKind.Slider,
        };
        if (kind == TransitionParamKind.Dropdown && (choices == null || choices.Count < 2))
            kind = TransitionParamKind.Slider; // nothing to choose from

        if (kind == TransitionParamKind.Checkbox)
        {
            min = 0f;
            max = 1f;
            step = 1f;
        }
        else if (kind == TransitionParamKind.Dropdown)
        {
            min = 0f;
            max = choices!.Count - 1;
            step = 1f;
        }
        else
        {
            choices = null;
        }

        JToken? d = t["default"];
        float def = d is { Type: JTokenType.Boolean } ? ((bool)d ? 1f : 0f) : (float?)d ?? min;
        var param = new TransitionParam(name, 0f, min, max, kind, choices, step, unit);
        return param with { Default = param.Constrain(def) };
    }

    private static void Add(TransitionDefinition def)
    {
        Defs.Add(def);
        _byId = new Dictionary<string, TransitionDefinition>(_byId, StringComparer.Ordinal) { [def.Id] = def }; // copy on write: readers never lock
    }
}
