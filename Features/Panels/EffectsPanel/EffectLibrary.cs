namespace SparkyEdit.EffectsPanel;

using Newtonsoft.Json.Linq;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

/// <summary>How the Effect Controls panel shows a parameter of a shader effect. The shader receives plain floats: a checkbox is 0 / 1, a dropdown is the index of the entry, a point is two floats, a colour four (linear RGBA).</summary>
public enum ShaderParamKind
{
    /// <summary>A slider with a number field beside it (the default).</summary>
    Slider,

    /// <summary>Just a number field you can drag or type in (not limited to the min / max, they only set the drag range).</summary>
    Number,

    /// <summary>On / off (0 / 1).</summary>
    Checkbox,

    /// <summary>One of <see cref="ShaderEffectParam.Choices"/> (0, 1, 2 ...).</summary>
    Dropdown,

    /// <summary>A colour picker: four floats (linear RGBA), so it uses the whole parameter budget of the effect.</summary>
    Color,

    /// <summary>Two numbers (x, y), e.g. a centre.</summary>
    Point,
}

/// <summary>
/// One parameter of a shader effect. <paramref name="Offset"/> is the FLOAT POSITION where its floats start (0..127): positions 0..15 are <c>e.values</c> .. <c>e.values4</c>, 16..127 the extended floats in <c>g_FxPX</c>
/// (the shader reads any of them with <c>SparkyParam(e, offset)</c>): a slider is one float, a point two, a colour four.
/// Every effect has room for <see cref="ShaderEffectDefinition.MaxParamFloats"/> floats in total (position 15 carries the master strength and is never a parameter).
/// </summary>
public sealed record ShaderEffectParam(
    string Key,
    string Name,
    ShaderParamKind Kind,
    int Offset,
    double[] Default,
    double Min,
    double Max,
    double Step,
    string Unit,
    int Decimals,
    IReadOnlyList<string>? Choices,
    bool Hidden = false // true: data written by a tool (the Chroma Key brushes), not a control: the Effect Controls list no row for it
)
{
    public int Count => Kind switch
    {
        ShaderParamKind.Color => 4,
        ShaderParamKind.Point => 2,
        _ => 1,
    };
}

/// <summary>
/// One effect of the Effects panel, described as data: HLSL that runs per pixel on the GPU (the contract is in <c>Native/SceneRenderer/Shaders/LayerShaders.h</c>, kPSEffectDecl).
/// EVERY effect is one <c>.speffect</c> file (JSON, see <see cref="EffectLibrary"/>) with its <c>.hlsl</c> in the <c>Effects</c> folder: no effect lives in code.
/// </summary>
public sealed class ShaderEffectDefinition
{
    /// <summary>The floats of one effect that travel in the renderer's constant buffer: the shader receives them as four float4 (<c>e.values</c> = floats 0..3, <c>e.values2</c> = 4..7, <c>e.values3</c> = 8..11, <c>e.values4</c> = 12..15). Keep in step with kFxFloats in Native/SceneRenderer/Internal/Types.h.</summary>
    public const int MaxFloats = 16;

    /// <summary>Floats one effect can take IN TOTAL: floats 0..<see cref="MaxFloats"/>-1 in the constant buffer, the rest (<see cref="ExtFloats"/>, floats 16..127) in the structured buffer <c>g_FxPX</c> that only an effect which needs them uses.
    /// Keep in step with kFxTotalFloats in Native/SceneRenderer/Internal/Types.h (<c>SR_EffectFloatLimit</c>).</summary>
    public const int TotalFloats = 128;

    /// <summary>Floats of an effect that live in <c>g_FxPX</c> (positions <see cref="MaxFloats"/> .. <see cref="TotalFloats"/> - 1).</summary>
    public const int ExtFloats = TotalFloats - MaxFloats;

    /// <summary>
    /// The master "Strength" of every effect of the panel (0..100 %, default 100): how much of the effect shows. One keyframe track drives the whole effect, so it can fade in / out without keying every parameter.
    /// It is a parameter like any other (key <see cref="StrengthKey"/>, always the first row of the section) but it is NOT one of the shader's parameters: a picture effect gets it in the last float of its
    /// four float4 (<see cref="StrengthSlot"/>, a wrapper around the HLSL mixes the original picture with the result), an audio effect is mixed dry / wet by the mixer.
    /// </summary>
    public const string StrengthKey = "__master";

    /// <summary>The float (of <see cref="MaxFloats"/>) that carries the strength (0..1) to the shader: values4.w. The effect's own parameters get the floats before it.</summary>
    public const int StrengthSlot = MaxFloats - 1;

    /// <summary>How many floats the parameters of a shader effect can use: <see cref="TotalFloats"/> minus the strength (127).</summary>
    public const int MaxParamFloats = TotalFloats - 1;

    /// <summary>How many picture (shader) effects of the Effects panel one clip can carry (the renderer's constant buffer has room for exactly this many: kMaxFx in Native/SceneRenderer/Internal/Types.h, keep them in step).</summary>
    public const int MaxChain = 128;

    /// <summary>How many AUDIO effects one clip (an audio clip or an adjustment layer) can carry. The mixer has no fixed room for them, so this is only a sanity limit. Counted apart from the picture effects.</summary>
    public const int MaxAudioChain = 128;

    /// <summary>What the id of an effect of the Effects panel starts with inside a clip's effects (so it can never clash with a built-in effect such as "transform").</summary>
    public const string IdPrefix = "fx.";

    /// <summary>Stable and unique: what a project saves to say which effect a clip carries. Never change it once projects exist.</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public string Category { get; init; } = "General";

    /// <summary>The HLSL text defining <c>float4 Effect(EffectInput e)</c>.</summary>
    public required string Shader { get; init; }

    /// <summary>
    /// The image sets the effect asks for (<c>"textures"</c> in the .speffect, see <see cref="EffectImageSet"/>). <see cref="Shader"/> already starts with the <c>#define SPARKY_TEX_NAME g_FxTexN</c> lines for them.
    /// The renderer loads each set once, the first time it registers an effect that needs it.
    /// </summary>
    public IReadOnlyList<EffectImageSet> ImageSets { get; init; } = [];

    /// <summary>The custom controls the effect declares (<c>"controls"</c> in the .speffect, see <see cref="EffectControl"/>): widgets the Effect Controls draw for values a slider cannot edit, whose data the shader reads through SparkyDataPoint / SparkyCurve.</summary>
    public IReadOnlyList<EffectControl> Controls { get; init; } = [];

    /// <summary>The effect's HLSL exactly as written (without the lines <see cref="Shader"/> gets for its image sets): what a project file stores, so reading it back does not add them twice.</summary>
    public string RawShader { get; init; } = string.Empty;

    /// <summary>
    /// Stage 06: the passes of a MULTI PASS effect (<c>"passes"</c> in the .speffect, see <see cref="EffectPass"/>). Empty = an ordinary one pass effect with <c>float4 Effect(EffectInput e)</c>. A multi pass effect has no
    /// <c>Effect</c> function: every pass names its own entry, and <see cref="Shader"/> carries the marker <see cref="EffectPasses.Marker"/> so the renderer knows (it gets the table from SR_RegisterEffectPasses).
    /// </summary>
    public IReadOnlyList<EffectPass> Passes { get; init; } = [];

    /// <summary>True for an effect with <c>"passes"</c>.</summary>
    public bool IsMultiPass => Passes.Count > 0;

    public IReadOnlyList<ShaderEffectParam> Params { get; init; } = [];

    private int _valueLength;

    /// <summary>Length of the array <see cref="Pack"/> fills for this effect: <see cref="MaxFloats"/> when every parameter fits the constant buffer (the usual case, nothing extra is sent), <see cref="TotalFloats"/> when a parameter lives in the extended floats.</summary>
    public int ValueLength
    {
        get
        {
            int n = _valueLength;
            if (n == 0)
            {
                n = MaxFloats;
                if (!IsAudio && !IsLogic)
                {
                    foreach (ShaderEffectParam p in Params)
                    {
                        if (p.Offset + p.Count > MaxFloats)
                        {
                            n = TotalFloats;
                            break;
                        }
                    }
                }
                _valueLength = n;
            }
            return n;
        }
    }

    /// <summary>A new, zeroed array for <see cref="Pack"/> (and for a chain entry that hand-writes its floats).</summary>
    public float[] NewValues() => new float[ValueLength];

    /// <summary>
    /// An AUDIO effect (<c>"kind": "audio"</c> in the file): no shader, it runs on audio clips in the mixer (see <c>AudioFxProcessors</c>). The parameters (in the order of the file) are what the processor reads.
    /// An effect lasts the whole clip; a transition is the one that acts on part of it.
    /// </summary>
    public bool IsAudio { get; init; }

    /// <summary>Which audio processor runs (one of <c>AudioFxModes.FileModes</c>, e.g. "equalizer", "echo", "chorus", "pitch"). Only for audio effects.</summary>
    public string AudioMode { get; init; } = string.Empty;

    /// <summary>
    /// The PHYSICS effect (<c>"kind": "physics"</c> in the file): the clip falls and collides with the other clips of the timeline. It has no shader pass of its own (the library gives it a pass-through one only so the card
    /// and the project copy work like any other): the result is ADDED to the clip's Position and Rotation by <c>PhysicsOffset</c> (called from <c>SceneBuilder.Param</c>). It takes video, image and text clips and
    /// built-in cubes / spheres / imported models, has no Strength and no mask, and <see cref="EffectLibrary.ChainOf"/> leaves it out of the renderer's chain.
    /// </summary>
    public bool IsPhysics { get; init; }

    /// <summary>
    /// The LINK effect (<c>"kind": "link"</c> in the file): it drives ONE parameter of its own clip from another parameter (of this or any clip of the timeline) or from a wobble, live.
    /// Like Physics it has no shader pass of its own (a pass-through one only so the card and the project copy work like any other), no Strength and no mask, and <see cref="EffectLibrary.ChainOf"/>
    /// leaves it out of the renderer's chain. <c>LinkResolver.Apply</c> (called from <c>SceneBuilder.Param</c>) replaces the target's value whenever the clip is drawn.
    /// </summary>
    public bool IsLink { get; init; }

    /// <summary>
    /// The SPEED RAMP effect (<c>"kind": "speedramp"</c> in the file): keyframes a clip's playback speed over time in C#, updating <see cref="Clip.Duration"/>
    /// and mapping video/audio playback non-linearly without a GPU shader pass.
    /// </summary>
    public bool IsSpeedRamp { get; init; }

    /// <summary>
    /// The SMOOTH FRAMES effect (<c>"kind": "smoothframes"</c> in the file): samples AI-interpolated frames generated in the AI Slow-Mo panel
    /// during video decoding (preview and export) without a GPU shader pass.
    /// </summary>
    public bool IsSmoothFrames { get; init; }

    public bool IsPosterizeTime { get; init; }

    /// <summary>
    /// <c>"singleInstance": true</c> in the .speffect: a clip can carry the effect only once. Without it (the default) the same effect can be added again and again (instances 0, 1, 2 ...), each with its own
    /// parameters. Set it for an effect whose C# reads just one copy (Speed Ramp, Smooth Frames, Posterize Time, Physics).
    /// </summary>
    public bool SingleInstance { get; init; }

    /// <summary>
    /// The REVERSE PLAYBACK effect (<c>"kind": "reverse"</c> in the file): no shader and no parameters. While it is on a clip (and enabled) the clip plays backwards:
    /// <c>EffectOperations</c> keeps <see cref="Clip.IsReversed"/> (which video, audio, tracking and export already honour) in step with it. See <c>ReverseEffect</c>.
    /// </summary>
    public bool IsReverse { get; init; }

    public bool IsPreset { get; init; }

    public IReadOnlyList<EffectPresetEntry> PresetEntries { get; init; } = [];

    /// <summary>True for an effect that runs in C# and has no pixel shader of its own: Physics, Link, Speed Ramp, Smooth Frames, Posterize Time, and Presets.</summary>
    public bool IsLogic => IsPhysics || IsLink || IsSpeedRamp || IsSmoothFrames || IsPosterizeTime || IsReverse || IsPreset;

    /// <summary>The marker an effect's HLSL carries to say it also works on a built-in 3D object (cube, sphere) or an imported 3D model, see <see cref="WorksOnObjects"/>.</summary>
    public const string ObjectMarker = "sparky:object";

    private bool? _worksOnObjects;

    /// <summary>
    /// The marker (<c>// sparky:frame</c>) of an effect that works relative to the picture's own rectangle (Round Corners, Vignette, Crop, Mirror, the generators, Swirl, Bulge, Zoom Blur). On a 3D object / 3D particles
    /// the picture is the whole canvas, so the scene builder puts such a run of effects between two internal passes (<see cref="EffectLibrary.ObjectFrame"/> / <see cref="EffectLibrary.ObjectUnframe"/>):
    /// the run then sees the object's on-screen bounding rectangle as its picture (uv 0..1 = that rectangle).
    /// </summary>
    public const string FrameMarker = "sparky:frame";

    private bool? _usesFrame;

    /// <summary>Stage 05: the marker (<c>// sparky:depth</c>) of an effect that reads the depth of the clip's source (FetchDepth / DepthNormal). The host decodes the Depth panel's depth media next to the colour for such a clip.</summary>
    public const string DepthMarker = "sparky:depth";

    /// <summary>Stage 05: the marker (<c>// sparky:matte</c>) of an effect that reads a subject matte (FetchMatte): the alpha of its input picture (roto cut-outs, keyed footage) or a matte picture.</summary>
    public const string MatteMarker = "sparky:matte";

    /// <summary>Stage 07: the marker (<c>// sparky:backdrop</c>) of an effect that reads the canvas UNDER its layer (FetchBackdrop / FetchBackdropBlur). The renderer copies the canvas under the layer right before the layer's last pass is drawn.</summary>
    public const string BackdropMarker = "sparky:backdrop";

    /// <summary>
    /// Stage 08: the marker (<c>// sparky:time(-6, 0)</c>) of an effect that reads the clip's SOURCE at other frames (FetchAt / FetchAtLerp): the window, in frames relative to the current one
    /// (|offset| at most <see cref="MaxTimeOffset"/>, at most <see cref="MaxTimeSpan"/> wide, always containing 0). A marker without numbers means <see cref="DefaultTimeMin"/>..0.
    /// </summary>
    public const string TimeMarker = "sparky:time";

    public const int MaxTimeOffset = 12;
    public const int MaxTimeSpan = 12;
    public const int DefaultTimeMin = -4;

    private static readonly System.Text.RegularExpressions.Regex TimeWindowRegex = new(@"sparky:time\s*\(\s*(-?\d+)\s*,\s*(-?\d+)\s*\)", System.Text.RegularExpressions.RegexOptions.Compiled);

    private bool? _needsTime;
    private int _timeMin, _timeMax;

    private bool? _needsDepth, _needsMatte, _needsBackdrop;

    /// <summary>True when the effect carries <see cref="DepthMarker"/> (internal effects never do).</summary>
    public bool NeedsDepth => _needsDepth ??= !IsAudio && !IsLogic && !IsInternal && Shader.Contains(DepthMarker, StringComparison.Ordinal);

    /// <summary>True when the effect carries <see cref="TimeMarker"/> (internal effects never do).</summary>
    public bool NeedsTime
    {
        get
        {
            if (_needsTime is { } known)
                return known;
            bool has = !IsAudio && !IsLogic && !IsInternal && Shader.Contains(TimeMarker, StringComparison.Ordinal);
            if (has)
                (_timeMin, _timeMax) = ParseTimeWindow(Shader);
            _needsTime = has;
            return has;
        }
    }

    /// <summary>The window of <see cref="TimeMarker"/>: first and last offset (0, 0 when <see cref="NeedsTime"/> is false).</summary>
    public (int Min, int Max) TimeWindow => NeedsTime ? (_timeMin, _timeMax) : (0, 0);

    /// <summary>
    /// Reads <c>sparky:time(min, max)</c> out of an effect's source. Both numbers are clamped to -12..12 and swapped when reversed; the window always contains 0 (the current frame); a window wider than
    /// 12 keeps the end nearer to 0. No numbers = <see cref="DefaultTimeMin"/>..0. Pure.
    /// </summary>
    public static (int Min, int Max) ParseTimeWindow(string source)
    {
        var m = TimeWindowRegex.Match(source);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out int a) || !int.TryParse(m.Groups[2].Value, out int b))
            return (DefaultTimeMin, 0);
        a = Math.Clamp(a, -MaxTimeOffset, MaxTimeOffset);
        b = Math.Clamp(b, -MaxTimeOffset, MaxTimeOffset);
        if (b < a)
            (a, b) = (b, a);
        a = Math.Min(a, 0);
        b = Math.Max(b, 0);
        while (b - a > MaxTimeSpan)
        {
            if (-a >= b)
                a++;
            else
                b--;
        }
        return (a, b);
    }

    /// <summary>True when the effect carries <see cref="MatteMarker"/>.</summary>
    public bool NeedsMatte => _needsMatte ??= !IsAudio && !IsLogic && (!IsInternal || DefId == SparkyEdit.RotoPanel.RotoMask.DefId) && Shader.Contains(MatteMarker, StringComparison.Ordinal);

    /// <summary>True when the effect carries <see cref="BackdropMarker"/> (it reads what is on the canvas under the layer; only the layer's last pass can). Internal effects never do.</summary>
    public bool NeedsBackdrop => _needsBackdrop ??= !IsAudio && !IsLogic && !IsInternal && Shader.Contains(BackdropMarker, StringComparison.Ordinal);

    /// <summary>True when the effect carries <see cref="FrameMarker"/>.</summary>
    public bool UsesObjectFrame => _usesFrame ??= !IsAudio && !IsLogic && !IsInternal && Shader.Contains(FrameMarker, StringComparison.Ordinal);

    /// <summary>
    /// True for every picture effect (not audio, not physics, not internal): it can be put on a cube, a sphere or an imported model as well as on a 2D clip. Those are real geometry, not a picture,
    /// so the renderer draws the object alone into a transparent canvas sized target (SR_BeginIsolate) and runs the effect on that: the effect sees the CANVAS as its picture (uv 0..1 = the whole canvas,
    /// transparent where the object is not) and blends the result back over the canvas. Without a usable renderer the object is drawn plain.
    /// </summary>
    public bool WorksOnObjects => _worksOnObjects ??= !IsAudio && !IsLogic && !IsInternal; // every picture effect works on 2D clips AND on 3D objects; the sparky:object marker is no longer needed (ObjectMarker is kept so old files still parse)

    /// <summary>The renderer's index for this shader (>= 1, assigned by the library, only meaningful inside one run).</summary>
    public int ShaderIndex { get; internal set; }

    /// <summary>The .speffect file it was read from (null for one that came from a project file).</summary>
    public string? SourcePath { get; init; }

    /// <summary>The id inside a clip's effects (<see cref="IdPrefix"/> + <see cref="Id"/>).</summary>
    public string DefId => IdPrefix + Id;

    private EffectDef? _def;

    /// <summary>The effect as the effect system sees it (parameters, keyframes, the Effect Controls section). Built once.</summary>
    public EffectDef Def => _def ??= BuildDef();

    private static readonly ClipType[] PictureTypes = [ClipType.Video, ClipType.Project, ClipType.Image, ClipType.Sequence, ClipType.Text, ClipType.Particles, ClipType.Adjustment, ClipType.Template];   // a sequence takes picture effects too: they run on every layer inside it (see SceneBuilder.WithSequenceEffects)
    private static readonly ClipType[] PhysicsTypes = [ClipType.Video, ClipType.Project, ClipType.Image, ClipType.Sequence, ClipType.Text, ClipType.ThreeD];
    private static readonly ClipType[] ObjectTypes = [.. PictureTypes, ClipType.ThreeD]; // a picture effect that also works on 3D objects (see WorksOnObjects); which 3D clips take it is EffectOperations.CanApply's call
    private static readonly ClipType[] AudioTypes = [ClipType.Audio, ClipType.Adjustment, ClipType.Template]; // on an adjustment layer an audio effect works on the sound of the lower tracks
    private static readonly ClipType[] SpeedRampTypes = [ClipType.Video, ClipType.Audio, ClipType.Sequence, ClipType.Project];
    private static readonly ClipType[] SpeedRampLayerTypes = [.. SpeedRampTypes, ClipType.Adjustment];   // on an adjustment layer Speed Ramp is a non-destructive time warp of the layers below it (see SpeedRamp.TryGetWarp)
    private static readonly ClipType[] SmoothFramesTypes = [ClipType.Video, ClipType.Sequence, ClipType.Project, ClipType.Adjustment];   // on an adjustment layer they change the time of every layer below it (see ClipResolver.HeldFrame)

    /// <summary>False for the renderer's own internal effects (the text paint): they use every float themselves and have no strength.</summary>
    public bool HasStrength { get; init; } = true;

    /// <summary>True for built-in internal effects (e.g. rotoscoping masks) that are managed by their own panel rather than the Effects / Effect Controls panels.</summary>
    public bool IsInternal { get; init; }

    private string? _gpuShader;
    private string? _gpuShaderPlain;

    /// <summary>
    /// True when the effect has a MASK (see <see cref="EffectMask"/>): every picture effect does (including Gaussian Blur, which composites the blurred result against its pre-blur source in the renderer),
    /// except the renderer's own internal effects.
    /// </summary>
    public bool HasMask => HasStrength && !IsAudio;

    /// <summary>What the renderer compiles: the effect's HLSL with the master strength mixed in (the original picture and the result of <c>Effect</c>, mixed by values4.w times the mask's coverage).</summary>
    public string GpuShader => _gpuShader ??= HasStrength && !IsAudio && !IsMultiPass ? WithStrength(Shader, HasMask) : Shader; // a multi pass effect's strength / mask mix is in the renderer's generated final pass

    /// <summary>
    /// <see cref="GpuShader"/> without the mask code: for a SceneRenderer.dll older than the masks (it does not declare what the mask code reads, so the shader would not compile at all).
    /// The effects then work as before and a mask does nothing until the DLL is rebuilt (python BuildDlls.py --only renderer).
    /// </summary>
    public string GpuShaderPlain => _gpuShaderPlain ??= HasStrength && !IsAudio && !IsMultiPass ? WithStrength(Shader, false) : Shader;

    private static readonly System.Text.RegularExpressions.Regex EffectDeclaration = new(@"\bfloat4\s+Effect\s*\(", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string WithStrength(string source, bool masked)
    {
        foreach (System.Text.RegularExpressions.Match m in EffectDeclaration.Matches(source))
        {
            // not one in a comment on the same line
            int lineStart = source.LastIndexOf('\n', Math.Max(0, m.Index - 1)) + 1;
            if (source.AsSpan(lineStart, m.Index - lineStart).Contains("//".AsSpan(), StringComparison.Ordinal))
                continue;

            string inner = string.Concat(source.AsSpan(0, m.Index), "float4 SparkyFxInner(", source.AsSpan(m.Index + m.Length));
            string strength = masked ? "saturate(e.values4.w) * SparkyMaskCoverage(e)" : "saturate(e.values4.w)";

            // An effect that smears OUTSIDE its picture (marker "sparky:pad": Motion Blur, Auto Motion Blur, Glow) gets a bigger quad from the scene builder (MotionBlurMotion.PadOf, floats 7 and 8 = the room added on each side,
            // in picture widths / heights). Here e.uv is mapped back onto the PICTURE's uv (0..1 = the picture, outside = the room around it, where the picture is transparent), so the effect, its mask and
            // the strength mix all work in picture units whatever the quad's size. Without room (both 0) nothing changes.
            // SPARKY_MULTIPASS (defined by the multi pass renderer, Native/SceneRenderer/Pipelines/EffectPipeline.cpp, Stage 4): the HOST already maps the pixel to picture units for every pass (e.uv: 0..1 = the picture,
            // outside = the room around it) and hands e.color = what this effect receives at e.uv (the effects before it, transparent where nothing is), so this wrapper must NOT remap e.uv and must NOT go back
            // to the layer's original picture (that threw the earlier effects away and cut off an earlier Glow's halo). Without the define (the legacy renderer) nothing changes.
            string room = source.Contains("sparky:pad", StringComparison.Ordinal) ? @"
#ifdef SPARKY_MULTIPASS
#else
    float2 sparkyPad = float2(e.values2.w, e.values3.x);
    if (sparkyPad.x > 0.0 || sparkyPad.y > 0.0)
    {
        e.uv = (e.uv - 0.5) * (1.0 + 2.0 * sparkyPad) + 0.5;
        float4 sparkyPic = Fetch(saturate(e.uv));
        bool   sparkyIn  = e.uv.x >= 0.0 && e.uv.x <= 1.0 && e.uv.y >= 0.0 && e.uv.y <= 1.0;
        e.color = sparkyIn ? sparkyPic : float4(0.0, 0.0, 0.0, 0.0);
    }
#endif" : string.Empty;
            // With room around the picture the original is transparent there, so the mix is weighted by alpha (a plain lerp of the colours would darken a smear / halo that fades in at less than full strength).
            // Where both are opaque it is the same as lerp.
            string mix = room.Length > 0 ? @"
    float  sparkyA = lerp(sparkyOriginal.a, sparkyResult.a, sparkyStrength);
    float3 sparkyC = (sparkyOriginal.rgb * sparkyOriginal.a * (1.0 - sparkyStrength) + sparkyResult.rgb * sparkyResult.a * sparkyStrength) / max(sparkyA, 0.00001);
    return float4(sparkyA > 0.00001 ? sparkyC : sparkyResult.rgb, sparkyA);" : @"
    return lerp(sparkyOriginal, sparkyResult, sparkyStrength);";
            return inner + @"
float4 Effect(EffectInput e)
{" + room + @"
    float  sparkyStrength = " + strength + @";
    float4 sparkyOriginal = e.color;
    e.values4.w = 0.0;
    float4 sparkyResult = SparkyFxInner(e);" + mix + @"
}
";
        }
        return source;
    }

    private EffectDef BuildDef()
    {
        string defId = DefId;
        var list = new List<ParamDef>(Params.Count + 1);
        if (HasStrength)
            list.Add(new ParamDef(StrengthKey, "Strength", ParamKind.Number, new ParamValue(100), 0, 100, 0, 100, Step: 1, Unit: "%", Decimals: 0, PanelHidden: IsInternal));
        foreach (ShaderEffectParam p in Params)
        {
            double d0 = p.Default.Length > 0 ? p.Default[0] : 0;
            double d1 = p.Default.Length > 1 ? p.Default[1] : 0;
            double d2 = p.Default.Length > 2 ? p.Default[2] : 0;
            double d3 = p.Default.Length > 3 ? p.Default[3] : 0;
            var def = new ParamValue(d0, d1, d2, d3);

            ParamDef param = p.Kind switch
            {
                ShaderParamKind.Checkbox => new ParamDef(p.Key, p.Name, ParamKind.Bool, ParamValue.Of(d0 != 0)),
                ShaderParamKind.Dropdown => new ParamDef(p.Key, p.Name, ParamKind.Choice, new ParamValue(d0), 0, Math.Max(0, (p.Choices?.Count ?? 1) - 1), Choices: p.Choices),
                ShaderParamKind.Color => new ParamDef(p.Key, p.Name, ParamKind.Color, def, 0, 1, 0, 1, Step: 0.01, Decimals: 3),
                ShaderParamKind.Point => new ParamDef(p.Key, p.Name, ParamKind.Vector2, def, -1e6, 1e6, p.Min, p.Max, Step: p.Step > 0 ? p.Step : 0.01, Unit: p.Unit, Decimals: p.Decimals),
                ShaderParamKind.Number => new ParamDef(p.Key, p.Name, ParamKind.Number, def, -1e6, 1e6, p.Min, p.Max, Step: p.Step > 0 ? p.Step : 0.1, Unit: p.Unit, Decimals: p.Decimals),
                _ => new ParamDef(p.Key, p.Name, ParamKind.Number, def, p.Min, p.Max, IsSpeedRamp && p.Key == "speed" ? 1 : p.Min, IsSpeedRamp && p.Key == "speed" ? 500 : p.Max, Step: p.Step > 0 ? p.Step : (p.Max - p.Min) / 200.0, Unit: p.Unit, Decimals: p.Decimals),
            };
            if (p.Hidden)
                param = param with { PanelHidden = true };
            list.Add(param);
        }

        // The custom controls' data: hidden parameters (the widget edits them), not part of the shader's floats (they travel in the layer's pool, see EffectData)
        if (Controls.Count > 0)
            list.AddRange(EffectData.BuildParams(Controls));

        // The mask: parameters of its own, after the effect's, not part of the shader's floats (they travel in the layer's mask header, see EffectMask)
        if (HasMask)
            list.AddRange(IsInternal ? SparkyEdit.RotoPanel.RotoMask.BuildParams(defId) : EffectMask.BuildParams(defId));

        return new EffectDef(defId, Name, IsAudio ? AudioTypes : IsPhysics ? PhysicsTypes : IsSpeedRamp ? SpeedRampLayerTypes : IsReverse ? SpeedRampTypes : (IsSmoothFrames || IsPosterizeTime) ? SmoothFramesTypes : (WorksOnObjects || IsLink || IsPreset) ? ObjectTypes : PictureTypes, list, clip => ClipEffects.HasEffect(clip.Effects, defId)) { Library = this, Description = Description };
    }

    /// <summary>Writes the current value of every parameter into <paramref name="dest"/> (starting at <paramref name="at"/>, four floats): what the shader sees as <c>e.values</c>.</summary>
    public void Pack(Func<string, ParamValue> valueOf, float[] dest, int at)
    {
        int room = Math.Min(dest.Length - at, TotalFloats); // MaxFloats for an effect that has no extended floats (see NewValues)
        for (int i = 0; i < room; i++)
            dest[at + i] = 0f;

        foreach (ShaderEffectParam p in Params)
        {
            ParamValue v = valueOf(p.Key);
            for (int c = 0; c < p.Count; c++)
            {
                int position = p.Offset + c;
                if (position < room && position != StrengthSlot)
                    dest[at + position] = (float)v[c];
            }
        }

        if (HasStrength && !IsAudio)
        {
            float strength = (float)(Math.Clamp(valueOf(StrengthKey).X, 0.0, 100.0) / 100.0);
            if (Shader.Contains("sparky:gpu-gaussian", StringComparison.Ordinal))
            {
                // The Gaussian blur is done by the renderer BEFORE the effect chain (the shader only passes the blurred picture on), so mixing in the shader
                // would do nothing: its strength scales the radius (the first float) instead.
                dest[at] *= strength;
                strength = 1f;
            }
            dest[at + StrengthSlot] = strength;
        }
    }

    /// <summary>
    /// A CUSTOM effect: not one of the files that ship next to the exe (made with <c>Sparky.Effects.Create</c>, from the user's own folders, or brought by a project). Custom effects are kept apart from the built-in ones:
    /// <see cref="EffectLibrary.All"/> / <see cref="EffectLibrary.AudioAll"/> (what the Effects panel shows) never contain them, they live in <see cref="EffectLibrary.Custom"/> and are saved in the project file.
    /// </summary>
    public bool IsCustom => !IsInternal && (SourcePath == null || !SourcePath.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase));

    private string? _embedded;

    /// <summary>The self-contained form stored in a project file, so it opens on a machine that does not have the .speffect file.</summary>
    public string EmbeddedJson => _embedded ??= ToEmbeddedJson();

    private string ToEmbeddedJson()
    {
        var o = new JObject
        {
            ["id"] = Id,
            ["name"] = Name,
            ["description"] = Description,
            ["category"] = Category,
            ["params"] = new JArray(Params.Select(ParamToJson)),
        };
        if (SingleInstance)
            o["singleInstance"] = true;
        if (IsAudio)
        {
            o["kind"] = "audio";
            o["audioMode"] = AudioMode;
        }
        else if (IsPhysics)
        {
            o["kind"] = "physics";
        }
        else if (IsLink)
        {
            o["kind"] = "link";
        }
        else if (IsSpeedRamp)
        {
            o["kind"] = "speedramp";
        }
        else if (IsSmoothFrames)
        {
            o["kind"] = "smoothframes";
        }
        else if (IsPosterizeTime)
        {
            o["kind"] = "posterizetime";
        }
        else if (IsReverse)
        {
            o["kind"] = "reverse";
        }
        else
        {
            o["shaderSource"] = RawShader.Length > 0 ? RawShader : Shader;
            if (ImageSets.Count > 0)
                o["textures"] = EffectImageSets.ToJson(ImageSets);
            if (Controls.Count > 0)
                o["controls"] = EffectData.ToJson(Controls);
            if (IsMultiPass)
                o["passes"] = EffectPasses.ToJson(Passes);
        }
        return o.ToString(Newtonsoft.Json.Formatting.None);
    }

    private static JObject ParamToJson(ShaderEffectParam p)
    {
        var o = new JObject
        {
            ["key"] = p.Key,
            ["name"] = p.Name,
            ["type"] = p.Kind.ToString().ToLowerInvariant(),
            ["default"] = p.Default.Length == 1 ? (JToken)new JValue(p.Default[0]) : new JArray(p.Default),
            ["min"] = p.Min,
            ["max"] = p.Max,
            ["decimals"] = p.Decimals,
        };
        if (p.Step > 0)
            o["step"] = p.Step;
        if (p.Unit.Length > 0)
            o["unit"] = p.Unit;
        if (p.Choices != null)
            o["choices"] = new JArray(p.Choices);
        if (p.Hidden)
            o["hidden"] = true;
        return o;
    }
}

/// <summary>
/// The effects of the Effects panel.
/// <para>
/// <b>Where they come from.</b> Every effect is a <c>*.speffect</c> file, found (recursively, so sub folders such as <c>Effects\Color</c> are fine) in <c>Effects\</c> next to the exe and in
/// <c>%AppData%\SparkyEdit\Effects</c>. Nothing is built in:
/// </para>
/// <code>
/// { "id": "invert", "name": "Invert", "description": "...", "category": "Color",
///   "shader": "invert.hlsl",                        // path relative to the .speffect file (or "shaderSource": "...hlsl text...")
///   "params": [ { "name": "Amount", "default": 100, "min": 0, "max": 100, "unit": "%" }, ... ] }
/// </code>
/// <para>
/// The HLSL defines <c>float4 Effect(EffectInput e)</c> (and helpers of its own: their names are made unique per effect by the renderer). A param is { "name", "key" (optional, default: the name in lower case),
/// "type": "slider" (default) | "number" | "checkbox" | "dropdown" | "color" | "point", "default", "min", "max", "step", "unit", "decimals", "choices": [...] }.
/// All the params of an effect share four floats (a slider takes one, a point two, a colour four): params that do not fit are left out and logged.
/// </para>
/// <para>
/// An effect is NOT on every clip: it is applied to clips (drag a card onto one, or select clips and press Apply), shows up as a section in the Effect Controls panel with a remove button,
/// and a clip carries at most <see cref="ShaderEffectDefinition.MaxChain"/> of them. They run in the order of the library. A file that cannot be read is skipped and logged;
/// two files with the same id: the first found wins. A project stores the id and a copy of the definition, see <c>SparkyMapper</c>.
/// </para>
/// </summary>
public static class EffectLibrary
{
    /// <summary>How many floats the parameters of an effect WITHOUT a shader (Link, Physics, Speed Ramp, Smooth Frames, Reverse) can use: only a sanity limit, they never reach the renderer.</summary>
    private const int FloatlessMaxParamFloats = 1024;

    private static readonly object Gate = new();
    private static readonly List<ShaderEffectDefinition> Defs = [];
    private static volatile Dictionary<string, ShaderEffectDefinition> _byId = new(StringComparer.Ordinal);
    private static volatile Dictionary<string, ShaderEffectDefinition> _byDefId = new(StringComparer.Ordinal);
    private static int _nextShaderIndex = 1;

    /// <summary>Raised (on any thread) when an effect was added after startup: a project brought one this machine did not have. The panel then shows its card.</summary>
    public static event Action? Changed;

    static EffectLibrary()
    {
        Add(new ShaderEffectDefinition
        {
            Id = SparkyEdit.RotoPanel.RotoMask.Definition.Id,
            Name = SparkyEdit.RotoPanel.RotoMask.Definition.Name,
            Description = SparkyEdit.RotoPanel.RotoMask.Definition.Description,
            Category = SparkyEdit.RotoPanel.RotoMask.Definition.Category,
            Shader = SparkyEdit.RotoPanel.RotoMask.Definition.Shader,
            IsInternal = true,
            HasStrength = SparkyEdit.RotoPanel.RotoMask.Definition.HasStrength,
            ShaderIndex = _nextShaderIndex++,
        });
        UserLuts.EnsureFolder(); // the LUT effect's image set is the user's LUT folder: it has to exist (with its "None" LUT) before that effect is read
        foreach (string folder in Folders())
            LoadFolder(folder);
        foreach (ShaderEffectDefinition preset in EffectPresetLibrary.LoadAll())
            Add(preset);
        PaperDebug.LogLibraryResult(FindById(PaperDebug.EffectId), Folders()); // Logger group "PaperDebug"
    }

    private static ShaderEffectDefinition? _objectFrame, _objectUnframe, _boundsScale;

    /// <summary>Internal pass: zooms and offsets the picture inside its unscaled quad bounds (Transform &gt; Scale Within Bounds).</summary>
    public static ShaderEffectDefinition BoundsScale
    {
        get
        {
            lock (Gate)
                return _boundsScale ??= new ShaderEffectDefinition { Id = "builtin.boundsscale", Name = "Bounds scale", Category = "Internal", IsInternal = true, Shader = BoundsScaleHlsl, HasStrength = false, ShaderIndex = _nextShaderIndex++ };
        }
    }

    private const string BoundsScaleHlsl = @"
// sparky:cuts
// Bounds scale: zooms and offsets the picture inside its unscaled quad bounds.
// values.xy = scale factor (1 = 100%), values.zw = offset fraction (+x right, +y down), values2.x = blank fill mode (0 Transparent, 1 Repeat Edges, 2 Mirror, 3 Tile).
float4 Effect(EffectInput e)
{
    float2 s = e.values.xy;
    if (s.x <= 0.0001 || s.y <= 0.0001)
        return float4(0.0, 0.0, 0.0, 0.0);

    float2 uv = (e.uv - 0.5 - e.values.zw) / s + 0.5;
    float mode = e.values2.x;
    if (mode < 0.5)
    {
        bool inside = all(uv >= 0.0) && all(uv <= 1.0);
        return inside ? Fetch(saturate(uv)) : float4(0.0, 0.0, 0.0, 0.0);
    }
    if (mode < 1.5)
        return Fetch(saturate(uv));
    if (mode < 2.5)
        return Fetch(1.0 - abs(frac(uv * 0.5) * 2.0 - 1.0));
    return Fetch(frac(uv));
}
";

    /// <summary>Internal pass: the canvas picture of a 3D object -> the object's bounding rectangle stretched over 0..1. values[0..3] = x0, y0, x1, y1 of the rectangle in canvas uv (y down). See <see cref="ShaderEffectDefinition.FrameMarker"/>.</summary>
    public static ShaderEffectDefinition ObjectFrame
    {
        get
        {
            lock (Gate)
                return _objectFrame ??= new ShaderEffectDefinition { Id = "builtin.objectframe", Name = "Object frame", Category = "Internal", Shader = ObjectFrameHlsl, HasStrength = false, ShaderIndex = _nextShaderIndex++ };
        }
    }

    /// <summary>Internal pass: the inverse of <see cref="ObjectFrame"/> (same values): the framed picture goes back to its place on the canvas, transparent elsewhere.</summary>
    public static ShaderEffectDefinition ObjectUnframe
    {
        get
        {
            lock (Gate)
                return _objectUnframe ??= new ShaderEffectDefinition { Id = "builtin.objectunframe", Name = "Object unframe", Category = "Internal", Shader = ObjectUnframeHlsl, HasStrength = false, ShaderIndex = _nextShaderIndex++ };
        }
    }

    private const string ObjectFrameHlsl = @"
// Object frame: the object's turned rectangle of the canvas picture becomes the whole picture.
// values.xy = the rectangle's centre, values.zw = its half width / height (both in picture heights from the canvas' middle, y down), values2.x = its turn (radians), values2.y = the canvas' aspect.
float4 Effect(EffectInput e)
{
    float2 A  = float2(e.values2.y, 1.0);
    float2 ax = float2(cos(e.values2.x), sin(e.values2.x));
    float2 ay = float2(-ax.y, ax.x);
    float2 s  = (e.uv - 0.5) * 2.0 * e.values.zw;
    float2 uv = (e.values.xy + ax * s.x + ay * s.y) / A + 0.5;
    bool on = all(uv >= 0.0) && all(uv <= 1.0);
    return on ? Fetch(saturate(uv)) : float4(0.0, 0.0, 0.0, 0.0);
}
";

    private const string ObjectUnframeHlsl = @"
// Object unframe: puts the framed picture back into its turned rectangle on the canvas; transparent outside it. Same values as the object frame.
float4 Effect(EffectInput e)
{
    float2 A  = float2(e.values2.y, 1.0);
    float2 ax = float2(cos(e.values2.x), sin(e.values2.x));
    float2 ay = float2(-ax.y, ax.x);
    float2 d  = (e.uv - 0.5) * A - e.values.xy;
    float2 t  = float2(dot(d, ax), dot(d, ay)) / (2.0 * max(e.values.zw, float2(0.0001, 0.0001))) + 0.5;
    float4 c = Fetch(saturate(t));
    bool inside = all(t >= 0.0) && all(t <= 1.0);
    return inside ? c : float4(0.0, 0.0, 0.0, 0.0);
}
";

    private static ShaderEffectDefinition? _textPaint;

    /// <summary>
    /// The built-in effect that colours a text's coverage mask (<c>TextRasterizer.TryGetMaskImage</c>) on the GPU. NOT part of the library (no card, never saved, never on a clip): the scene builder puts it in
    /// front of a text layer's own effects. Its four floats: [0] letters' colour as 0xRRGGBB, [1] outline colour as 0xRRGGBB (whole numbers, exact in a float), [2] letters' alpha, [3] outline alpha.
    /// The colours are sRGB bytes, exactly what the coloured picture used to carry.
    /// </summary>
    public static ShaderEffectDefinition TextPaint
    {
        get
        {
            if (_textPaint != null)
                return _textPaint;
            lock (Gate)
            {
                return _textPaint ??= new ShaderEffectDefinition
                {
                    Id = "builtin.textpaint",
                    Name = "Text paint",
                    Category = "Internal",
                    Shader = TextPaintHlsl,
                    HasStrength = false,
                    ShaderIndex = _nextShaderIndex++,
                };
            }
        }
    }

    private const string TextPaintHlsl = @"
// e.color is the text's mask: r = coverage of the letters, g = of the outline, b = of the drop shadow (a = 1). values: see EffectLibrary.TextPaint.
float4 Effect(EffectInput e)
{
    uint f = (uint)(e.values.x + 0.5);
    uint o = (uint)(e.values.y + 0.5);
    float3 fillRgb = float3((f >> 16) & 255u, (f >> 8) & 255u, f & 255u) / 255.0;
    float3 lineRgb = float3((o >> 16) & 255u, (o >> 8) & 255u, o & 255u) / 255.0;

    float sa = e.color.b * (170.0 / 255.0);   // the shadow is black, 170 / 255 strong
    float oa = e.values.w * e.color.g;
    float fa = e.values.z * e.color.r;

    // premultiplied 'over': the shadow, the outline on it, the letters on that
    float3 c = float3(0, 0, 0);
    float a = sa;
    c = lineRgb * oa + c * (1.0 - oa);
    a = oa + a * (1.0 - oa);
    c = fillRgb * fa + c * (1.0 - fa);
    a = fa + a * (1.0 - fa);
    return float4(a > 0.00001 ? c / a : float3(0, 0, 0), a);
}
";

    /// <summary>The PICTURE effects (shaders) in the order the panel shows them: by category, then by name. The audio effects are <see cref="AudioAll"/>.</summary>
    public static IReadOnlyList<ShaderEffectDefinition> All
    {
        get
        {
            lock (Gate)
                return [.. Defs.Where(d => !d.IsAudio && !d.IsCustom).OrderBy(d => d.Category, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>The AUDIO effects (<c>"kind": "audio"</c>) in the order the panel shows them: by category, then by name.</summary>
    public static IReadOnlyList<ShaderEffectDefinition> AudioAll
    {
        get
        {
            lock (Gate)
                return [.. Defs.Where(d => d.IsAudio && !d.IsCustom).OrderBy(d => d.Category, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>The CUSTOM effects (picture and audio), by category then name. They are not in <see cref="All"/> / <see cref="AudioAll"/>: the built-in list of the Effects panel never shows them, its Library (the books icon beside the magnifier) does.</summary>
    public static IReadOnlyList<ShaderEffectDefinition> Custom
    {
        get
        {
            lock (Gate)
                return [.. Defs.Where(d => d.IsCustom).OrderBy(d => d.Category, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>Every effect there is, built-in and custom, picture and audio. For lookups that must find any effect by name or renderer index (the renderer, scripts); never for a list shown to the user.</summary>
    public static IReadOnlyList<ShaderEffectDefinition> Every
    {
        get
        {
            lock (Gate)
                return [.. Defs];
        }
    }

    private static readonly HashSet<string> ProjectCustomIds = new(StringComparer.Ordinal);
    private static int _customRevision;

    /// <summary>Goes up whenever the user changed the custom effects (made, replaced), so the project knows it has unsaved changes. Loading a project does not count.</summary>
    public static int CustomRevision => Volatile.Read(ref _customRevision);

    /// <summary>The effect belongs to the open project: it is saved in the project file and goes away when another project is opened.</summary>
    internal static void MarkProjectCustom(string id)
    {
        lock (Gate)
            ProjectCustomIds.Add(id);
    }

    /// <summary>The self-contained JSON of every custom effect, for the project file.</summary>
    public static IReadOnlyList<string> CustomEmbeddedJson() => [.. Custom.Select(d => d.EmbeddedJson)];

    /// <summary>
    /// Opening a project: the custom effects of the project that was open go away, the ones saved in the new project come in. Built-in effects and custom effects that live in the user's own folders are never touched.
    /// </summary>
    public static void ReplaceProjectCustom(IEnumerable<string> json)
    {
        lock (Gate)
        {
            foreach (string id in ProjectCustomIds.ToList())
            {
                if (_byId.TryGetValue(id, out ShaderEffectDefinition? old) && old.IsCustom)
                    RemoveLocked(old);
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
                    if (_byId.ContainsKey(id))
                    {
                        if (_byId[id].IsCustom)
                            ProjectCustomIds.Add(id);
                        continue; // a built-in effect with this id wins
                    }
                    Add(Parse(o, baseFolder: RuntimeFolder, sourcePath: null));
                    ProjectCustomIds.Add(id);
                }
            }
            catch (Exception ex)
            {
                SparkyLogger.Log($"A custom effect stored in the project could not be read: {ex.Message}", "Effects");
            }
        }
        Changed?.Invoke();
    }

    private static void RemoveLocked(ShaderEffectDefinition def)
    {
        EffectImageSets.Release(def.ImageSets);
        Defs.Remove(def);
        var byId = new Dictionary<string, ShaderEffectDefinition>(_byId, StringComparer.Ordinal);
        var byDefId = new Dictionary<string, ShaderEffectDefinition>(_byDefId, StringComparer.Ordinal);
        byId.Remove(def.Id);
        byDefId.Remove(def.DefId);
        _byId = byId;
        _byDefId = byDefId;
    }

    /// <summary>Registers or replaces a user-saved preset and notifies the Effects panel to refresh.</summary>
    public static void RegisterPreset(ShaderEffectDefinition preset)
    {
        lock (Gate)
        {
            if (_byId.TryGetValue(preset.Id, out ShaderEffectDefinition? existing))
                RemoveLocked(existing);
            preset.ShaderIndex = _nextShaderIndex++;
            Add(preset);
        }
        Changed?.Invoke();
    }

    /// <summary>The effect with this id inside a clip's effects ("fx." + its id), or null when it is not an effect of the panel (or this machine does not have it).</summary>
    public static ShaderEffectDefinition? Find(string defId) => defId != null && _byDefId.TryGetValue(defId, out ShaderEffectDefinition? d) ? d : null;

    /// <summary>The effect with this library id (the "id" of its file).</summary>
    public static ShaderEffectDefinition? FindById(string id) => id != null && _byId.TryGetValue(id, out ShaderEffectDefinition? d) ? d : null;

    /// <summary>The effect system's view of an effect of the panel (what <c>EffectRegistry.Find</c> returns for its id). Null for a built-in effect or an unknown id.</summary>
    public static EffectDef? DefOf(string defId) => Find(defId)?.Def;

    /// <summary>Where the effect sits among all effects, after the built-in ones: the order in which a clip's effects are listed and run.</summary>
    public static int OrderOf(string defId) =>
        Find(defId) is { } d ? EffectRegistry.All.Count + (d.IsAudio ? 1000 + SparkyEdit.PlaybackPipeline.AudioOutput.AudioFxModes.OrderOf(d.AudioMode) : d.ShaderIndex) : int.MaxValue; // audio effects run in the mixer's fixed order

    /// <summary>How many effects of the panel the clip carries of one kind: picture (shader) effects, or audio effects. They have separate limits (see <see cref="ShaderEffectDefinition.MaxChain"/>, <see cref="ShaderEffectDefinition.MaxAudioChain"/>).</summary>
    public static int CountOn(Clip clip, bool audio)
    {
        int n = 0;
        if (clip.Effects != null)
        {
            for (int i = 0; i < clip.Effects.Items.Count; i++)
            {
                if (Find(clip.Effects.Items[i].Ref.DefId) is { } d && d.IsAudio == audio)
                    n++;
            }
        }
        return n;
    }

    /// <summary>
    /// True when the clip has no room for <paramref name="effect"/> (its kind's limit is reached). With no effect given: true when it has no room for either kind.
    /// </summary>
    public static bool IsFull(Clip clip, ShaderEffectDefinition? effect) =>
        effect != null
            ? CountOn(clip, effect.IsAudio) >= (effect.IsAudio ? ShaderEffectDefinition.MaxAudioChain : ShaderEffectDefinition.MaxChain)
            : CountOn(clip, false) >= ShaderEffectDefinition.MaxChain && CountOn(clip, true) >= ShaderEffectDefinition.MaxAudioChain;

    /// <summary>How many effects of the panel the clip carries, of both kinds together.</summary>
    public static int CountOn(Clip clip)
    {
        int n = 0;
        if (clip.Effects != null)
        {
            for (int i = 0; i < clip.Effects.Items.Count; i++)
            {
                if (Find(clip.Effects.Items[i].Ref.DefId) is { IsInternal: false })
                    n++;
            }
        }
        return n;
    }

    /// <summary>
    /// The effects of the panel that are on at least one of these clips, in the library's running order (what the Effect Controls panel shows after the built-in sections).
    /// </summary>
    public static List<EffectDef> AppliedTo(IReadOnlyList<Clip> targets)
    {
        // One entry per COPY of an effect (DefId + instance): the same effect added twice gets two sections, the second one named "Name 2"
        var found = new Dictionary<EffectRef, EffectDef>();
        foreach (Clip clip in targets)
        {
            if (clip.Effects == null)
                continue;
            foreach (EffectInstance inst in clip.Effects.Items)
            {
                if (!found.ContainsKey(inst.Ref) && Find(inst.Ref.DefId) is { } shown && (!shown.IsInternal || shown.DefId == SparkyEdit.RotoPanel.RotoMask.DefId) && DefOf(inst.Ref.DefId) is { } def)
                    found[inst.Ref] = inst.Ref.Instance == 0 ? def : def with { Instance = inst.Ref.Instance, Name = def.Name + " " + (inst.Ref.Instance + 1) };
            }
        }

        // The order the clips list them in (= the order they are drawn in): the first clip decides, effects only later clips have follow in the order they are met
        var result = new List<EffectDef>(found.Count);
        var seen = new HashSet<EffectRef>();
        foreach (Clip clip in targets)
        {
            if (clip.Effects == null)
                continue;
            foreach (EffectInstance inst in clip.Effects.Items)
            {
                if (found.TryGetValue(inst.Ref, out EffectDef? def) && seen.Add(inst.Ref))
                    result.Add(def);
            }
        }
        return result;
    }

    /// <summary>The lowest instance number of <paramref name="defId"/> that is not on <paramref name="clip"/> yet (0 when it has none): where a new copy of the effect goes.</summary>
    public static int NextFreeInstance(Clip clip, string defId)
    {
        if (clip.Effects == null)
            return 0;
        int id = 0;
        while (clip.Effects.Has(new EffectRef(defId, id)))
            id++;
        return id;
    }

    /// <summary>
    /// The effects of one clip that are switched on, in running order, at most <see cref="ShaderEffectDefinition.MaxChain"/> (what the renderer runs). Null for the usual clip without any
    /// (or with its master effect switch off): called for every layer of every frame, so it allocates nothing then.
    /// </summary>
    public static List<(ShaderEffectDefinition Def, EffectRef Ref)>? ChainOf(Clip clip, int? timelineFrame = null)
    {
        ClipEffects? effects = ClipTemplates.EffectiveEffects(clip, timelineFrame);
        if (!clip.FxEnabled || effects == null)
            return null;

        List<(ShaderEffectDefinition, EffectRef)>? chain = null;
        for (int i = 0; i < effects.Items.Count; i++)
        {
            EffectInstance inst = effects.Items[i];
            if (!inst.Enabled || Find(inst.Ref.DefId) is not { IsAudio: false, IsLogic: false } def)
                continue; // (an audio effect is not a shader: the mixer runs it; logic effects run in C#: Physics, Link, SpeedRamp)
            chain ??= new List<(ShaderEffectDefinition, EffectRef)>(ShaderEffectDefinition.MaxChain);
            if (chain.Count < ShaderEffectDefinition.MaxChain)
                chain.Add((def, inst.Ref));
        }
        return chain;
    }

    /// <summary>
    /// A project carries the effects it uses. When this machine does not have that id (no .speffect file for it) the embedded copy is added for this run, so the project plays the same
    /// everywhere. An effect the machine already has wins (the user's local file may be a newer version). Returns false when the text is unusable.
    /// </summary>
    public static bool RegisterEmbedded(string json)
    {
        try
        {
            JObject o = JObject.Parse(json);
            string? id = (string?)o["id"];
            if (string.IsNullOrWhiteSpace(id))
                return false;
            if (_byId.ContainsKey(id))
                return true;

            ShaderEffectDefinition def = Parse(o, baseFolder: RuntimeFolder, sourcePath: null); // "./folder" entries of an AI made effect are relative to Effects\AI
            lock (Gate)
                Add(def);
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            SparkyLogger.Log($"An effect stored in the project could not be read: {ex.Message}", "Effects");
            return false;
        }
    }

    // ------------------------------------------------------------------ effects made while the program runs (the MCP server)

    /// <summary>Where effects made while the program runs are kept: <c>%AppData%\SparkyEdit\Effects\AI</c>. They are found again at the next start like any other .speffect.</summary>
    public static string RuntimeFolder
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(string.IsNullOrEmpty(appData) ? AppContext.BaseDirectory : appData, "SparkyEdit", "Effects", "AI");
        }
    }

    private static bool IsRuntimeOwned(ShaderEffectDefinition def) =>
        def.SourcePath == null || def.SourcePath.StartsWith(RuntimeFolder, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Adds (or replaces) an effect while the program runs: <paramref name="o"/> is the content of a .speffect with its HLSL in "shaderSource". The Effects panel shows its card at once.
    /// Only an effect made this way can be replaced: the id of a file that ships with the program (or sits in the user's own Effects folder) is taken.
    /// The new definition gets its own renderer index, so the renderer compiles it afresh. Nothing is written to disk here: check that the shader compiles first, then
    /// <see cref="PersistRuntime"/>, or <see cref="RevertRuntime"/> when it does not. Throws (InvalidDataException / InvalidOperationException) with a message fit for the AI.
    /// </summary>
    public static ShaderEffectDefinition UpsertRuntime(JObject o, out ShaderEffectDefinition? previous)
    {
        string? id = (string?)o["id"];
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("it needs an \"id\"");

        ShaderEffectDefinition def = Parse(o, baseFolder: null, sourcePath: Path.Combine(RuntimeFolder, id + ".speffect"));
        if (def.IsAudio)
            throw new InvalidDataException("audio effects cannot be made this way");

        lock (Gate)
        {
            previous = _byId.TryGetValue(id, out ShaderEffectDefinition? existing) ? existing : null;
            if (previous != null && !IsRuntimeOwned(previous))
                throw new InvalidOperationException($"The id '{id}' belongs to an effect that ships with the program or sits in the user's Effects folder. Choose another id.");
            if (previous != null)
                Defs.Remove(previous);
            Add(def);
        }
        EffectImageSets.Release(previous?.ImageSets); // the new definition claimed its slots in Parse (the same folder = the same slot)
        Interlocked.Increment(ref _customRevision);
        Changed?.Invoke();
        return def;
    }

    /// <summary>Undoes <see cref="UpsertRuntime"/>: the effect before it comes back, or the id disappears when there was none.</summary>
    public static void RevertRuntime(string id, ShaderEffectDefinition? previous)
    {
        lock (Gate)
        {
            if (_byId.TryGetValue(id, out ShaderEffectDefinition? current))
            {
                EffectImageSets.Release(current.ImageSets);
                Defs.Remove(current);
                var byId = new Dictionary<string, ShaderEffectDefinition>(_byId, StringComparer.Ordinal);
                var byDefId = new Dictionary<string, ShaderEffectDefinition>(_byDefId, StringComparer.Ordinal);
                byId.Remove(id);
                byDefId.Remove(current.DefId);
                _byId = byId;
                _byDefId = byDefId;
            }
            if (previous != null)
            {
                EffectImageSets.Retain(previous.ImageSets);
                Add(previous);
            }
        }
        Changed?.Invoke();
    }

    /// <summary>Writes the effect made by <see cref="UpsertRuntime"/> to <see cref="RuntimeFolder"/> (<c>id.speffect</c> and <c>id.hlsl</c>), so it is there at the next start. Returns the .speffect path.</summary>
    public static string PersistRuntime(JObject o)
    {
        string id = (string?)o["id"] ?? throw new InvalidDataException("it needs an \"id\"");
        string source = (string?)o["shaderSource"] ?? throw new InvalidDataException("it needs a \"shaderSource\"");
        Directory.CreateDirectory(RuntimeFolder);

        var file = (JObject)o.DeepClone();
        file.Remove("shaderSource");
        file["shader"] = id + ".hlsl";

        File.WriteAllText(Path.Combine(RuntimeFolder, id + ".hlsl"), source, new UTF8Encoding(false));
        string path = Path.Combine(RuntimeFolder, id + ".speffect");
        File.WriteAllText(path, file.ToString(Newtonsoft.Json.Formatting.Indented), new UTF8Encoding(false));
        return path;
    }

    // ------------------------------------------------------------------ loading

    private static IEnumerable<string> Folders()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Effects");
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(appData))
            yield return Path.Combine(appData, "SparkyEdit", "Effects");
    }

    private static void LoadFolder(string folder)
    {
        if (!Directory.Exists(folder))
            return;

        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*.speffect", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            SparkyLogger.Log($"Could not list the effects folder '{folder}': {ex.Message}", "Effects");
            return;
        }

        foreach (string file in files)
        {
            try
            {
                JObject o = JObject.Parse(File.ReadAllText(file));
                ShaderEffectDefinition def = Parse(o, Path.GetDirectoryName(file), file);
                if (_byId.ContainsKey(def.Id))
                {
                    SparkyLogger.Log($"'{file}': the id '{def.Id}' is already taken, file skipped.", "Effects");
                    if (PaperDebug.IsPaper(def))
                        PaperDebug.Log($"!! '{file}' was SKIPPED: the id 'paper' is already taken by '{FindById(def.Id)?.SourcePath}'. The effect that runs is the OTHER file (a stale copy in the exe's Effects folder or in %APPDATA%\\SparkyEdit\\Effects?)", "1 definition");
                    continue;
                }
                lock (Gate)
                    Add(def);
            }
            catch (Exception ex)
            {
                SparkyLogger.Log($"'{file}' skipped: {ex.Message}", "Effects");
                if (Path.GetFileNameWithoutExtension(file).Equals(PaperDebug.EffectId, StringComparison.OrdinalIgnoreCase))
                    PaperDebug.Log($"!! '{file}' could not be loaded, so paper does not exist: {ex.GetType().Name}: {ex.Message}", "1 definition");
            }
        }
    }

    /// <summary>What the physics and link effects carry as their "shader": it never runs in a clip's chain, only the card's preview draws it (unchanged picture).</summary>
    private const string PhysicsPassThrough = "float4 Effect(EffectInput e) { return e.color; }";

    private const int MotionBlurPadStart = 7; // = MotionBlurMotion.PadFloat
    private const int MotionBlurPadEnd = 9;   // the first float after the two room floats

    /// <summary>How many floats a parameter of this type takes (slider / checkbox / dropdown 1, point 2, colour 4).</summary>
    private static int ParamFloatCount(string typeText) => typeText switch { "color" or "colour" => 4, "point" or "vector2" => 2, _ => 1 };

    private static ShaderEffectDefinition Parse(JObject o, string? baseFolder, string? sourcePath)
    {
        string? id = (string?)o["id"];
        string? name = (string?)o["name"];
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("it needs an \"id\" and a \"name\"");

        bool audio = string.Equals((string?)o["kind"], "audio", StringComparison.OrdinalIgnoreCase);
        bool physics = string.Equals((string?)o["kind"], "physics", StringComparison.OrdinalIgnoreCase);
        bool link = string.Equals((string?)o["kind"], "link", StringComparison.OrdinalIgnoreCase);
        bool speedRamp = string.Equals((string?)o["kind"], "speedramp", StringComparison.OrdinalIgnoreCase);
        bool smoothFrames = string.Equals((string?)o["kind"], "smoothframes", StringComparison.OrdinalIgnoreCase);
        bool posterizeTime = string.Equals((string?)o["kind"], "posterizetime", StringComparison.OrdinalIgnoreCase);
        bool reverse = string.Equals((string?)o["kind"], "reverse", StringComparison.OrdinalIgnoreCase);
        string audioMode = string.Empty;
        IReadOnlyList<EffectPass> passes = [];
        string? source = audio ? string.Empty : physics || link || speedRamp || smoothFrames || posterizeTime || reverse ? PhysicsPassThrough : (string?)o["shaderSource"];
        if (audio)
        {
            audioMode = ((string?)o["audioMode"] ?? string.Empty).Trim().ToLowerInvariant();
            if (!SparkyEdit.PlaybackPipeline.AudioOutput.AudioFxModes.IsKnown(audioMode) || audioMode == SparkyEdit.PlaybackPipeline.AudioOutput.AudioFxModes.Volume)
                throw new InvalidDataException("an audio effect needs an \"audioMode\": " + string.Join(", ", SparkyEdit.PlaybackPipeline.AudioOutput.AudioFxModes.FileModes));
        }
        else if (!physics && !link && !speedRamp && !smoothFrames && !reverse)
        {
            if (source == null && (string?)o["shader"] is { Length: > 0 } shaderFile)
            {
                if (baseFolder == null)
                    throw new InvalidDataException("\"shader\" names a file, but there is no folder to look in");
                source = File.ReadAllText(Path.GetFullPath(Path.Combine(baseFolder, shaderFile)));
            }
            if (string.IsNullOrWhiteSpace(source))
                throw new InvalidDataException("it needs a \"shader\" (a .hlsl file next to it) or a \"shaderSource\" (or \"kind\": \"audio\")");
            // Stage 06: "passes" = a multi pass effect: no Effect function, every pass names an entry (checked here, the errors name the pass)
            passes = EffectPasses.Parse(o["passes"], source);
            if (passes.Count == 0 && !source.Contains("Effect(", StringComparison.Ordinal))
                throw new InvalidDataException("the shader has to define float4 Effect(EffectInput e) (or the .speffect lists \"passes\", one entry function per pass)");
        }

        // The images the effect asks for (Resources\EffectTextures\<folder>, see EffectImageSets). Their macros are defined in front of the HLSL; the original text is kept for the project file.
        IReadOnlyList<EffectImageSet> imageSets = audio || physics || link || speedRamp || smoothFrames || reverse ? [] : EffectImageSets.Parse(o["textures"], baseFolder ?? (sourcePath != null ? Path.GetDirectoryName(sourcePath) : null));
        string rawSource = source ?? string.Empty;
        if (imageSets.Count > 0 && source != null)
            source = EffectImageSets.Prelude(imageSets) + source;
        if (passes.Count > 0 && source != null)
            source = "// " + EffectPasses.Marker + "\n" + source; // the renderer finds the multi pass marker in the source it is given

        var ps = new List<ShaderEffectParam>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        int offset = 0;
        bool floatlessKind = link || physics || speedRamp || smoothFrames || reverse;
        bool usesPad = source != null && source.Contains("sparky:pad", StringComparison.Ordinal);
        if (o["params"] is JArray arr)
        {
            foreach (JToken t in arr)
            {
                // A colour (four floats) starts on a float4 and a point (two) never straddles two of them: the shader reads each from one of the four float4
                string typeText = ((string?)t["type"] ?? "slider").Trim().ToLowerInvariant();
                if (typeText is "color" or "colour")
                    offset = (offset + 3) / 4 * 4;
                else if ((typeText is "point" or "vector2") && offset % 4 == 3)
                    offset++;

                // A pad effect (marker sparky:pad) receives the room around the picture in floats 7 and 8 (MotionBlurMotion.PadFloat, written by the scene builder every frame),
                // so no parameter of it may live there: later parameters start at float 9 instead. Effects with 7 or fewer floats are unaffected.
                if (usesPad && offset < MotionBlurPadEnd && offset + ParamFloatCount(typeText) > MotionBlurPadStart)
                    offset = MotionBlurPadEnd;

                // Float position 15 carries the master strength: a parameter that would touch it starts in the extended floats (position 16, a float4 boundary) instead
                if (!floatlessKind && offset <= ShaderEffectDefinition.StrengthSlot && offset + ParamFloatCount(typeText) > ShaderEffectDefinition.StrengthSlot)
                    offset = ShaderEffectDefinition.MaxFloats;

                ShaderEffectParam p = ParseParam(t, ps.Count, offset, keys);
                // Only a picture (shader) effect has to fit the renderer's room for floats (128 per effect: 16 in the constant buffer, the other 112 in the structured buffer g_FxPX, see ShaderEffectDefinition.TotalFloats).
                // The kinds without a shader (Link, Physics, Speed Ramp, Smooth Frames, Reverse) are never drawn: their parameters are read by name, and the packing above is bounds checked, so they only have a sanity limit.
                int floatRoom = link || physics || speedRamp || smoothFrames || reverse ? FloatlessMaxParamFloats : ShaderEffectDefinition.TotalFloats;
                if (offset + p.Count > floatRoom)
                {
                    SparkyLogger.Log($"Effect '{id}': the parameter '{p.Name}' does not fit (an effect of this kind has room for {floatRoom} floats), left out.", "Effects");
                    continue;
                }
                ps.Add(p);
                offset += p.Count;
            }
        }

        int index;
        lock (Gate)
            index = _nextShaderIndex++;

        string description = ((string?)o["description"] ?? string.Empty).Trim();
        if (description.Length == 0)
            SparkyLogger.Log($"Effect '{id}': it has no \"description\". Every effect needs one: it is what the AI reads in get_catalog to know what the effect does and when to use it.", "Effects");

        ShaderEffectDefinition parsed = new ShaderEffectDefinition
        {
            Id = id,
            Name = name,
            Description = description,
            Category = (string?)o["category"] ?? "General",
            Shader = source!,
            RawShader = rawSource,
            ImageSets = imageSets,
            Controls = audio || physics || link || speedRamp || smoothFrames || reverse ? [] : EffectData.Parse(o["controls"]),
            Passes = passes,
            IsAudio = audio,
            AudioMode = audioMode,
            IsPhysics = physics,
            IsLink = link,
            IsSpeedRamp = speedRamp,
            IsSmoothFrames = smoothFrames,
            IsPosterizeTime = posterizeTime,
            IsReverse = reverse,
            SingleInstance = (bool?)o["singleInstance"] ?? false,
            HasStrength = !physics && !link && !speedRamp && !smoothFrames && !reverse && ((bool?)o["strength"] ?? true), // "strength": false = no Strength slider and no mask (the effect is the whole look, e.g. Paper)
            Params = ps,
            ShaderIndex = index,
            SourcePath = sourcePath,
        };

        // Logger group "PaperDebug", stage 1 (does something only for the paper effect)
        if (PaperDebug.Enabled && PaperDebug.IsPaper(parsed))
        {
            string? paperHlslPath = baseFolder != null && (string?)o["shader"] is { Length: > 0 } paperHlslName ? Path.GetFullPath(Path.Combine(baseFolder, paperHlslName)) : null;
            PaperDebug.LogDefinition(parsed, sourcePath, paperHlslPath);
        }
        return parsed;
    }

    private static ShaderEffectParam ParseParam(JToken t, int index, int offset, HashSet<string> keys)
    {
        string name = (string?)t["name"] ?? $"Param {index + 1}";
        string type = ((string?)t["type"] ?? "slider").Trim().ToLowerInvariant();
        double min = (double?)t["min"] ?? 0.0;
        double max = (double?)t["max"] ?? 1.0;
        double step = Math.Max(0.0, (double?)t["step"] ?? 0.0);
        string unit = (string?)t["unit"] ?? string.Empty;

        List<string>? choices = t["choices"] is JArray ca ? new List<string>(ca.Select(c => (string?)c ?? string.Empty)) : null;
        ShaderParamKind kind = type switch
        {
            "number" => ShaderParamKind.Number,
            "checkbox" or "toggle" or "bool" or "boolean" => ShaderParamKind.Checkbox,
            "dropdown" or "choice" or "select" => ShaderParamKind.Dropdown,
            "color" or "colour" => ShaderParamKind.Color,
            "point" or "vector2" => ShaderParamKind.Point,
            _ => ShaderParamKind.Slider,
        };
        if (kind == ShaderParamKind.Dropdown && (choices == null || choices.Count < 2))
            kind = ShaderParamKind.Slider; // nothing to choose from
        if (kind != ShaderParamKind.Dropdown)
            choices = null;

        switch (kind)
        {
            case ShaderParamKind.Checkbox:
                min = 0;
                max = 1;
                step = 1;
                break;
            case ShaderParamKind.Dropdown:
                min = 0;
                max = choices!.Count - 1;
                step = 1;
                break;
            case ShaderParamKind.Color:
                min = 0;
                max = 1;
                step = 0.01;
                break;
        }

        // The default: a number (or true / false for a checkbox), or an array for a point / colour
        JToken? d = t["default"];
        int count = kind == ShaderParamKind.Color ? 4 : kind == ShaderParamKind.Point ? 2 : 1;
        var def = new double[count];
        if (d is JArray da)
        {
            for (int i = 0; i < count; i++)
                def[i] = i < da.Count ? (double?)da[i] ?? 0.0 : (kind == ShaderParamKind.Color && i == 3 ? 1.0 : 0.0);
        }
        else if (d != null && d.Type == JTokenType.Boolean)
        {
            def[0] = (bool)d ? 1.0 : 0.0;
        }
        else if (d != null)
        {
            def[0] = (double?)d ?? min;
            if (kind == ShaderParamKind.Color)
                def[3] = 1.0;
        }
        else
        {
            def[0] = min;
            if (kind == ShaderParamKind.Color)
                def[3] = 1.0;
        }

        if (kind is ShaderParamKind.Slider or ShaderParamKind.Dropdown or ShaderParamKind.Checkbox or ShaderParamKind.Number)
            def[0] = Math.Clamp(def[0], Math.Min(min, max), Math.Max(min, max));

        int decimals = (int?)t["decimals"] ?? (kind == ShaderParamKind.Color ? 3 : (step >= 1.0 || kind is ShaderParamKind.Checkbox or ShaderParamKind.Dropdown ? 0 : 2));
        return new ShaderEffectParam(UniqueKey((string?)t["key"] ?? name, keys), name, kind, offset, def, min, max, step, unit, decimals, choices, (bool?)t["hidden"] ?? false);
    }

    /// <summary>A parameter key: the given text in lower case with only letters and digits (the file format keeps keys forever, so they must not depend on the order of the params), unique inside the effect.</summary>
    private static string UniqueKey(string text, HashSet<string> taken)
    {
        var sb = new StringBuilder();
        foreach (char c in text.Trim())
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        string key = sb.Length > 0 ? sb.ToString() : "param";
        string unique = key;
        for (int n = 2; !taken.Add(unique); n++)
            unique = key + n;
        return unique;
    }

    private static void Add(ShaderEffectDefinition def)
    {
        if (!def.IsInternal)
            Defs.Add(def);
        _byId = new Dictionary<string, ShaderEffectDefinition>(_byId, StringComparer.Ordinal) { [def.Id] = def }; // copy on write: readers never lock
        _byDefId = new Dictionary<string, ShaderEffectDefinition>(_byDefId, StringComparer.Ordinal) { [def.DefId] = def };
    }
}
