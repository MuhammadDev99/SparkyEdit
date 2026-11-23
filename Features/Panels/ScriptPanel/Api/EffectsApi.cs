namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.TextEffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Linq;

/// <summary>
/// Things that are not a single parameter of a single effect. Per-clip effects are <c>clip.Effect("blur").Set(...)</c> (see ClipHandle / EffectHandle);
/// <c>Sparky.Catalog()</c> lists every effect and parameter.
/// </summary>
public sealed class EffectsApi
{
    internal EffectsApi() { }

    /// <summary>
    /// Makes a custom effect from HLSL. Custom effects are kept completely apart from the built-in ones: they are NOT in the built-in list of the Effects panel, they live in its Library (the books icon beside the magnifier), and nowhere else.
    /// The shader is compiled first: when it does not compile nothing is added and the exception carries the compiler message. It is saved IN THE PROJECT FILE (Documents\SparkyEdit\your project), so it opens with the project and is not in other projects.
    /// The same id again replaces your earlier version.
    /// <paramref name="paramsJson"/> is an optional JSON array of sliders, e.g. <c>[{"name":"Amount","default":100,"min":0,"max":100}]</c> (read in the shader as e.values.x, .y, ...).
    /// Returns what was made.
    /// </summary>
    public string Create(string id, string name, string category, string description, string hlsl, string paramsJson = "")
    {
        Ui.Cancel.ThrowIfCancellationRequested();
        var a = new Newtonsoft.Json.Linq.JObject
        {
            ["id"] = id,
            ["name"] = name,
            ["category"] = category,
            ["description"] = description,
            ["hlsl"] = hlsl,
        };
        if (!string.IsNullOrWhiteSpace(paramsJson))
            a["params"] = paramsJson;
        SparkyEdit.Mcp.McpResult result = SparkyEdit.Mcp.McpCreate.CreateEffectForScript(a).GetAwaiter().GetResult();
        if (result.IsError)
            throw new InvalidOperationException(result.TextContent());
        return result.TextContent();
    }


    /// <summary>
    /// Applies a preset of the Text Effects panel to a Text clip: a look ("Neon", ...) and/or an animation ("Fade In", "Typewriter", ...).
    /// The preset's keyframes are written over the clip, so set the clip's length first. Names are in <c>Sparky.Catalog()</c> under "Text presets".
    /// </summary>
    public void ApplyTextPreset(ClipHandle clip, string preset)
    {
        if (clip == null)
            throw new ArgumentNullException(nameof(clip));
        Ui.Run(() =>
        {
            clip.Alive();
            TextEffectPreset p = FindPreset(preset);
            int applied = TimelineEditor.Effects.ApplyTextPreset([clip.Clip], p);
            if (applied == 0)
                throw new InvalidOperationException($"The text preset '{p.Name}' only works on unlocked Text clips, and clip #{clip.Id} is a {clip.Type} clip or on a locked track.");
            clip.Refresh();
        });
    }

    internal static TextEffectPreset FindPreset(string name)
    {
        string n = ApiUtil.Norm(name);
        TextEffectPreset? found = TextEffectLibrary.All.FirstOrDefault(p => ApiUtil.Norm(p.Id) == n)
            ?? TextEffectLibrary.All.FirstOrDefault(p => ApiUtil.Norm(p.Name) == n);
        return found ?? throw new ArgumentException($"There is no text preset '{name}'. Presets: {ApiUtil.List(TextEffectLibrary.All.Select(p => p.Name), 80)}.");
    }
}
