namespace SparkyEdit.Mcp.Creator;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// The optional <c>preview</c> argument of create_effect / create_transition / preview_effect / preview_transition (VFX Unlock, Stage 02).
/// Pure: parsing and validation only (no GPU, no editor), so a mistake in the arguments is reported before anything is drawn.
/// With no <c>preview</c> at all, <see cref="IsDefault"/> is true and the tools draw exactly what they always did (3 stills for an effect, 5 for a transition).
/// </summary>
internal sealed class PreviewOptions
{
    public const int MinFrames = 3;
    public const int MaxFrames = 24;
    public const int DefaultFrames = 12;

    /// <summary>Widest finished picture in pixels (MCP clients truncate or refuse bigger ones).</summary>
    public const int MaxSheetWidth = 1600;

    /// <summary>True when the caller gave no preview object: keep the old, fixed picture.</summary>
    public bool IsDefault { get; private init; } = true;

    /// <summary>"sample" (default), "portrait", "city", "alpha", "clip:&lt;id&gt;" or "asset:&lt;name&gt;".</summary>
    public string Source { get; private init; } = "sample";

    /// <summary>Transitions only: the arriving picture. Null = a second built-in sample.</summary>
    public string? SourceB { get; private init; }

    public int Frames { get; private init; } = DefaultFrames;

    /// <summary>Explicit times (effect: seconds into the 5 s window; transition: progress 0..1). Null = <see cref="Frames"/> evenly spread.</summary>
    public IReadOnlyList<double>? Times { get; private init; }

    /// <summary>Parameter values to preview with instead of the defaults: key -> 1 to 4 numbers.</summary>
    public IReadOnlyDictionary<string, double[]> Params { get; private init; } = new Dictionary<string, double[]>();

    /// <summary>1 = small (256 x 144 cells), 2 = medium (512 x 288 cells).</summary>
    public int Scale { get; private init; } = 1;

    public bool Strip { get; private init; }

    /// <summary>Ids of built-in effects / transitions to draw underneath as extra rows (at most 3).</summary>
    public IReadOnlyList<string> Compare { get; private init; } = [];

    public static PreviewOptions Default { get; } = new();

    /// <summary>Reads <c>a["preview"]</c> and <c>a["compare"]</c> (a models sometimes sends an object as a string: accept both). Returns null and a message when something is wrong.</summary>
    public static PreviewOptions? Parse(JObject args, bool transition, out string? problem)
    {
        problem = null;
        JToken? raw = args["preview"];
        if (raw is { Type: JTokenType.String })
        {
            try
            {
                raw = JToken.Parse((string)raw!);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                problem = "preview has to be an object, e.g. { \"source\": \"portrait\", \"frames\": 12 }.";
                return null;
            }
        }

        JToken? compareRaw = args["compare"] ?? (raw as JObject)?["compare"];
        if (raw == null || raw.Type == JTokenType.Null)
        {
            // "compare" alone is allowed: it keeps the default pictures and only adds rows
            if (compareRaw == null)
                return Default;
            raw = new JObject();
        }
        if (raw is not JObject o)
        {
            problem = "preview has to be an object, e.g. { \"source\": \"portrait\", \"frames\": 12 }.";
            return null;
        }

        string source = ((string?)o["source"] ?? "sample").Trim();
        if (!ValidSource(source, out problem))
            return null;
        string? sourceB = null;
        if (o["sourceB"] != null && o["sourceB"]!.Type != JTokenType.Null)
        {
            if (!transition)
            {
                problem = "sourceB is only for transitions (the arriving picture).";
                return null;
            }
            sourceB = ((string?)o["sourceB"] ?? string.Empty).Trim();
            if (!ValidSource(sourceB, out problem))
                return null;
        }

        int frames = DefaultFrames;
        if (o["frames"] != null)
        {
            if (!TryNumber(o["frames"]!, out double f) || f < MinFrames || f > MaxFrames)
            {
                problem = $"frames has to be a whole number from {MinFrames} to {MaxFrames}.";
                return null;
            }
            frames = (int)Math.Round(f);
        }

        List<double>? times = null;
        if (o["times"] is JArray ta)
        {
            times = new List<double>(ta.Count);
            foreach (JToken t in ta)
            {
                if (!TryNumber(t, out double v) || v < 0)
                {
                    problem = "times has to be a list of numbers, 0 or more (effect: seconds, 0 to 5; transition: progress, 0 to 1).";
                    return null;
                }
                times.Add(transition ? Math.Clamp(v, 0.0, 1.0) : Math.Min(v, 5.0));
            }
            if (times.Count is < 1 or > MaxFrames)
            {
                problem = $"times needs 1 to {MaxFrames} entries.";
                return null;
            }
        }
        else if (o["times"] != null && o["times"]!.Type != JTokenType.Null)
        {
            problem = "times has to be a list of numbers.";
            return null;
        }

        var values = new Dictionary<string, double[]>(StringComparer.Ordinal);
        if (o["params"] is JObject po)
        {
            foreach (JProperty p in po.Properties())
            {
                double[]? v = Numbers(p.Value);
                if (v == null || v.Length is < 1 or > 4)
                {
                    problem = $"params.{p.Name} has to be a number, a boolean, or a list of 1 to 4 numbers.";
                    return null;
                }
                values[p.Name] = v;
            }
        }
        else if (o["params"] != null && o["params"]!.Type != JTokenType.Null)
        {
            problem = "params has to be an object: { \"amount\": 80 } (keys as in run_script).";
            return null;
        }

        int scale = 1;
        string? size = (string?)o["size"];
        if (size != null)
        {
            switch (size.Trim().ToLowerInvariant())
            {
                case "small": scale = 1; break;
                case "medium": scale = 2; break;
                default:
                    problem = "size has to be \"small\" or \"medium\".";
                    return null;
            }
        }

        bool strip = false;
        string? layout = (string?)o["layout"];
        if (layout != null)
        {
            switch (layout.Trim().ToLowerInvariant())
            {
                case "grid": strip = false; break;
                case "strip": strip = true; break;
                default:
                    problem = "layout has to be \"grid\" or \"strip\".";
                    return null;
            }
        }

        var compare = new List<string>();
        if (compareRaw is JArray ca)
        {
            foreach (JToken c in ca)
            {
                string id = ((string?)c ?? string.Empty).Trim();
                if (id.Length > 0 && !compare.Contains(id))
                    compare.Add(id);
            }
            if (compare.Count > 3)
                compare.RemoveRange(3, compare.Count - 3);
        }
        else if (compareRaw != null && compareRaw.Type != JTokenType.Null)
        {
            problem = "compare has to be a list of up to 3 built-in ids, e.g. [\"glitch\", \"wave\"].";
            return null;
        }

        return new PreviewOptions
        {
            IsDefault = false,
            Source = source,
            SourceB = sourceB,
            Frames = frames,
            Times = times,
            Params = values,
            Scale = scale,
            Strip = strip,
            Compare = compare,
        };
    }

    /// <summary>The times to draw: explicit ones, else <see cref="Frames"/> evenly spread over 0..<paramref name="span"/> (both ends included).</summary>
    public double[] Resolve(double span)
    {
        if (Times != null)
        {
            var explicitTimes = new double[Times.Count];
            for (int i = 0; i < explicitTimes.Length; i++)
                explicitTimes[i] = Math.Min(Times[i], span);
            return explicitTimes;
        }

        var result = new double[Frames];
        for (int i = 0; i < result.Length; i++)
            result[i] = span * i / (result.Length - 1);
        return result;
    }

    /// <summary>Columns of the sheet for <paramref name="count"/> cells of <paramref name="cellWidth"/> pixels: a strip is one row (as far as the width limit allows), a grid wraps at about 4 to 6 columns.</summary>
    public int Columns(int count, int cellWidth)
    {
        int fit = Math.Max(1, (MaxSheetWidth - 4) / (cellWidth + 4));
        int wanted = Strip ? count : (count <= 4 ? count : count <= 12 ? 4 : 6);
        return Math.Clamp(Math.Min(wanted, fit), 1, Math.Max(1, count));
    }

    private static bool ValidSource(string source, out string? problem)
    {
        problem = null;
        string s = source.ToLowerInvariant();
        if (s is "sample" or "portrait" or "city" or "alpha")
            return true;
        if ((s.StartsWith("clip:", StringComparison.Ordinal) || s.StartsWith("asset:", StringComparison.Ordinal)) && s.IndexOf(':') < s.Length - 1)
            return true;
        problem = $"preview source '{source}' is not known. Use \"sample\", \"portrait\", \"city\", \"alpha\", \"clip:<clip id>\" or \"asset:<asset name>\".";
        return false;
    }

    private static bool TryNumber(JToken t, out double value)
    {
        value = 0;
        if (t.Type is JTokenType.Integer or JTokenType.Float)
        {
            value = (double)t;
            return double.IsFinite(value);
        }
        return t.Type == JTokenType.String && double.TryParse((string?)t, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private static double[]? Numbers(JToken t)
    {
        if (t.Type == JTokenType.Boolean)
            return new[] { (bool)t ? 1.0 : 0.0 };
        if (TryNumber(t, out double one))
            return new[] { one };
        if (t is JArray arr)
        {
            var list = new double[arr.Count];
            for (int i = 0; i < list.Length; i++)
            {
                if (!TryNumber(arr[i], out list[i]))
                    return null;
            }
            return list;
        }
        return null;
    }
}
