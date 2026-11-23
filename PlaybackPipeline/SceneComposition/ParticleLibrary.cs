namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;

/// <summary>One ready-made particle look (smoke, fire, sparks ...): what a <c>.spparticle</c> file says, merged with the preset it extends.</summary>
public sealed record ParticlePreset(string Id, string Name, string Description, string Category, ParticleSettings Settings, string? SourcePath, string? Section = null)
{
    /// <summary>The number a clip stores to remember it was made from this preset (see <see cref="ParticleQuick.TemplateId"/>).</summary>
    public int TemplateId => ParticleQuick.TemplateId(Id);
}

/// <summary>
/// The particle presets. EVERY preset is one <c>*.spparticle</c> file (JSON), found recursively in <c>Particles\</c> next to the exe and in <c>%AppData%\SparkyEdit\Particles</c> (the same way every effect is a
/// <c>.speffect</c> file, see <c>EffectLibrary</c>). Nothing is built in: add a file, get a preset (no code to touch), so the list can grow to hundreds of looks.
/// <code>
/// { "id": "fire", "name": "Fire", "description": "...", "category": "Fire &amp; Light",
///   "extends": "smoke",                       // optional: start from another preset (any id or name), the "settings" below override it
///   "section": "fire",                        // optional: the family of friendly sliders a clip of this template gets in its own Effect Controls section (see <see cref="ParticleTemplateSections"/>); inherited through "extends"
///   "settings": { "shape": "Disc", "rate": 90, "colorStart": "#FFD060", "colorEnd": "#C02000", "additive": true, ... } }
/// </code>
/// "settings" holds any members of <see cref="ParticleSettings"/> (names are not case sensitive); a member that is left out is the default, or the one of the preset it extends. "shape" can be a name
/// (Point, Line, Disc, Box), colours can be "#RRGGBB". A file that cannot be read is skipped and logged; two files with the same id: the first found wins. A project stores the settings themselves
/// (the emitter asset's ParticleJson), so it plays the same on a machine that does not have the file.
/// </summary>
public static class ParticleLibrary
{
    private static readonly object Gate = new();
    private static IReadOnlyList<ParticlePreset> _all = [];
    private static Dictionary<int, ParticlePreset> _byTemplate = [];
    private static Dictionary<string, string> _canonicalKeys = BuildKeyMap();

    /// <summary>Raised (on any thread) after the library was read again (<see cref="Reload"/>) or a preset was saved.</summary>
    public static event Action? Changed;

    static ParticleLibrary() => Publish(Load());

    /// <summary>Every preset, by category (placed by the lowest "order" of its presets), then the file's "order", then name.</summary>
    public static IReadOnlyList<ParticlePreset> All
    {
        get
        {
            lock (Gate)
                return _all;
        }
    }

    /// <summary>The folder where the user's own presets live (<c>%AppData%\SparkyEdit\Particles</c>); not created until something is saved there.</summary>
    public static string UserFolder
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(string.IsNullOrEmpty(appData) ? AppContext.BaseDirectory : appData, "SparkyEdit", "Particles");
        }
    }

    /// <summary>A preset by id, else by name (not case sensitive). Null when there is none.</summary>
    public static ParticlePreset? Find(string? idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName))
            return null;
        IReadOnlyList<ParticlePreset> all = All;
        return all.FirstOrDefault(p => string.Equals(p.Id, idOrName, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(p => string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Makes a freshly read list the library, with the lookup from a clip's template number to its preset (asked for every frame, so it is not searched for each time).</summary>
    private static void Publish(IReadOnlyList<ParticlePreset> loaded)
    {
        Dictionary<int, ParticlePreset> byTemplate = [];
        foreach (ParticlePreset preset in loaded)
            byTemplate.TryAdd(preset.TemplateId, preset);
        lock (Gate)
        {
            _all = loaded;
            _byTemplate = byTemplate;
        }
    }

    /// <summary>Reads every folder again (a file was added or edited while the program runs).</summary>
    public static void Reload()
    {
        Publish(Load());
        Changed?.Invoke();
    }

    /// <summary>
    /// Saves <paramref name="settings"/> as a preset of the user's folder (<c>User\name.spparticle</c>): a look made in the Effect Controls panel becomes a button. An id / file name that is taken
    /// gets a number. Returns the preset as it is now in the library.
    /// </summary>
    public static ParticlePreset SaveUser(string name, ParticleSettings settings)
    {
        name = string.IsNullOrWhiteSpace(name) ? "My particles" : name.Trim();
        string slug = Slug(name);
        HashSet<string> ids = All.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string id = slug;
        string folder = Path.Combine(UserFolder, "User");
        for (int n = 2; ids.Contains(id) || File.Exists(Path.Combine(folder, id + ".spparticle")); n++)
            id = slug + "-" + n.ToString(CultureInfo.InvariantCulture);

        // Written readable: the shape, the fill and the launch by name, the colours as #RRGGBB
        JObject settingsJson = JObject.Parse(settings.Sanitized().ToJson());
        foreach (JProperty p in settingsJson.Properties().ToList())
        {
            if (p.Name.Equals("shape", StringComparison.OrdinalIgnoreCase) && p.Value.Type == JTokenType.Integer)
                p.Value = ((ParticleEmitterShape)(int)p.Value).ToString();
            else if (p.Name.Equals("fill", StringComparison.OrdinalIgnoreCase) && p.Value.Type == JTokenType.Integer)
                p.Value = ((ParticleFill)(int)p.Value).ToString();
            else if (p.Name.Equals("launch", StringComparison.OrdinalIgnoreCase) && p.Value.Type == JTokenType.Integer)
                p.Value = ((ParticleLaunch)(int)p.Value).ToString();
            else if (p.Name.StartsWith("color", StringComparison.OrdinalIgnoreCase) && p.Value.Type == JTokenType.Integer)
                p.Value = "#" + ((int)p.Value & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);
        }

        // the template is the file's own id (the library fills it), and the new look keeps the section of friendly controls of the template it was made from
        foreach (JProperty own in settingsJson.Properties().Where(static x => x.Name.Equals("template", StringComparison.OrdinalIgnoreCase)).ToList())
            own.Remove();
        string? section = Find(settings.Template)?.Section;

        JObject file = new()
        {
            ["id"] = id,
            ["name"] = name,
            ["description"] = "Saved from a particle clip.",
            ["category"] = "User",
        };
        if (!string.IsNullOrWhiteSpace(section))
            file["section"] = section;
        file["settings"] = settingsJson;
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, id + ".spparticle"), file.ToString(Formatting.Indented));

        Reload();
        return Find(id)!;
    }

    // ------------------------------------------------------------------ loading

    private static IEnumerable<string> Folders()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Particles");
        yield return UserFolder;
    }

    private sealed class RawPreset
    {
        public required string Id, Name, Description, Category, File;
        public string? Extends;
        public int Order;
        public string? Section;
        public required JObject Settings;
    }

    private static IReadOnlyList<ParticlePreset> Load()
    {
        Dictionary<string, RawPreset> raw = new(StringComparer.OrdinalIgnoreCase);
        List<RawPreset> inOrder = [];

        foreach (string folder in Folders())
        {
            if (!Directory.Exists(folder))
                continue;

            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder, "*.spparticle", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex)
            {
                SparkyLogger.Log($"Could not list the particles folder '{folder}': {ex.Message}", "Particles");
                continue;
            }

            foreach (string file in files)
            {
                try
                {
                    JObject o = JObject.Parse(System.IO.File.ReadAllText(file));
                    string? id = (string?)o["id"];
                    string? name = (string?)o["name"];
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                        throw new InvalidDataException("it needs an \"id\" and a \"name\"");
                    if (raw.ContainsKey(id))
                    {
                        SparkyLogger.Log($"'{file}': the id '{id}' is already taken, file skipped.", "Particles");
                        continue;
                    }

                    RawPreset p = new()
                    {
                        Id = id,
                        Name = name,
                        Description = (string?)o["description"] ?? string.Empty,
                        Category = string.IsNullOrWhiteSpace((string?)o["category"]) ? "General" : ((string?)o["category"])!,
                        File = file,
                        Extends = (string?)o["extends"],
                        Order = (int?)o["order"] ?? 100,
                        Section = ReadSection((string?)o["section"], file),
                        Settings = Normalize(o["settings"] as JObject ?? new JObject(), file),
                    };
                    raw[id] = p;
                    inOrder.Add(p);
                }
                catch (Exception ex)
                {
                    SparkyLogger.Log($"'{file}' skipped: {ex.Message}", "Particles");
                }
            }
        }

        List<ParticlePreset> result = [];
        foreach (RawPreset p in inOrder)
        {
            try
            {
                JObject merged = Merged(p, raw, []);
                ParticleSettings settings = ParticleSettings.FromJson(merged.ToString(Formatting.None));
                // a texture named relative to the preset file is looked for next to it (so a preset and its pictures can travel together)
                if (!string.IsNullOrWhiteSpace(settings.Texture) && !Path.IsPathRooted(settings.Texture) && Path.GetDirectoryName(p.File) is { Length: > 0 } dir)
                    settings = settings with { Texture = Path.GetFullPath(Path.Combine(dir, settings.Texture)) };
                // the Rate of the file belongs to the emitter of the file: a clip made bigger or smaller later keeps the same thickness (see ParticleSettings.RateFollowsEmitter)
                settings = settings with { Template = p.Id };
                if (settings.RateReference <= 0 && settings.Shape != ParticleEmitterShape.Point)
                    settings = settings with { RateReference = settings.EmitterMeasure(), RateReferenceKind = settings.EmitterKind() };
                result.Add(new ParticlePreset(p.Id, p.Name, p.Description, p.Category, settings, p.File, SectionOf(p, raw)));
            }
            catch (Exception ex)
            {
                SparkyLogger.Log($"'{p.File}' skipped: {ex.Message}", "Particles");
            }
        }

        // A category sits where its first preset's "order" says (so "Smoke & Steam" can come before "Sky & Weather"), then by name; inside it by "order", then name
        Dictionary<string, int> order = inOrder.ToDictionary(p => p.Id, p => p.Order, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> categoryRank = result
            .GroupBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Min(p => order.GetValueOrDefault(p.Id, 100)), StringComparer.OrdinalIgnoreCase);
        return result
            .OrderBy(p => categoryRank[p.Category])
            .ThenBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => order.GetValueOrDefault(p.Id, 100))
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The section a file names. A name nobody knows is logged and left out (the template then shows the general section).</summary>
    private static string? ReadSection(string? name, string file)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        if (ParticleTemplateSections.Find(name) is not { } section)
        {
            SparkyLogger.Log($"'{file}': \"{name}\" is not a control section ({string.Join(", ", ParticleTemplateSections.All.Select(static s => s.Id))}), ignored.", "Particles");
            return null;
        }
        return section.Id;
    }

    /// <summary>The section of a preset: its own, else the one of the preset it extends (and so on), else none.</summary>
    private static string? SectionOf(RawPreset p, Dictionary<string, RawPreset> all)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        RawPreset? at = p;
        while (at != null && seen.Add(at.Id))
        {
            if (at.Section != null)
                return at.Section;
            at = string.IsNullOrWhiteSpace(at.Extends)
                ? null
                : all.GetValueOrDefault(at.Extends) ?? all.Values.FirstOrDefault(x => string.Equals(x.Name, at.Extends, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    /// <summary>The id of the section of friendly controls a clip made from the template with this number shows. An unknown template shows the general section.</summary>
    public static string SectionOfTemplate(int templateId) => ParticleTemplateSections.Resolve(FindByTemplate(templateId)?.Section).Id;

    /// <summary>The preset a clip with this template number was made from; null when it is not in the library any more.</summary>
    public static ParticlePreset? FindByTemplate(int templateId)
    {
        if (templateId == 0)
            return null;
        lock (Gate)
            return _byTemplate.GetValueOrDefault(templateId);
    }

    /// <summary>The settings of <paramref name="p"/> on top of the ones of the preset it extends (and so on down the chain).</summary>
    private static JObject Merged(RawPreset p, Dictionary<string, RawPreset> all, HashSet<string> chain)
    {
        if (!chain.Add(p.Id))
            throw new InvalidDataException("\"extends\" goes round in a circle (" + string.Join(" > ", chain) + " > " + p.Id + ")");

        JObject result = new();
        if (!string.IsNullOrWhiteSpace(p.Extends))
        {
            RawPreset? parent = all.GetValueOrDefault(p.Extends) ?? all.Values.FirstOrDefault(x => string.Equals(x.Name, p.Extends, StringComparison.OrdinalIgnoreCase));
            if (parent == null)
                throw new InvalidDataException($"\"extends\" names '{p.Extends}', which is not a preset");
            result = Merged(parent, all, chain);
        }
        foreach (JProperty prop in p.Settings.Properties())
            result[prop.Name] = prop.Value.DeepClone();
        return result;
    }

    // ------------------------------------------------------------------ settings text -> what ParticleSettings reads

    private static Dictionary<string, string> BuildKeyMap()
    {
        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (PropertyInfo p in typeof(ParticleSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.CanWrite)
                map[p.Name] = p.Name;
        }
        return map;
    }

    /// <summary>The members of a file's "settings" under their real names, the shape as a number and the colours as numbers: the form <see cref="ParticleSettings.FromJson"/> reads. Unknown members are logged and dropped.</summary>
    private static JObject Normalize(JObject settings, string file)
    {
        JObject result = new();
        foreach (JProperty p in settings.Properties())
        {
            if (!_canonicalKeys.TryGetValue(p.Name, out string? key))
            {
                SparkyLogger.Log($"'{file}': \"{p.Name}\" is not a particle setting, ignored.", "Particles");
                continue;
            }

            JToken value = p.Value;
            if (key == nameof(ParticleSettings.Shape) && value.Type == JTokenType.String)
            {
                // "Circle" is what the Effect Controls call a Disc
                string name = string.Equals((string?)value, "Circle", StringComparison.OrdinalIgnoreCase) ? nameof(ParticleEmitterShape.Disc) : ((string?)value ?? string.Empty);
                if (!Enum.TryParse(name, ignoreCase: true, out ParticleEmitterShape shape) || !Enum.IsDefined(shape))
                    throw new InvalidDataException($"\"shape\" is '{(string?)value}': use Point, Line, Circle (or Disc), Box, Ring, Sphere, Cone or Picture");
                value = (int)shape;
            }
            else if (key == nameof(ParticleSettings.PictureWeight) && value.Type == JTokenType.String)
            {
                if (!Enum.TryParse((string?)value, ignoreCase: true, out ParticlePictureWeight weight) || !Enum.IsDefined(weight))
                    throw new InvalidDataException($"\"pictureWeight\" is '{(string?)value}': use Alpha, Luma, Matte or Edge");
                value = (int)weight;
            }
            else if (key == nameof(ParticleSettings.PictureReveal) && value.Type == JTokenType.String)
            {
                if (!Enum.TryParse((string?)value, ignoreCase: true, out ParticlePictureReveal reveal) || !Enum.IsDefined(reveal))
                    throw new InvalidDataException($"\"pictureReveal\" is '{(string?)value}': use None, Sweep, Noise or Radial");
                value = (int)reveal;
            }
            else if (key == nameof(ParticleSettings.Fill) && value.Type == JTokenType.String)
            {
                if (!Enum.TryParse((string?)value, ignoreCase: true, out ParticleFill fill) || !Enum.IsDefined(fill))
                    throw new InvalidDataException($"\"fill\" is '{(string?)value}': use Inside or Surface");
                value = (int)fill;
            }
            else if (key == nameof(ParticleSettings.Launch) && value.Type == JTokenType.String)
            {
                if (!Enum.TryParse((string?)value, ignoreCase: true, out ParticleLaunch launch) || !Enum.IsDefined(launch))
                    throw new InvalidDataException($"\"launch\" is '{(string?)value}': use Fixed, Outward or Inward");
                value = (int)launch;
            }
            else if (key == nameof(ParticleSettings.SizeCurve) && value.Type == JTokenType.String)
            {
                // "EaseOut" / "Pop" ...: System.Text.Json reads an enum from a number only, and a file it cannot read gives the plain default smoke, so the name is turned into its number here
                if (!Enum.TryParse((string?)value, ignoreCase: true, out ParticleSizeCurve curve) || !Enum.IsDefined(curve))
                    throw new InvalidDataException($"\"sizeCurve\" is '{(string?)value}': use Linear, EaseIn, EaseOut or Pop");
                value = (int)curve;
            }
            else if (key == nameof(ParticleSettings.SheetMode) && value.Type == JTokenType.String)
            {
                if (!Enum.TryParse((string?)value, ignoreCase: true, out ParticleSheetMode mode) || !Enum.IsDefined(mode))
                    throw new InvalidDataException($"\"sheetMode\" is '{(string?)value}': use Still, OverLifetime, Loop or Random");
                value = (int)mode;
            }
            else if ((key == nameof(ParticleSettings.ColorStart) || key == nameof(ParticleSettings.ColorMid) || key == nameof(ParticleSettings.ColorEnd)) && value.Type == JTokenType.String)
            {
                string text = ((string?)value ?? string.Empty).Trim().TrimStart('#');
                if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    text = text[2..];
                if (!int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
                    throw new InvalidDataException($"\"{p.Name}\" is '{(string?)value}': use a colour like \"#FFD060\"");
                value = rgb & 0xFFFFFF;
            }
            result[key] = value;
        }
        return result;
    }

    private static string Slug(string name)
    {
        char[] chars = name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        string s = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return s.Length == 0 ? "particles" : s;
    }
}
