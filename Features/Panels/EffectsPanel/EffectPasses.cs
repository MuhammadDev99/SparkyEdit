namespace SparkyEdit.EffectsPanel;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// One pass of a MULTI PASS effect (Stage 06 of the VFX unlock plan, <c>"passes"</c> in a .speffect). The pass runs the HLSL function <see cref="Entry"/> (<c>float4 Entry(EffectInput e)</c>) into a texture of its own.
/// <see cref="Input"/> is -1 (the effect's input picture, "source") or the index of an EARLIER pass; <see cref="Extra"/> are earlier passes the pass can read with <c>FetchPass(SPARKY_PASS_NAME, uv)</c>.
/// </summary>
/// <param name="Packed">The pass's output is R11G11B10F (opaque pyramids, half the memory traffic) instead of RGBA16F. Never the last pass.</param>
public sealed record EffectPass(string Name, string Entry, float Scale, int Input, IReadOnlyList<int> Extra, bool Packed);

/// <summary>Reads, checks and writes the <c>"passes"</c> of a .speffect. Every error names the offending pass, so the AI that wrote the effect can fix exactly that.</summary>
public static class EffectPasses
{
    /// <summary>Most passes one effect can have (the renderer's MultiWork::kMax).</summary>
    public const int MaxPasses = 8;

    /// <summary>Most extra textures one pass can read.</summary>
    public const int MaxExtras = 3;

    /// <summary>Smallest and biggest <c>scale</c> (relative to the effect's pass size; the renderer clamps the result to at least 16 px).</summary>
    public const float MinScale = 0.0625f, MaxScale = 1f;

    /// <summary>The marker the renderer looks for in the source (Native/SceneRenderer/Shaders/MultiPassShaders.h).</summary>
    public const string Marker = "sparky:multipass";

    private static readonly Regex NameRule = new(@"^[A-Za-z][A-Za-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>Parses <paramref name="token"/> (the "passes" array) against the effect's HLSL <paramref name="source"/>. Null / missing = a normal one pass effect (an empty list). Throws <see cref="InvalidDataException"/>.</summary>
    public static IReadOnlyList<EffectPass> Parse(JToken? token, string source)
    {
        if (token == null || token.Type == JTokenType.Null)
            return [];
        if (token is not JArray arr)
            throw new InvalidDataException("\"passes\" must be an array of {name, entry, scale, input, extra}");
        if (arr.Count == 0)
            return [];
        if (arr.Count > MaxPasses)
            throw new InvalidDataException($"an effect can have at most {MaxPasses} passes, \"passes\" has {arr.Count}");
        if (source.Contains("sparky:pad", StringComparison.Ordinal))
            throw new InvalidDataException("a multi pass effect cannot carry sparky:pad (the room around the picture is not supported with \"passes\" yet): remove the marker, or make it a one pass effect");
        bool matte = source.Contains("sparky:matte", StringComparison.Ordinal);
        int maxExtras = matte ? MaxExtras - 1 : MaxExtras; // the third extra travels as g_AuxMatte
        string stripped = StripComments(source);

        var list = new List<EffectPass>();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JObject p)
                throw new InvalidDataException($"pass {i}: it must be an object {{name, entry, ...}}");
            string at = $"pass {i}" + ((string?)p["name"] is { Length: > 0 } nn ? $" '{nn}'" : string.Empty) + ": ";
            string? name = ((string?)p["name"])?.Trim();
            if (string.IsNullOrEmpty(name) || !NameRule.IsMatch(name))
                throw new InvalidDataException(at + "a pass needs a \"name\" (letters, digits and _, starting with a letter)");
            if (index.ContainsKey(name))
                throw new InvalidDataException(at + "the name is used twice (names are compared without case: SPARKY_PASS_" + name.ToUpperInvariant() + " must be unique)");
            string entry = ((string?)p["entry"])?.Trim() ?? string.Empty;
            if (!NameRule.IsMatch(entry))
                throw new InvalidDataException(at + "a pass needs an \"entry\": the name of its HLSL function, float4 Entry(EffectInput e)");
            if (!Regex.IsMatch(stripped, @"\bfloat4\s+" + Regex.Escape(entry) + @"\s*\("))
                throw new InvalidDataException(at + $"the shader does not define float4 {entry}(EffectInput e)");

            float scale = 1f;
            if (p["scale"] != null)
            {
                scale = (float?)p["scale"] ?? float.NaN;
                if (!float.IsFinite(scale) || scale < MinScale || scale > MaxScale)
                    throw new InvalidDataException(at + $"\"scale\" must be between {MinScale} and {MaxScale} (relative to the effect's pass size), it is {(string?)p["scale"]}");
            }

            int input = -1;
            string? inputName = ((string?)p["input"])?.Trim();
            if (!string.IsNullOrEmpty(inputName) && !inputName.Equals("source", StringComparison.OrdinalIgnoreCase))
            {
                if (!index.TryGetValue(inputName, out input))
                    throw new InvalidDataException(at + $"\"input\" is '{inputName}': it must be \"source\" or an EARLIER pass ({(index.Count == 0 ? "this is the first pass, so only \"source\"" : string.Join(", ", index.Keys))})");
            }

            var extra = new List<int>();
            if (p["extra"] is JArray ex)
            {
                if (ex.Count > maxExtras)
                    throw new InvalidDataException(at + $"at most {maxExtras} \"extra\" passes{(matte ? " (the effect uses sparky:matte, which takes the third slot)" : string.Empty)}, it lists {ex.Count}");
                foreach (JToken t in ex)
                {
                    string en = ((string?)t)?.Trim() ?? string.Empty;
                    if (!index.TryGetValue(en, out int ei))
                        throw new InvalidDataException(at + $"\"extra\" lists '{en}': it must be an EARLIER pass ({(index.Count == 0 ? "this is the first pass: it has no earlier pass" : string.Join(", ", index.Keys))})");
                    if (extra.Contains(ei))
                        throw new InvalidDataException(at + $"\"extra\" lists '{en}' twice");
                    extra.Add(ei);
                }
            }
            else if (p["extra"] != null && p["extra"]!.Type != JTokenType.Null)
                throw new InvalidDataException(at + "\"extra\" must be an array of pass names");

            bool packed = false;
            string? format = ((string?)p["format"])?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(format))
            {
                if (format is not ("rgba16f" or "r11g11b10f"))
                    throw new InvalidDataException(at + $"\"format\" must be \"rgba16f\" (default) or \"r11g11b10f\" (opaque pyramids), it is '{format}'");
                packed = format == "r11g11b10f" && i != arr.Count - 1; // the last pass is the effect's output and always RGBA16F (alpha)
            }

            index[name] = i;
            list.Add(new EffectPass(name, entry, scale, input, extra, packed));
        }
        return list;
    }

    /// <summary>The "passes" array of a .speffect, as <see cref="Parse"/> reads it (for the project file).</summary>
    public static JArray ToJson(IReadOnlyList<EffectPass> passes)
    {
        var arr = new JArray();
        foreach (EffectPass p in passes)
        {
            var o = new JObject
            {
                ["name"] = p.Name,
                ["entry"] = p.Entry,
                ["scale"] = p.Scale,
                ["input"] = p.Input < 0 ? "source" : passes[p.Input].Name,
            };
            if (p.Extra.Count > 0)
                o["extra"] = new JArray(p.Extra.Select(e => passes[e].Name));
            if (p.Packed)
                o["format"] = "r11g11b10f";
            arr.Add(o);
        }
        return arr;
    }

    private static string StripComments(string src)
    {
        string s = Regex.Replace(src, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        return Regex.Replace(s, @"//[^\n]*", " ");
    }
}
