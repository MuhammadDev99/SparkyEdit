namespace SparkyEdit.Mcp.Simple;

using Newtonsoft.Json.Linq;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.ScriptPanel.Api;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Translates declarative JSON timeline operations (standard pixels, timeline seconds, CSS easings)
/// into a single atomic <c>Sparky</c> C# script executed inside one undo step.
/// </summary>
internal static class PlaceExecutor
{
    private static readonly Regex CubicBezierPattern = new(
        @"^cubic-bezier\(\s*([+-]?\d*\.?\d+)\s*,\s*([+-]?\d*\.?\d+)\s*,\s*([+-]?\d*\.?\d+)\s*,\s*([+-]?\d*\.?\d+)\s*\)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SpringPattern = new(
        @"^spring(?:\(([^)]*)\))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Converts canvas pixels (or 0..1 normalized coordinates) into SparkyEdit's <c>SetPosition(x, y)</c> units.
    /// By default <paramref name="origin"/> is <c>"center"</c> (0,0 = frame center, +x right, +y down).
    /// With <c>"top-left"</c>, (0,0) is top-left and (canvasW, canvasH) is bottom-right.
    /// </summary>
    public static (double PosX, double PosY) PixelToSparkyPosition(
        double x, double y, double canvasW, double canvasH, bool normalized = false, string origin = "center")
    {
        double w = Math.Max(1.0, canvasW);
        double h = Math.Max(1.0, canvasH);
        double xPx = normalized ? x * w : x;
        double yPx = normalized ? y * h : y;

        bool topLeft = string.Equals(origin, "top-left", StringComparison.OrdinalIgnoreCase);
        double dxPct = topLeft ? ((xPx / w) - 0.5) * 100.0 : (xPx / w) * 100.0;
        double dyPct = topLeft ? ((yPx / h) - 0.5) * 100.0 : (yPx / h) * 100.0;

        double posX = dxPct / ScenePolicy.PositionPercentOfCanvas;
        double posY = dyPct / ScenePolicy.PositionPercentOfCanvas * (ScenePolicy.PositionYPointsDown ? 1.0 : -1.0);
        return (posX, posY);
    }

    /// <summary>Maps familiar CSS easing names, <c>cubic-bezier(...)</c>, and <c>spring</c> to valid SparkyEdit easing names.</summary>
    public static string MapCssEasing(string? ease)
    {
        if (string.IsNullOrWhiteSpace(ease))
            return "inOutCubic";

        string raw = ease.Trim();
        string lower = raw.ToLowerInvariant();

        switch (lower)
        {
            case "linear": return "linear";
            case "ease": return "inOutCubic";
            case "ease-in": return "inCubic";
            case "ease-out": return "outCubic";
            case "ease-in-out": return "inOutCubic";
            case "bounce": return "outBounce";
            case "elastic": return "outElastic";
        }

        if (SpringPattern.IsMatch(lower))
            return "outBack:2.2";

        Match cb = CubicBezierPattern.Match(lower);
        if (cb.Success)
        {
            double x1 = double.Parse(cb.Groups[1].Value, CultureInfo.InvariantCulture);
            double y1 = double.Parse(cb.Groups[2].Value, CultureInfo.InvariantCulture);
            double x2 = double.Parse(cb.Groups[3].Value, CultureInfo.InvariantCulture);
            double y2 = double.Parse(cb.Groups[4].Value, CultureInfo.InvariantCulture);

            if (y1 > 1.01 || y2 > 1.01 || y1 < -0.01 || y2 < -0.01)
                return "outBack";
            if (x1 < 0.25 && x2 <= 0.35)
                return "outExpo";
            if (x1 > 0.5 && x2 >= 0.7)
                return "inCubic";
            if (x1 < 0.3 && x2 > 0.6)
                return "outCubic";
            return "inOutCubic";
        }

        // Allow direct Sparky easing names (e.g., "outExpo", "outBack:2.5")
        try
        {
            return Easing.Parse(raw).Name;
        }
        catch (ArgumentException)
        {
            return "inOutCubic";
        }
    }

    /// <summary>Returns the closest matching candidates for self-healing error messages.</summary>
    public static IReadOnlyList<string> SuggestClosest(string input, IEnumerable<string> valid, int max = 6)
    {
        string q = (input ?? string.Empty).Trim().ToLowerInvariant();
        return valid
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(v =>
            {
                string vl = v.ToLowerInvariant();
                if (vl == q) return 0;
                if (vl.Contains(q, StringComparison.Ordinal) || q.Contains(vl, StringComparison.Ordinal)) return 1;
                return 2 + Levenshtein(q, vl);
            })
            .ThenBy(v => v, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToArray();
    }

    private static int Levenshtein(string a, string b)
    {
        int[,] d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
            }
        }
        return d[a.Length, b.Length];
    }

    /// <summary>Compiles declarative <c>ops</c> into a single atomic C# script.</summary>
    public static (string? Script, string? Error) BuildScript(JArray ops, double canvasW, double canvasH)
    {
        if (ops.Count == 0)
            return (null, "ops must contain at least one operation.");

        var sb = new StringBuilder();
        sb.AppendLine("var _refs = new System.Collections.Generic.Dictionary<string, ClipHandle>();");
        sb.AppendLine("var _starts = new System.Collections.Generic.Dictionary<string, double>();");
        sb.AppendLine("ClipHandle? _last = null;");

        for (int i = 0; i < ops.Count; i++)
        {
            if (ops[i] is not JObject op)
                return (null, $"ops[{i}] must be an object.");

            string kind = (Args.Str(op, "op") ?? Args.Str(op, "type") ?? string.Empty).Trim().ToLowerInvariant();
            if (kind.Length == 0)
                return (null, $"ops[{i}] is missing 'op' (valid: add, text, move, trim, delete, transform, animate, keyframe, effect, blend, transition).");

            string varName = $"_c{i}";
            string? refKey = Args.Str(op, "ref");

            switch (kind)
            {
                case "add":
                {
                    string? assetName = Args.Str(op, "asset");
                    int? assetId = Args.Int(op, "asset_id");
                    if (string.IsNullOrWhiteSpace(assetName) && assetId == null)
                        return (null, $"ops[{i}] (add): pass 'asset' (name) or 'asset_id'.");
                    int track = Math.Max(0, Args.Int(op, "track") ?? 1);
                    double start = Math.Max(0, Args.Num(op, "start") ?? 0);
                    double? dur = Args.Num(op, "duration");
                    string assetExpr = assetId != null
                        ? $"Sparky.Assets.Get({assetId.Value}) ?? throw new Exception(\"Asset #{assetId.Value} not found\")"
                        : $"Sparky.Assets.Find({Lit(assetName!)}) ?? throw new Exception(\"Asset '{Esc(assetName!)}' not found\")";
                    string durArg = dur != null ? $", duration: {N(Math.Max(0.05, dur.Value))}" : string.Empty;
                    sb.AppendLine($"var {varName} = Sparky.Timeline.AddClip({assetExpr}, track: {track}, start: {N(start)}{durArg});");
                    sb.AppendLine($"_last = {varName};");
                    if (!string.IsNullOrWhiteSpace(refKey))
                    {
                        sb.AppendLine($"_refs[{Lit(refKey!)}] = {varName};");
                        sb.AppendLine($"_starts[{Lit(refKey!)}] = {N(start)};");
                    }
                    AppendInlineProps(sb, varName, op, canvasW, canvasH, start);
                    break;
                }
                case "text":
                {
                    string content = Args.Str(op, "text") ?? Args.Str(op, "content") ?? string.Empty;
                    if (content.Length == 0)
                        return (null, $"ops[{i}] (text): 'text' is required.");
                    int track = Math.Max(0, Args.Int(op, "track") ?? 2);
                    double start = Math.Max(0, Args.Num(op, "start") ?? 0);
                    double dur = Math.Max(0.1, Args.Num(op, "duration") ?? 3.0);
                    double size = Math.Clamp(Args.Num(op, "size") ?? Args.Num(op, "font_size") ?? 80, 8, 600);
                    string color = Args.Str(op, "color") ?? "#FFFFFF";
                    string? font = Args.Str(op, "font");
                    string fontArg = string.IsNullOrWhiteSpace(font) ? string.Empty : $", font: {Lit(font!)}";
                    sb.AppendLine($"var {varName} = Sparky.Timeline.AddText({Lit(content)}, track: {track}, start: {N(start)}, duration: {N(dur)}, size: {N(size)}, color: {Lit(color)}{fontArg});");
                    sb.AppendLine($"_last = {varName};");
                    if (!string.IsNullOrWhiteSpace(refKey))
                    {
                        sb.AppendLine($"_refs[{Lit(refKey!)}] = {varName};");
                        sb.AppendLine($"_starts[{Lit(refKey!)}] = {N(start)};");
                    }
                    AppendInlineProps(sb, varName, op, canvasW, canvasH, start);
                    break;
                }
                case "move":
                case "trim":
                case "delete":
                case "transform":
                case "animate":
                case "keyframe":
                case "effect":
                case "blend":
                {
                    (string? resolveExpr, string? startExpr, string? err) = ResolveTarget(op, i);
                    if (err != null)
                        return (null, err);
                    sb.AppendLine($"var {varName} = {resolveExpr};");
                    sb.AppendLine($"double {varName}_start = {startExpr};");
                    sb.AppendLine($"_last = {varName};");

                    if (kind == "delete")
                    {
                        sb.AppendLine($"{varName}.Delete();");
                    }
                    else if (kind == "move")
                    {
                        double? start = Args.Num(op, "start");
                        int? track = Args.Int(op, "track");
                        if (start == null)
                            return (null, $"ops[{i}] (move): 'start' is required.");
                        string trackArg = track != null ? $", track: {Math.Max(0, track.Value)}" : string.Empty;
                        sb.AppendLine($"{varName}.MoveTo({N(Math.Max(0, start.Value))}{trackArg});");
                    }
                    else if (kind == "trim")
                    {
                        if (Args.Num(op, "start") is { } s)
                            sb.AppendLine($"{varName}.TrimStart({N(s)});");
                        if (Args.Num(op, "end") is { } e)
                            sb.AppendLine($"{varName}.TrimEnd({N(e)});");
                    }
                    else if (kind == "transform")
                    {
                        AppendInlineProps(sb, varName, op, canvasW, canvasH, null, $"{varName}_start");
                    }
                    else if (kind == "blend")
                    {
                        string? mode = Args.Str(op, "blend_mode") ?? Args.Str(op, "mode");
                        if (string.IsNullOrWhiteSpace(mode))
                            return (null, $"ops[{i}] (blend): 'blend_mode' is required.");
                        sb.AppendLine($"{varName}.SetBlendMode({Lit(mode!)});");
                    }
                    else if (kind == "effect")
                    {
                        string? fxId = Args.Str(op, "effect") ?? Args.Str(op, "id");
                        if (string.IsNullOrWhiteSpace(fxId))
                            return (null, $"ops[{i}] (effect): 'effect' id is required.");
                        sb.AppendLine($"var {varName}_fx = {varName}.Effect({Lit(fxId!)});");
                        if (op["params"] is JObject prms)
                        {
                            foreach (JProperty p in prms.Properties())
                            {
                                string valExpr = ToScriptArgs(p.Value);
                                if (valExpr.Length > 0)
                                    sb.AppendLine($"{varName}_fx.Set({Lit(p.Name)}, {valExpr});");
                            }
                        }
                    }
                    else if (kind is "animate" or "keyframe")
                    {
                        string param = (Args.Str(op, "param") ?? "scale").Trim();
                        string fxName = Args.Str(op, "effect") ?? DefaultEffectForParam(param);
                        string sparkyParam = MapParamName(param);
                        string ease = MapCssEasing(Args.Str(op, "ease"));

                        if (kind == "animate")
                        {
                            double t0 = Args.Num(op, "t0") ?? Args.Num(op, "start") ?? 0;
                            double t1 = Args.Num(op, "t1") ?? Args.Num(op, "end") ?? (t0 + 0.5);
                            if (op["from"] == null || op["to"] == null)
                                return (null, $"ops[{i}] (animate): 'from' and 'to' are required.");

                            string fromExpr = ConvertValueExpr(param, op["from"]!, canvasW, canvasH, op);
                            string toExpr = ConvertValueExpr(param, op["to"]!, canvasW, canvasH, op);
                            sb.AppendLine($"{varName}.Effect({Lit(fxName)}).Animate({Lit(sparkyParam)}, Math.Max(0, {N(t0)} - {varName}_start), {fromExpr}, Math.Max(0, {N(t1)} - {varName}_start), {toExpr}, {Lit(ease)});");
                        }
                        else
                        {
                            double t = Args.Num(op, "time") ?? Args.Num(op, "t") ?? 0;
                            if (op["value"] == null)
                                return (null, $"ops[{i}] (keyframe): 'value' is required.");
                            string valExpr = ConvertValueExpr(param, op["value"]!, canvasW, canvasH, op);
                            sb.AppendLine($"{varName}.Effect({Lit(fxName)}).Key({Lit(sparkyParam)}, Math.Max(0, {N(t)} - {varName}_start), {valExpr});");
                        }
                    }
                    break;
                }
                case "transition":
                {
                    int? aId = Args.Int(op, "from_clip_id") ?? Args.Int(op, "clip_id");
                    string transId = Args.Str(op, "transition") ?? Args.Str(op, "id") ?? "crossdissolve";
                    double dur = Math.Clamp(Args.Num(op, "duration") ?? 0.5, 0.05, 10.0);
                    if (aId == null)
                        return (null, $"ops[{i}] (transition): 'from_clip_id' is required.");
                    sb.AppendLine($"Sparky.Timeline.AddTransition(Sparky.Timeline.Clip({aId.Value})!, {Lit(transId)}, {N(dur)});");
                    break;
                }
                default:
                {
                    var suggestions = SuggestClosest(kind, ["add", "text", "move", "trim", "delete", "transform", "animate", "keyframe", "effect", "blend", "transition"]);
                    return (null, $"ops[{i}]: unknown op '{kind}'. Did you mean: {string.Join(", ", suggestions)}?");
                }
            }
        }

        sb.AppendLine("Log(\"Applied \" + " + ops.Count + " + \" timeline op(s).\");");
        return (sb.ToString(), null);
    }

    private static (string? ResolveExpr, string? StartExpr, string? Error) ResolveTarget(JObject op, int index)
    {
        if (Args.Str(op, "target_ref") is { Length: > 0 } tref)
            return ($"_refs[{Lit(tref)}]", $"_starts[{Lit(tref)}]", null);
        if (Args.Int(op, "clip_id") is { } cid)
            return ($"(Sparky.Timeline.Clip({cid}) ?? throw new Exception(\"Clip #{cid} not found\"))", $"Sparky.Timeline.Clip({cid})!.Start", null);
        if (Args.Bool(op, "last") == true)
            return ("(_last ?? throw new Exception(\"No previous clip in this batch\"))", "_last!.Start", null);
        return (null, null, $"ops[{index}]: specify 'clip_id', 'target_ref', or 'last: true'.");
    }

    private static void AppendInlineProps(StringBuilder sb, string varName, JObject op, double canvasW, double canvasH, double? knownStart, string? startVar = null)
    {
        bool norm = Args.Bool(op, "normalized") ?? false;
        string origin = Args.Str(op, "origin") ?? "center";
        if (op["x"] != null || op["y"] != null)
        {
            double x = Args.Num(op, "x") ?? (string.Equals(origin, "top-left", StringComparison.OrdinalIgnoreCase) ? (norm ? 0.5 : canvasW * 0.5) : 0.0);
            double y = Args.Num(op, "y") ?? (string.Equals(origin, "top-left", StringComparison.OrdinalIgnoreCase) ? (norm ? 0.5 : canvasH * 0.5) : 0.0);
            (double px, double py) = PixelToSparkyPosition(x, y, canvasW, canvasH, norm, origin);
            sb.AppendLine($"{varName}.SetPosition({N(px)}, {N(py)});");
        }
        if (Args.Num(op, "scale") is { } sc)
            sb.AppendLine($"{varName}.SetScale({N(sc)});");
        if (Args.Num(op, "rotation") is { } rot)
            sb.AppendLine($"{varName}.SetRotation({N(rot)});");
        if (Args.Num(op, "opacity") is { } opa)
            sb.AppendLine($"{varName}.SetOpacity({N(Math.Clamp(opa, 0, 100))});");
        if (Args.Str(op, "blend_mode") is { Length: > 0 } blend)
            sb.AppendLine($"{varName}.SetBlendMode({Lit(blend)});");
        _ = knownStart;
        _ = startVar;
    }

    private static string DefaultEffectForParam(string param) => param.ToLowerInvariant() switch
    {
        "opacity" => "opacity",
        "level" or "volume" => "volume",
        _ => "transform",
    };

    private static string MapParamName(string param) => param.ToLowerInvariant() switch
    {
        "x" or "y" or "position" => "position",
        "scale" => "scale",
        "rotation" or "rot" => "rotation",
        "opacity" => "opacity",
        "volume" or "level" => "level",
        _ => param,
    };

    private static string ConvertValueExpr(string param, JToken val, double canvasW, double canvasH, JObject op)
    {
        string p = param.ToLowerInvariant();
        if (p == "position" && val is JArray { Count: >= 2 } arr)
        {
            bool norm = Args.Bool(op, "normalized") ?? false;
            string origin = Args.Str(op, "origin") ?? "center";
            double x = (double)arr[0];
            double y = (double)arr[1];
            (double px, double py) = PixelToSparkyPosition(x, y, canvasW, canvasH, norm, origin);
            return $"new double[] {{ {N(px)}, {N(py)} }}";
        }
        if (p == "scale" && (val.Type == JTokenType.Float || val.Type == JTokenType.Integer))
        {
            double s = (double)val;
            return $"new double[] {{ {N(s)}, {N(s)}, {N(s)} }}";
        }
        if (p == "rotation" && (val.Type == JTokenType.Float || val.Type == JTokenType.Integer))
        {
            double r = (double)val;
            return $"new double[] {{ 0, 0, {N(r)} }}";
        }
        if (val is JArray a)
            return $"new double[] {{ {string.Join(", ", a.Select(v => N((double)v)))} }}";
        return N((double)val);
    }

    private static string ToScriptArgs(JToken val)
    {
        if (val is JArray arr)
            return string.Join(", ", arr.Select(v => v.Type == JTokenType.String ? Lit((string)v!) : N((double)v)));
        if (val.Type == JTokenType.String)
            return Lit((string)val!);
        if (val.Type == JTokenType.Boolean)
            return (bool)val ? "true" : "false";
        if (val.Type is JTokenType.Integer or JTokenType.Float)
            return N((double)val);
        return string.Empty;
    }

    private static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
    private static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
    private static string Lit(string s) => "\"" + Esc(s) + "\"";

    public static Task<McpResult> ExecuteAsync(McpTools tools, JArray ops, double canvasW, double canvasH, double? previewAt, CancellationToken ct)
    {
        (string? script, string? err) = BuildScript(ops, canvasW, canvasH);
        if (err != null || script == null)
            return Task.FromResult(McpResult.Error(err ?? "Could not build timeline script."));
        return tools.RunScriptCodeAsync(script, previewAt, ct);
    }
}
