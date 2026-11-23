namespace SparkyEdit.Mcp.Creator;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>
/// The list of functions of the Sparky standard shader library (SparkyStd, Stage 01 of the VFX unlock plan), read from the library's own source so the creator guide can never drift from the code.
/// The source is <c>Native/SceneRenderer/Shaders/SparkyStd.hlsl</c>, copied next to the exe as <c>Resources/Shaders/SparkyStd.hlsl</c> by SparkyEdit.csproj; the renderer compiles the generated header
/// (<c>SparkyStd.gen.h</c>) of the same file into every effect and transition shader (see docs/writing-effects.md, "Standard library").
/// Format of the source: a line <c>// @api &lt;signature&gt; - &lt;what it returns&gt;</c> before each public function, and a line <c>// ---- &lt;group name&gt;</c> that starts a group.
/// </summary>
internal static class SparkyStdApi
{
    /// <summary>One public function: its group, the signature as written in HLSL and the one line description.</summary>
    internal sealed record Entry(string Group, string Signature, string Description);

    /// <summary>Where the library source lives next to the exe.</summary>
    public static string SourcePath => Path.Combine(AppContext.BaseDirectory, "Resources", "Shaders", "SparkyStd.hlsl");

    /// <summary>The texture helpers (SparkyStdTex.hlsl, Stage 04), next to the exe as <c>Resources/Shaders/SparkyStdTex.hlsl</c>. Same format as the library.</summary>
    public static string TexSourcePath => Path.Combine(AppContext.BaseDirectory, "Resources", "Shaders", "SparkyStdTex.hlsl");

    private static readonly Lazy<IReadOnlyList<Entry>> s_texEntries = new(() => ReadEntries(TexSourcePath));

    private static IReadOnlyList<Entry> ReadEntries(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : Array.Empty<Entry>();
        }
        catch (IOException)
        {
            return Array.Empty<Entry>();
        }
        catch (UnauthorizedAccessException)
        {
            return Array.Empty<Entry>();
        }
    }

    /// <summary>Every public function of the texture helpers, in the order of the source (empty when the file is not there).</summary>
    public static IReadOnlyList<Entry> TexEntries => s_texEntries.Value;

    /// <summary>The texture helpers as the guide lists them (one line each), so section 2c can never drift from SparkyStdTex.hlsl.</summary>
    public static string TexGuideSection()
    {
        if (TexEntries.Count == 0)
            return "  (The helper list could not be read: Resources/Shaders/SparkyStdTex.hlsl is missing next to the exe. SpLutAt, SpLutSize, SpBlueNoise, SpTexWrap and SpTexSlices exist all the same.)";
        var sb = new StringBuilder();
        foreach (Entry e in TexEntries)
        {
            sb.Append("  ").Append(e.Signature);
            if (e.Description.Length > 0)
                sb.Append("   // ").Append(e.Description);
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    private static readonly Lazy<IReadOnlyList<Entry>> s_entries = new(() =>
    {
        try
        {
            return File.Exists(SourcePath) ? Parse(File.ReadAllText(SourcePath)) : Array.Empty<Entry>();
        }
        catch (IOException)
        {
            return Array.Empty<Entry>();
        }
        catch (UnauthorizedAccessException)
        {
            return Array.Empty<Entry>();
        }
    });

    /// <summary>Every public function of the library, in the order of the source (empty when the source file is not there).</summary>
    public static IReadOnlyList<Entry> Entries => s_entries.Value;

    /// <summary>Reads the <c>@api</c> and group lines of a library source. Pure, so a test can feed it any text.</summary>
    internal static IReadOnlyList<Entry> Parse(string source)
    {
        var result = new List<Entry>();
        string group = "General";
        foreach (string raw in source.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("// ----", StringComparison.Ordinal))
            {
                string name = line.TrimStart('/', ' ', '-').Trim();
                int paren = name.IndexOf(" (", StringComparison.Ordinal);
                if (paren > 0)
                    name = name[..paren];
                if (name.Length > 0)
                    group = name;
                continue;
            }
            const string tag = "// @api ";
            if (!line.StartsWith(tag, StringComparison.Ordinal))
                continue;

            string body = line[tag.Length..];
            int dash = body.IndexOf(" - ", StringComparison.Ordinal);
            string signature = dash > 0 ? body[..dash].Trim() : body.Trim();
            string description = dash > 0 ? body[(dash + 3)..].Trim() : "";
            result.Add(new Entry(group, signature, description));
        }
        return result;
    }

    /// <summary>The generated part of the creator guide: every function, grouped, one line each.</summary>
    public static string ApiLines()
    {
        var sb = new StringBuilder();
        string group = "";
        foreach (Entry e in Entries)
        {
            if (e.Group != group)
            {
                group = e.Group;
                sb.Append("  [").Append(group).Append("]\n");
            }
            sb.Append("    ").Append(e.Signature);
            if (e.Description.Length > 0)
                sb.Append("   // ").Append(e.Description);
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>What goes into the guide where the marker of the standard library section stands.</summary>
    public static string GuideSection()
    {
        string api = ApiLines();
        if (api.Length == 0)
            return "  (The function list could not be read: Resources/Shaders/SparkyStd.hlsl is missing next to the exe. The functions exist all the same; their names start with Sp / SP_.)";
        return api;
    }
}
