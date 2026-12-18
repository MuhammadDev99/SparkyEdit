namespace SparkyEdit.AssetPanel;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

public enum ContractSeverity { Info, Warning, Error }

/// <summary>One finding about a <c>.spcustom</c> manifest. Errors reject the manifest; warnings and info never do.</summary>
public sealed record ContractDiagnostic(ContractSeverity Severity, string Code, string Message)
{
    public override string ToString() => $"{Severity.ToString().ToUpperInvariant(),-7} {Code}: {Message}";
}

public enum CapabilityLevel { Off, Optional, Required }

/// <summary>
/// The custom clip contract between the editor and an out-of-process world (see docs/ai/subsystems/custom-clip-contract.md).
/// <para>
/// Rules: changes are additive only; unknown fields are ignored; every capability has a fallback; bad data is rejected loudly.
/// A manifest without <c>"contract"</c> is a legacy manifest and keeps working unchanged.
/// </para>
/// </summary>
public static class CustomContract
{
    public const int LatestVersion = 1;

    /// <summary>Inputs the contract defines (editor to worker). Value: whether this editor build actually provides it.</summary>
    public static readonly IReadOnlyDictionary<string, bool> Inputs = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["camera"] = true,
        ["lights"] = false,
    };

    /// <summary>Outputs the contract defines (worker to editor). Value: whether this editor build actually consumes it.</summary>
    public static readonly IReadOnlyDictionary<string, bool> Outputs = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["color"] = true,
        ["geometry"] = true,      // real 3D triangles the editor draws in the scene (see CustomWorldReader for the wire format)
        ["environment"] = true,   // the world's sky, fog and lights (they drive the editor's own Sky and Light system)
        ["depth"] = false,
        ["anchors"] = false,
    };

    /// <summary>Reads <c>"contract"</c>. Returns 0 for a legacy manifest (or an invalid declaration, which also adds an error).</summary>
    public static int ParseVersion(JObject root, List<ContractDiagnostic> diags)
    {
        JToken? tok = root["contract"];
        if (tok == null || tok.Type == JTokenType.Null)
        {
            diags.Add(new(ContractSeverity.Info, "contract.legacy", "No \"contract\" declared; treated as a legacy manifest (still fully supported)."));
            return 0;
        }

        if (tok.Type != JTokenType.Integer || (long)tok < 1)
        {
            diags.Add(new(ContractSeverity.Error, "contract.version", "\"contract\" must be a whole number >= 1."));
            return 0;
        }

        int v = (int)Math.Min((long)tok, int.MaxValue);
        if (v > LatestVersion)
            diags.Add(new(ContractSeverity.Warning, "contract.newer", $"Manifest declares contract {v}, this editor understands up to {LatestVersion}; unknown fields are ignored."));
        return v;
    }

    /// <summary>Reads an <c>"inputs"</c> or <c>"outputs"</c> section: name to <c>"required"</c> | <c>"optional"</c> | <c>"off"</c> (or true / false).</summary>
    public static Dictionary<string, CapabilityLevel> ParseCapabilities(
        JObject root, string section, IReadOnlyDictionary<string, bool> known, List<ContractDiagnostic> diags)
    {
        var result = new Dictionary<string, CapabilityLevel>(StringComparer.Ordinal);
        JToken? tok = root[section];
        if (tok == null || tok.Type == JTokenType.Null)
            return Finish(result, section, diags);

        if (tok is not JObject obj)
        {
            diags.Add(new(ContractSeverity.Warning, $"{section}.shape", $"\"{section}\" must be an object such as {{ \"name\": \"optional\" }}; ignored."));
            return Finish(result, section, diags);
        }

        foreach (JProperty prop in obj.Properties())
        {
            string name = prop.Name;
            CapabilityLevel? parsed = ParseLevel(prop.Value);
            if (parsed is not { } level)
            {
                diags.Add(new(ContractSeverity.Warning, $"{section}.{name}.level", $"\"{section}.{name}\" must be \"required\", \"optional\" or \"off\"; ignored."));
                continue;
            }

            if (level == CapabilityLevel.Off)
            {
                result[name] = level;
                continue;
            }

            if (!known.TryGetValue(name, out bool supported))
            {
                if (level == CapabilityLevel.Required)
                    diags.Add(new(ContractSeverity.Error, $"{section}.{name}.unknown", $"\"{section}.{name}\" is required but unknown to this editor, so it cannot be satisfied."));
                else
                    diags.Add(new(ContractSeverity.Info, $"{section}.{name}.unknown", $"\"{section}.{name}\" is unknown to this editor and is ignored."));
                continue;
            }

            if (!supported)
            {
                if (level == CapabilityLevel.Required)
                    diags.Add(new(ContractSeverity.Error, $"{section}.{name}.unsupported", $"\"{section}.{name}\" is required, but this editor build does not provide it yet."));
                else
                    diags.Add(new(ContractSeverity.Info, $"{section}.{name}.unsupported", $"\"{section}.{name}\" is part of the contract but not provided by this editor build yet; the clip runs without it."));
            }

            result[name] = level;
        }

        return Finish(result, section, diags);
    }

    // The color frame is the one output every clip must produce, whether or not the manifest has an "outputs" section
    private static Dictionary<string, CapabilityLevel> Finish(Dictionary<string, CapabilityLevel> result, string section, List<ContractDiagnostic> diags)
    {
        if (section == "outputs")
        {
            if (result.TryGetValue("color", out CapabilityLevel c) && c == CapabilityLevel.Off)
                diags.Add(new(ContractSeverity.Warning, "outputs.color.off", "\"outputs.color\" cannot be turned off; ignored."));
            result["color"] = CapabilityLevel.Required;
        }
        return result;
    }

    private static CapabilityLevel? ParseLevel(JToken tok)
    {
        if (tok.Type == JTokenType.Boolean)
            return (bool)tok ? CapabilityLevel.Optional : CapabilityLevel.Off;
        if (tok.Type == JTokenType.String)
        {
            return ((string?)tok)?.Trim().ToLowerInvariant() switch
            {
                "required" => CapabilityLevel.Required,
                "optional" => CapabilityLevel.Optional,
                "off" => CapabilityLevel.Off,
                _ => null,
            };
        }
        return null;
    }
}

/// <summary>
/// The application camera as a world sees it (contract input <c>camera</c>). Position / Forward / Up are in the clip's own space: the clip's Transform is undone, so
/// moving or turning the world clip moves the world under the camera. Unit: canvas heights (1 = the height of the canvas in scene units). The default camera sits on
/// +Z looking down -Z, +X right, +Y up. <see cref="FovDegrees"/> is the vertical field of view; <see cref="Aspect"/> is the width / height of the picture the world renders.
/// </summary>
public sealed record CustomCameraPose(double[] Position, double[] Forward, double[] Up, double FovDegrees, bool Perspective, double Aspect)
{
    public JObject ToJson() => new()
    {
        ["position"] = new JArray(Position),
        ["forward"] = new JArray(Forward),
        ["up"] = new JArray(Up),
        ["fov"] = FovDegrees,
        ["perspective"] = Perspective,
        ["aspect"] = Aspect,
        ["units"] = "canvas-heights",
    };

    /// <summary>Stable text of the pose: part of the frame cache key, so a moved camera never shows a stale picture.</summary>
    public string Key => ToJson().ToString(Newtonsoft.Json.Formatting.None);
}
