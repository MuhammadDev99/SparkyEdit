namespace SparkyEdit.AssetPanel;

using Newtonsoft.Json.Linq;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

/// <summary>One parameter declared in a <c>.spcustom</c> manifest, mapped to a native SparkyEdit <see cref="ParamDef"/>.</summary>
public sealed record CustomParamSpec(
    string Key,
    string Label,
    ParamKind Kind,
    ParamValue Default,
    double Min = 0.0,
    double Max = 100.0,
    double Step = 0.1,
    string? Unit = null,
    IReadOnlyList<string>? Choices = null
);

/// <summary>
/// Parsed <c>.spcustom</c> manifest describing an out-of-process custom clip generator (C++, Python, Rust, Node, etc.).
/// </summary>
public sealed class CustomManifest
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string ManifestPath { get; init; }
    public required string WorkingDirectory { get; init; }
    public required IReadOnlyList<string> Command { get; init; }
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;
    public double Fps { get; init; } = 30.0;
    public double Duration { get; init; } = 10.0;
    public bool Stateful { get; init; }
    public IReadOnlyList<CustomParamSpec> Params { get; init; } = [];

    /// <summary>Declared contract version; 0 means a legacy manifest with no <c>"contract"</c> field.</summary>
    public int Contract { get; init; }
    /// <summary>What the clip asks the editor to send it (camera, lights, ...). Only declared names are present.</summary>
    public IReadOnlyDictionary<string, CapabilityLevel> Inputs { get; init; } = new Dictionary<string, CapabilityLevel>();
    /// <summary>What the clip says it produces (color always; depth, anchors, ...).</summary>
    public IReadOnlyDictionary<string, CapabilityLevel> Outputs { get; init; } = new Dictionary<string, CapabilityLevel>();
    /// <summary>Everything the loader noticed, including fixes it made silently before the contract existed.</summary>
    public IReadOnlyList<ContractDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>True when the clip wants this input AND this editor build provides it. Callers send nothing the clip did not ask for.</summary>
    public bool AcceptsInput(string name) =>
        Inputs.TryGetValue(name, out CapabilityLevel level) && level != CapabilityLevel.Off &&
        CustomContract.Inputs.TryGetValue(name, out bool supported) && supported;

    /// <summary>True when the clip says it can produce this output AND this editor build consumes it (so asking for it is worth a request flag).</summary>
    public bool ProducesOutput(string name) =>
        Outputs.TryGetValue(name, out CapabilityLevel level) && level != CapabilityLevel.Off &&
        CustomContract.Outputs.TryGetValue(name, out bool supported) && supported;

    /// <summary>The clip can hand the editor real 3D geometry (it declared <c>outputs.geometry</c>): the editor draws it in the 3D scene when the clip is a 3D layer under a camera clip.</summary>
    public bool ProvidesWorld => ProducesOutput("geometry");

    /// <summary>
    /// The <c>"params"</c> object sent to the worker with every parameter at its default, in the wire shape the editor uses:
    /// number as a number, color as [r,g,b,a], vector2 as [x,y], bool as a bool, choice as its index.
    /// </summary>
    public JObject DefaultParams()
    {
        var o = new JObject();
        foreach (CustomParamSpec p in Params)
        {
            ParamValue v = p.Default;
            o[p.Key] = p.Kind switch
            {
                ParamKind.Color => new JArray(v.X, v.Y, v.Z, v.W),
                ParamKind.Vector2 => new JArray(v.X, v.Y),
                ParamKind.Bool => v.AsBool,
                ParamKind.Choice => (int)Math.Round(v.X),
                _ => v.X,
            };
        }
        return o;
    }

    private EffectDef? _cachedDef;

    public EffectDef ToEffectDef()
    {
        if (_cachedDef != null)
            return _cachedDef;

        var list = new List<ParamDef>(Params.Count);
        foreach (CustomParamSpec p in Params)
        {
            ParamDef def = p.Kind switch
            {
                ParamKind.Color => new ParamDef(p.Key, p.Label, ParamKind.Color, p.Default),
                ParamKind.Bool => new ParamDef(p.Key, p.Label, ParamKind.Bool, p.Default),
                ParamKind.Choice => new ParamDef(p.Key, p.Label, ParamKind.Choice, p.Default, Choices: p.Choices?.ToArray() ?? ["Default"]),
                ParamKind.Vector2 => new ParamDef(p.Key, p.Label, ParamKind.Vector2, p.Default, Min: p.Min, Max: p.Max, Step: p.Step, Unit: p.Unit ?? string.Empty),
                _ => new ParamDef(p.Key, p.Label, ParamKind.Number, p.Default, Min: p.Min, Max: p.Max, Step: p.Step, Unit: p.Unit ?? string.Empty),
            };
            list.Add(def);
        }

        EffectRegistry.RegisterCustomParams(list);

        _cachedDef = new EffectDef(
            Id: "custom",
            Name: Name,
            AppliesTo: [ClipType.Custom],
            Params: list)
        {
            Description = "Custom parameters declared by this .spcustom clip manifest.",
        };
        return _cachedDef;
    }

    public static CustomManifest Load(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Custom clip manifest not found.", fullPath);

        string dir = Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory;
        JObject root;
        try
        {
            root = JObject.Parse(File.ReadAllText(fullPath));
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Invalid .spcustom JSON in '{fullPath}': {ex.Message}", ex);
        }

        string name = ((string?)root["name"])?.Trim() is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(fullPath);
        string id = ((string?)root["id"])?.Trim() is { Length: > 0 } i ? i : name.ToLowerInvariant().Replace(' ', '-');

        if (root["command"] is not JArray cmdArr || cmdArr.Count == 0)
            throw new InvalidDataException($"'{fullPath}' must specify a non-empty \"command\" array, e.g. [\"./fluid_sim\"].");

        var cmd = new List<string>(cmdArr.Count);
        for (int k = 0; k < cmdArr.Count; k++)
        {
            string part = ((string?)cmdArr[k])?.Trim() ?? string.Empty;
            if (part.Length == 0)
                throw new InvalidDataException($"'{fullPath}': command[{k}] cannot be empty.");
            if (k == 0 && (part.StartsWith("./", StringComparison.Ordinal) || part.StartsWith(".\\", StringComparison.Ordinal) || part.Contains('/', StringComparison.Ordinal) || part.Contains('\\', StringComparison.Ordinal)) && !Path.IsPathRooted(part))
                part = Path.GetFullPath(Path.Combine(dir, part));
            cmd.Add(part);
        }

        var diags = new List<ContractDiagnostic>();
        int width = ClampInt(root, "width", 1280, 64, 3840, diags);
        int height = ClampInt(root, "height", 720, 64, 2160, diags);
        double fps = ClampDouble(root, "fps", 30.0, 1.0, 120.0, diags);
        double duration = ClampDouble(root, "duration", 10.0, 0.1, 3600.0, diags);
        bool stateful = (bool?)root["stateful"] ?? false;

        int contract = CustomContract.ParseVersion(root, diags);
        Dictionary<string, CapabilityLevel> inputs = CustomContract.ParseCapabilities(root, "inputs", CustomContract.Inputs, diags);
        Dictionary<string, CapabilityLevel> outputs = CustomContract.ParseCapabilities(root, "outputs", CustomContract.Outputs, diags);

        var parsedParams = new List<CustomParamSpec>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root["params"] is JArray pArr)
        {
            for (int pi = 0; pi < pArr.Count; pi++)
            {
                if (pArr[pi] is not JObject po)
                {
                    diags.Add(new(ContractSeverity.Warning, $"params[{pi}].shape", "Parameter entry is not an object; skipped."));
                    continue;
                }
                string key = ((string?)po["key"])?.Trim() ?? string.Empty;
                if (key.Length == 0)
                {
                    key = "p" + pi.ToString(CultureInfo.InvariantCulture);
                    diags.Add(new(ContractSeverity.Warning, $"params[{pi}].key", $"Parameter has no \"key\"; auto-named '{key}'. Saved values are tied to the key, so give it a stable one."));
                }
                if (!seenKeys.Add(key))
                {
                    diags.Add(new(ContractSeverity.Warning, $"params[{pi}].duplicate", $"Duplicate parameter key '{key}'; this entry is ignored."));
                    continue;
                }

                string label = ((string?)po["name"])?.Trim() ?? key;
                string type = (((string?)po["type"]) ?? "slider").Trim().ToLowerInvariant();
                string? unit = (string?)po["unit"];
                if (!KnownParamTypes.Contains(type))
                    diags.Add(new(ContractSeverity.Warning, $"params[{key}].type", $"Unknown parameter type '{type}'; treated as a slider."));

                switch (type)
                {
                    case "color":
                    {
                        ParamValue def = ParseVec4(po["default"], new ParamValue(1, 1, 1, 1));
                        parsedParams.Add(new CustomParamSpec(key, label, ParamKind.Color, def));
                        break;
                    }
                    case "checkbox":
                    case "bool":
                    {
                        bool b = (bool?)po["default"] ?? false;
                        parsedParams.Add(new CustomParamSpec(key, label, ParamKind.Bool, ParamValue.Of(b)));
                        break;
                    }
                    case "dropdown":
                    case "choice":
                    {
                        string[] choices = po["choices"] is JArray ca && ca.Count > 0
                            ? ca.Select(c => (string?)c ?? string.Empty).ToArray()
                            : ["Default"];
                        int defIdx = Math.Clamp((int?)po["default"] ?? 0, 0, Math.Max(0, choices.Length - 1));
                        parsedParams.Add(new CustomParamSpec(key, label, ParamKind.Choice, new ParamValue(defIdx), 0, Math.Max(0, choices.Length - 1), 1, null, choices));
                        break;
                    }
                    case "point":
                    case "vector2":
                    {
                        double min = (double?)po["min"] ?? -1000.0;
                        double max = (double?)po["max"] ?? 1000.0;
                        double step = Math.Max(0.001, (double?)po["step"] ?? 1.0);
                        ParamValue def = ParseVec2(po["default"], new ParamValue(0, 0));
                        parsedParams.Add(new CustomParamSpec(key, label, ParamKind.Vector2, def, min, max, step, unit));
                        break;
                    }
                    default:
                    {
                        double min = (double?)po["min"] ?? 0.0;
                        double max = (double?)po["max"] ?? 100.0;
                        if (max <= min)
                        {
                            diags.Add(new(ContractSeverity.Warning, $"params[{key}].range", $"\"max\" ({max.ToString(CultureInfo.InvariantCulture)}) must be greater than \"min\" ({min.ToString(CultureInfo.InvariantCulture)}); using max = {(min + 1.0).ToString(CultureInfo.InvariantCulture)}."));
                            max = min + 1.0;
                        }
                        double rawDef = (double?)po["default"] ?? min;
                        double def = Math.Clamp(rawDef, min, max);
                        if (Math.Abs(def - rawDef) > 1e-12)
                            diags.Add(new(ContractSeverity.Warning, $"params[{key}].default", $"Default {rawDef.ToString(CultureInfo.InvariantCulture)} is outside {min.ToString(CultureInfo.InvariantCulture)}..{max.ToString(CultureInfo.InvariantCulture)}; using {def.ToString(CultureInfo.InvariantCulture)}."));
                        double step = Math.Max(0.0001, (double?)po["step"] ?? (max - min) / 100.0);
                        parsedParams.Add(new CustomParamSpec(key, label, ParamKind.Number, new ParamValue(def), min, max, step, unit));
                        break;
                    }
                }
            }
        }

        ContractDiagnostic[] errors = diags.Where(d => d.Severity == ContractSeverity.Error).ToArray();
        if (errors.Length > 0)
            throw new InvalidDataException($"'{fullPath}' breaks the custom clip contract:\n" + string.Join("\n", errors.Select(e => "  " + e)));

        return new CustomManifest
        {
            Id = id,
            Name = name,
            ManifestPath = fullPath,
            WorkingDirectory = dir,
            Command = cmd,
            Width = width,
            Height = height,
            Fps = fps,
            Duration = duration,
            Stateful = stateful,
            Params = parsedParams,
            Contract = contract,
            Inputs = inputs,
            Outputs = outputs,
            Diagnostics = diags,
        };
    }

    private static readonly HashSet<string> KnownParamTypes = new(StringComparer.Ordinal)
    {
        "slider", "number", "float", "color", "checkbox", "bool", "dropdown", "choice", "point", "vector2",
    };

    private static int ClampInt(JObject root, string key, int fallback, int min, int max, List<ContractDiagnostic> diags)
    {
        int? raw = (int?)root[key];
        if (raw is not { } r)
            return fallback;
        int v = Math.Clamp(r, min, max);
        if (v != r)
            diags.Add(new(ContractSeverity.Warning, $"manifest.{key}", $"\"{key}\" {r} is outside {min}..{max}; using {v}."));
        return v;
    }

    private static double ClampDouble(JObject root, string key, double fallback, double min, double max, List<ContractDiagnostic> diags)
    {
        double? raw = (double?)root[key];
        if (raw is not { } r)
            return fallback;
        double v = Math.Clamp(r, min, max);
        if (Math.Abs(v - r) > 1e-12)
            diags.Add(new(ContractSeverity.Warning, $"manifest.{key}", $"\"{key}\" {r.ToString(CultureInfo.InvariantCulture)} is outside {min.ToString(CultureInfo.InvariantCulture)}..{max.ToString(CultureInfo.InvariantCulture)}; using {v.ToString(CultureInfo.InvariantCulture)}."));
        return v;
    }

    private static ParamValue ParseVec4(JToken? tok, ParamValue fallback)
    {
        if (tok is JArray { Count: >= 3 } a)
            return new ParamValue((double)a[0], (double)a[1], (double)a[2], a.Count >= 4 ? (double)a[3] : 1.0);
        return fallback;
    }

    private static ParamValue ParseVec2(JToken? tok, ParamValue fallback)
    {
        if (tok is JArray { Count: >= 2 } a)
            return new ParamValue((double)a[0], (double)a[1]);
        return fallback;
    }
}

/// <summary>
/// A live, parameter-driven custom clip asset backed by a <c>.spcustom</c> manifest on disk.
/// </summary>
public sealed class CustomAsset : Asset
{
    public override AssetType Type => AssetType.Custom;

    public CustomManifest? Manifest { get; private set; }
    public string? LoadError { get; private set; }
    public AssetStatus Status { get; set; } = AssetStatus.Ready;
    public string? StatusMessage { get; set; }
    public long FileSizeBytes { get; set; }
    public IReadOnlyList<ContractDiagnostic> Diagnostics => Manifest?.Diagnostics ?? [];

    public int Width => Manifest?.Width ?? 1280;
    public int Height => Manifest?.Height ?? 720;
    public double Fps => Manifest?.Fps ?? 30.0;
    public TimeSpan DefaultDuration => TimeSpan.FromSeconds(Manifest?.Duration ?? 10.0);

    public static CustomAsset FromFile(string path)
    {
        string fullPath = Path.GetFullPath(path);
        var asset = new CustomAsset
        {
            Name = Path.GetFileNameWithoutExtension(fullPath),
            SourcePath = fullPath,
            FileSizeBytes = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0,
        };
        asset.ReloadManifest();
        return asset;
    }

    public bool ReloadManifest()
    {
        try
        {
            CustomManifest m = CustomManifest.Load(SourcePath);
            Manifest = m;
            _ = m.ToEffectDef(); // registers the parameters so edits to them are stored
            LoadError = null;
            Name = m.Name;
            Status = AssetStatus.Ready;
            StatusMessage = null;
            return true;
        }
        catch (Exception ex)
        {
            Manifest = null;
            LoadError = ex.Message;
            Status = AssetStatus.Failed;
            StatusMessage = ex.Message;
            return false;
        }
    }
}
