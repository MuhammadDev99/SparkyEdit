namespace SparkyEdit.Features;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

// ==========================================================================================
// SAVE SERVICE BLUEPRINT  (Features/SaveService/Save.Blueprint.cs)
//
// Saves and loads a PROJECT as a single ".sparky" file.
// A project = the asset pool (Core.Instance) + every Timeline (TimelineOperations) + a little view state.
//
// This file is the contract only: types, interfaces and the rules the implementation must follow.
// Nothing here runs. Planned implementation files (same split as Settings / History):
//
//   Features/SaveService/Save.Blueprint.cs   this file (DTOs, contracts, errors)
//   Features/SaveService/Save.Service.cs     SaveService : ISaveOperations, ISingleton<SaveService>
//   Features/SaveService/Save.Mapper.cs      live model <-> DTOs (the ONLY place that knows both), repairs on load
//   Features/SaveService/Save.Io.cs          atomic write, backup, read, version check + migration chain
//   Features/SaveService/Save.Validate.cs    structural pre-flight checks on a parsed file (Limits, duplicate ids)
//   Features/SaveService/Save.Dialogs.cs     file pickers and the "Save changes?" prompt
//   Features/SaveService/Save.Paths.cs        SparkyPaths: default project folder, name sanitizing, cache root
//
// ------------------------------------------------------------------------------------------
// RULES THIS BLUEPRINT RELIES ON
//   1. The file stores EDIT state only. Selection (Clip.SelectType, Transition.IsSelected,
//      Marker.IsSelected, selected gaps / cuts), hover, tool, snapping and undo history are
//      never saved. Same line History draws ("History records EDIT state only").
//   2. The live model is never serialized directly. Everything goes through DTOs, so renaming
//      a C# property can never silently change the file format.
//   3. References inside the file are by id (assets, clips) or by index (tracks), never by
//      object. Tracks are auto-created / auto-pruned by the engine, so a Track has no stable
//      identity worth saving: a track is "the Nth track of this timeline" (History rule 3).
//   4. Load builds the WHOLE project in memory first and swaps it in at the end. A bad file can
//      never leave the user with a half-replaced project.
//   5. Save never blocks the UI beyond the snapshot: snapshot on the UI thread (cheap, O(n) over
//      clips), serialize + write on a background task (same idea as SettingsStore.SaveAsync).
//   6. Writes are atomic: temp file, then File.Move(overwrite). A crash mid-save leaves the old
//      file intact (SettingsStore.WriteFile already does this; reuse the same pattern).
//   7. The file is UTF-8 JSON, human readable and diffable (Newtonsoft, Indented,
//      StringEnumConverter, as in SettingsStore). Enum NAMES are part of the file format:
//      never rename an enum member (FrameRate, ClipType, LabelColor, TransitionType ...)
//      without a migration.
// ==========================================================================================


// ------------------------------------------------------------------------------------------
// 1. FILE FORMAT
//
//    {
//      "format": "sparky",                // magic: lets us reject random .json renamed to .sparky
//      "formatVersion": 3,                // bumped on every breaking change; migrations upgrade old files
//      "writtenBy": "SparkyEdit 0.1.0",   // informational (support / bug reports)
//      "savedAtUtc": "2026-10-13T05:35:00.0000000Z",
//      "project":   { "name": "...", "activeTimelineId": 1 },
//      "assets":    [ { "id": 3, "kind": "Video", "name": "a.mp4", "source": {...}, "video": {...} }, ... ],
//      "timelines": [ { "id": 1, "name": "Main Sequence", "frameRate": "Fps30", "playhead": 120,
//                       "workAreaIn": null, "workAreaOut": null,
//                       "tracks":  [ { "index": 0, "isEnabled": true, ..., "clips": [...], "transitions": [...] } ],
//                       "markers": [ ... ],
//                       "view":    { "zoom": 0.35, "scrollX": 0, "scrollY": 0, "trackHeights": [50, 50, ...] } } ]
//    }
//
//    Clips and transitions live INSIDE their track (matches the engine: Track.Clips / Track.Transitions,
//    sorted by Start). A clip's track is therefore implicit and cannot disagree with its own index.
//
//    Not saved: Track.Id and Gap / Cut (derived from clips), PlayheadPosition history, cache thumbnails.
//    Saved but derived (see "Cache paths" in section 7): proxy / filmstrip / peaks paths.
// ------------------------------------------------------------------------------------------

public static class SparkyFormat
{
    public const string Magic = "sparky";
    public const string Extension = ".sparky";

    /// <summary>The version this build WRITES. Reading older versions goes through migrations.</summary>
    public const int CurrentVersion = 14; // 14: Template assets & timeline clips (AssetType.Template, ClipType.Template, ClipDto.TemplateClipId); 13: PBR Material assets (Kind Material, MaterialDto on AssetDto) and materialAsset param on Material effect; 12: the project can carry shared transforms (Kind SharedTransform, its movement in "sharedEffects" of the AssetDto) and clips can point at one ("sharedTransformId" of the ClipDto): older builds would drop them on their next save, so they refuse the file; 11: the project can carry the custom effects and transitions ("customEffects" / "customTransitions", each the self-contained JSON of one definition): older builds would drop them on their next save, so they refuse the file; 10: the project can carry the Assets panel's folders ("assetFolders", see AssetFolderDto): older builds would drop them on their next save, so they refuse the file; 9: the project can carry roto effects ("rotoAssets", see RotoAssetDto): older builds would drop them on their next save, so they refuse the file; 8: a track can carry a second point ("x2" / "y2" of TrackAssetDto: a two point track that also follows rotation and scale; older builds would read it as a one point track and drop the second point on their next save, so they refuse the file); 7: the project can carry tracks ("trackAssets", see TrackAssetDto) and clips the Tracking effect; 6: transitions can carry settings (shader parameters and a speed curve); 5: imported 3D model assets (glTF) with a "model" block; 4: 3D primitive assets (cube / sphere) with a "shape"; 2: clips can carry effects; 3: keyframes can carry a speed curve. Older builds would drop either on their next save, so they refuse the file

    /// <summary>Oldest version this build still knows how to migrate. Older files are rejected with a clear message.</summary>
    public const int OldestReadableVersion = 1;

    public const string AutosaveSuffix = ".autosave";
    public const string BackupSuffix = ".bak";
}

// ------------------------------------------------------------------------------------------
// 2. DTOs  (immutable records, plain data, no live-model references)
// ------------------------------------------------------------------------------------------

public sealed record SparkyFile
{
    public string Format { get; init; } = SparkyFormat.Magic;
    public int FormatVersion { get; init; } = SparkyFormat.CurrentVersion;
    public string WrittenBy { get; init; } = string.Empty;
    /// <summary>ISO 8601 text on purpose (a DateTime would be re-parsed by the serializer and could shift).</summary>
    public string SavedAtUtc { get; init; } = string.Empty;

    public ProjectDto Project { get; init; } = new();
    public IReadOnlyList<AssetDto> Assets { get; init; } = [];
    public IReadOnlyList<TimelineDto> Timelines { get; init; } = [];

    /// <summary>The tracks of the Track panel (null / missing in a file from before version 7).</summary>
    public IReadOnlyList<TrackAssetDto>? TrackAssets { get; init; }

    /// <summary>The roto effects kept in the Assets panel (null / missing in a file from before version 9).</summary>
    public IReadOnlyList<RotoAssetDto>? RotoAssets { get; init; }

    /// <summary>The folders of the Assets panel with the assets in them (null / missing in a file from before version 10).</summary>
    public IReadOnlyList<AssetFolderDto>? AssetFolders { get; init; }

    /// <summary>The custom effects of the project, each the self-contained JSON of the definition with its HLSL (null / missing in a file from before version 11). They are not in the Effects panel.</summary>
    public IReadOnlyList<string>? CustomEffects { get; init; }

    /// <summary>The custom transitions of the project, same form as <see cref="CustomEffects"/> (null / missing in a file from before version 11).</summary>
    public IReadOnlyList<string>? CustomTransitions { get; init; }
}

/// <summary>One folder of the Assets panel: its path ("Shots/Day 1") and the ids of the assets in it (an empty folder is kept).</summary>
public sealed record AssetFolderDto
{
    public string Path { get; init; } = string.Empty;
    public IReadOnlyList<int> Assets { get; init; } = [];
}

/// <summary>
/// One roto effect (see <c>SparkyEdit.RotoPanel.RotoAsset</c>): the cutout outline of one video, frame by frame, plus the matte settings. Grid frame n shows the moment n / <see cref="GridFps"/> seconds
/// of the video. <see cref="Counts"/> is one little-endian uint16 per grid frame (outline points of that frame, 0 = not rotoscoped), <see cref="Points"/> the outlines of all frames one after
/// the other, two little-endian float32 (u, v in 0..1) per point; both base64.
/// </summary>
public sealed record RotoAssetDto
{
    public required int Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>The video asset the outlines belong to: the effect only goes on clips that play it.</summary>
    public int SourceAssetId { get; init; }
    public int SourceClipId { get; init; }
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    public double GridFps { get; init; }

    /// <summary>Grid frame of the first entry of <see cref="Counts"/>.</summary>
    public int FirstFrame { get; init; }
    public string Counts { get; init; } = string.Empty;
    public string Points { get; init; } = string.Empty;

    public double Feather { get; init; }
    public double Expansion { get; init; }
    public double Opacity { get; init; } = 100.0;
    public bool Invert { get; init; }
    public bool Smooth { get; init; }
}

/// <summary>
/// One track of the Track panel (see <c>SparkyEdit.Tracking.TrackAsset</c>): the samples of one point followed through one video clip. The arrays are base64 text to keep the file small:
/// <see cref="X"/> and <see cref="Y"/> are one little-endian float32 per frame, <see cref="State"/> one byte per frame (0 not tracked, 1 found, 2 lost).
/// </summary>
public sealed record TrackAssetDto
{
    public required int Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>The clip the point was tracked on (the Tracking effect of a clip follows its timing).</summary>
    public int SourceClipId { get; init; }

    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    public int PatchSize { get; init; }
    public string X { get; init; } = string.Empty;
    public string Y { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;

    /// <summary>
    /// The second point of a two point track, in the same format as <see cref="X"/> / <see cref="Y"/> (same number of frames). Null / missing = a track of one point. <see cref="State"/> of a two point
    /// track says "found" only where BOTH points were found.
    /// </summary>
    public string? X2 { get; init; }
    public string? Y2 { get; init; }

    /// <summary>
    /// The video the point was tracked on (id of its asset) and how the samples map onto it: sample n shows the moment <see cref="MediaStartSeconds"/> + n * <see cref="MediaSecondsPerFrame"/> of the file.
    /// Lets the cards show the real footage under the path. All missing in a track kept before this was remembered (the card then looks for the source clip on the timeline).
    /// </summary>
    public int? SourceAssetId { get; init; }
    public double? MediaStartSeconds { get; init; }
    public double? MediaSecondsPerFrame { get; init; }

    /// <summary>Frame rate of the timeline the track was made in (only used for its length).</summary>
    public double? FrameRate { get; init; }

    /// <summary>
    /// A camera track (the solved camera of the video, see <c>SparkyEdit.Tracking.CameraPath</c>); all missing in a track of a point. <see cref="X"/> / <see cref="Y"/> still hold where the origin of the solved world is seen.
    /// <see cref="CamR"/> = 9 and <see cref="CamT"/> = 3 little-endian float32 per frame, base64 (a frame the solver could not solve is all zeros). Older builds ignore these and keep the track as a one point track.
    /// </summary>
    public double? CamFov { get; init; }
    public double? CamHeight { get; init; }
    public double? CamRms { get; init; }
    public bool? CamGround { get; init; }
    public string? CamR { get; init; }
    public string? CamT { get; init; }

    /// <summary>The 3D points of the camera solve (the point cloud the Scene Viewer shows): 3 little-endian float32 per point (x, y, z in the solved world, metres), base64. Missing in a track kept by an older build.</summary>
    public string? CamPts { get; init; }

    /// <summary>How bright the video was at each of the 3D points (the shade of the Gaussian splats): one little-endian float32 (0..1) per point, base64. Missing in a track kept by an older build.</summary>
    public string? CamShade { get; init; }

    /// <summary>The top view of the real ground (a GroundTexture): the brightness of every cell, one byte each, base64. Missing in a track kept by an older build.</summary>
    public string? CamGroundTex { get; init; }

    /// <summary>Where that texture lies and how big it is: "minX;minZ;cell;width;height" (invariant culture; metres of the solved world).</summary>
    public string? CamGroundInfo { get; init; }
}

public sealed record ProjectDto
{
    public string Name { get; init; } = "Untitled";

    /// <summary>The timeline that was on screen. Null / unknown id falls back to the first timeline.</summary>
    public int? ActiveTimelineId { get; init; }
}

/// <summary>
/// One asset of the pool. <see cref="Kind"/> picks which metadata block is filled.
/// The existing metadata classes (VideoMetadata, AudioMetadata, ImageMetadata, FilmstripInfo) are plain init-only
/// data, so v1 reuses them as-is instead of mirroring them (less code to keep in sync).
/// Trade-off: renaming one of their properties changes the file; the golden-file test (section 8) catches that.
/// </summary>
public sealed record AssetDto
{
    public required int Id { get; init; }
    public required AssetType Kind { get; init; } // Video | Audio | Image | Sequence | EditedClip | Transition (others reserved)
    public string Name { get; init; } = string.Empty;

    /// <summary>Where the media lives. Needed to relink when the project is moved to another machine / drive.</summary>
    public MediaSourceDto? Source { get; init; }

    public VideoMetadata? Video { get; init; }
    public VideoMetadata? VideoProxy { get; init; }
    public AudioMetadata? Audio { get; init; }
    public AudioMetadata? AudioProxy { get; init; }
    public ImageMetadata? Image { get; init; }
    public ImageMetadata? ImageProxy { get; init; }
    public ImageMetadata? Thumbnail { get; init; }

    /// <summary>True when the asset was in the asset panel's pool (Core.Instance). False for assets that only exist because a
    /// clip / transition / video points at them (transition assets, embedded audio).</summary>
    public bool InPool { get; init; }

    public FilmstripInfo? Filmstrip { get; init; }
    public string? PeaksPath { get; init; }

    /// <summary>AudioAsset only: true for Vocals / Noise stems produced by the Vocal Isolator so they are ignored when selecting clips to isolate. Omitted when false.</summary>
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    public bool IgnoreInVocalIsolator { get; init; }

    /// <summary>SequenceAsset only (and EditedClipAsset, Kind EditedClip): id of the timeline (in <see cref="SparkyFile.Timelines"/>) the sequence plays / the edited clip's snapshot is.</summary>
    public int? TimelineId { get; init; }

    /// <summary>SharedTransform only: the Transform parameters of the group (position, rotation, scale, pivot, with their keyframes in frames of the timeline the members sit in). Omitted when the group does nothing.</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public IReadOnlyList<EffectDto>? SharedEffects { get; init; }

    /// <summary>SharedTransform only: 1 = Individual Origins (each member turns about its own centre). Omitted for Median Point, the default, so files of ordinary groups stay byte for byte as before.</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public int? SharedPivot { get; init; }

    /// <summary>ProjectAsset only: path of the other project file it plays. Present = the timeline is NOT in this file (it is read from there); missing = embedded (<see cref="TimelineId"/>).</summary>
    public string? LinkedFile { get; init; }

    /// <summary>PrimitiveAsset (Kind ThreeD) only: which built-in object it is. Missing = Cube.</summary>
    public PrimitiveShape? Shape { get; init; }

    /// <summary>ModelAsset (Kind ThreeD) only: the imported glTF. Present = a model (its file is <see cref="Source"/>), missing = a built-in <see cref="Shape"/>.</summary>
    public ModelDto? Model { get; init; }

    /// <summary>TextAsset (Kind Text) only: the text and how it looks. Nothing here is a file reference.</summary>
    public TextDto? Text { get; init; }

    /// <summary>ImageAsset only: the settings of a particle emitter (JSON). Missing = an ordinary picture.</summary>
    public string? ParticleJson { get; init; }

    /// <summary>VideoAsset only: ids of the audio assets that came out of its embedded audio (Asset.AudioProjectItems).</summary>
    public IReadOnlyList<int> EmbeddedAudioAssetIds { get; init; } = [];

    /// <summary>TransitionAsset (Kind Transition) only: which built-in look it is. Missing = CrossDissolve (projects saved before the transitions panel).</summary>
    public TransitionKind? Style { get; init; }

    /// <summary>TransitionAsset only: the id of a shader transition (a .sptrans file). Missing = the built-in look <see cref="Style"/>.</summary>
    public string? TransitionId { get; init; }

    /// <summary>TransitionAsset only, shader transitions: the definition itself (id, name, parameters and HLSL), so the project plays on a machine that does not have the file.</summary>
    public string? TransitionDefinition { get; init; }

    /// <summary>TransitionAsset only, text transitions: the id of the Text Effects preset that plays (no shader, no definition). Missing = a picture or audio transition.</summary>
    public string? TextPresetId { get; init; }

    /// <summary>MaterialAsset (Kind Material) only: PBR surface material properties and optional texture map paths.</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public MaterialDto? Material { get; init; }
}

public sealed record MaterialDto
{
    public uint BaseColor { get; init; } = 0xFFDCE2EC;
    public double Metallic { get; init; }
    public double Roughness { get; init; } = 0.42;
    public double Opacity { get; init; } = 1.0;
    public double NormalStrength { get; init; } = 1.0;
    public double AoStrength { get; init; } = 1.0;
    public uint EmissiveColor { get; init; } = 0xFF000000;
    public double EmissiveStrength { get; init; }
    public double UvTiling { get; init; } = 1.0;
    public string? AlbedoMapPath { get; init; }
    public string? MetallicMapPath { get; init; }
    public string? RoughnessMapPath { get; init; }
    public string? OpacityMapPath { get; init; }
    public string? NormalMapPath { get; init; }
    public string? AoMapPath { get; init; }
    public string? EmissiveMapPath { get; init; }
}

/// <summary>Everything a TextAsset is. Missing members in older / newer files fall back to the TextAsset defaults.</summary>
public sealed record TextDto
{
    public string Text { get; init; } = "Your text";
    public string FontFamily { get; init; } = "Segoe UI";
    public double FontSize { get; init; } = 96;
    public bool Bold { get; init; } = true;
    public bool Italic { get; init; }
    public int Align { get; init; } = (int)SparkyEdit.AssetPanel.TextAlign.Center;
    public double LineSpacing { get; init; } = 1.1;
    public uint Color { get; init; } = 0xFFFFFFFF;
    public double OutlineWidth { get; init; }
    public uint OutlineColor { get; init; } = 0xFF000000;
    public bool Shadow { get; init; }

    /// <summary>Parts of the text that look different from the rest (see TextSpan). Missing in older projects = none.</summary>
    public IReadOnlyList<TextSpanDto> Spans { get; init; } = [];

    /// <summary>When each word is spoken (seconds from the start of the clip), one per word of the text: what Word Sync follows. Missing in older projects = none (the words are spread over the clip).</summary>
    public IReadOnlyList<WordTimeDto> WordTimes { get; init; } = [];
}

/// <summary>The moment one word of a text is spoken, seconds counted from the start of its clip.</summary>
public sealed record WordTimeDto
{
    public double Start { get; init; }
    public double End { get; init; }
}

/// <summary>One part of a text with its own look; every look member that is missing is "as the text itself".</summary>
public sealed record TextSpanDto
{
    public int Start { get; init; }
    public int End { get; init; }
    public double? Size { get; init; }
    public bool? Bold { get; init; }
    public bool? Italic { get; init; }
    public string? FontFamily { get; init; }
    public uint? Color { get; init; }
    public double? OutlineWidth { get; init; }
    public uint? OutlineColor { get; init; }
}

/// <summary>What a ModelAsset keeps besides its source file (the .zip / .gltf / .glb in <see cref="AssetDto.Source"/>).</summary>
public sealed record ModelDto
{
    /// <summary>Where the model is inside the zip (forward slashes). Null when the source is a .gltf / .glb file itself.</summary>
    public string? Entry { get; init; }

    /// <summary>Triangle count shown in the asset panel, so the card does not need the model loaded.</summary>
    public int Triangles { get; init; }

    /// <summary>Texture filtering of the model (0 smooth, 1 pixelated, 2 nearest; see ModelTextureFilter). Missing in older projects = 0 = smooth, as it always was.</summary>
    public int TextureFilter { get; init; }

    /// <summary>Size multiplier of the model (see ModelAsset.SizeMultiplier). Missing in older projects = 0, read as 1 (the file's own size).</summary>
    public double SizeMultiplier { get; init; }
}

public sealed record MediaSourceDto
{
    /// <summary>Absolute path as it was when saved (first thing tried on load).</summary>
    public string AbsolutePath { get; init; } = string.Empty;

    /// <summary>Path relative to the .sparky file's folder (second thing tried: survives moving project + media together).</summary>
    public string? RelativePath { get; init; }

    /// <summary>Size when saved. A cheap "is this still the same file?" check; a mismatch is a warning, not an error.</summary>
    public long SizeBytes { get; init; }
}

public sealed record TimelineDto
{
    public required int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public FrameRate FrameRate { get; init; } = FrameRate.Fps30;

    /// <summary>Frame size in pixels (ProjectResolution.Min..Max). Missing in older files = 1920 x 1080; out-of-range values are clamped on load.</summary>
    public int Width { get; init; } = ProjectResolution.DefaultWidth;
    public int Height { get; init; } = ProjectResolution.DefaultHeight;

    /// <summary>Audio sample rate in Hz (one of ProjectAudio.SampleRates). Missing in older files = 48000; an unknown value becomes 48000 on load.</summary>
    public int SampleRate { get; init; } = ProjectAudio.DefaultSampleRate;
    public int PlayheadPosition { get; init; }
    public int? WorkAreaIn { get; init; }
    public int? WorkAreaOut { get; init; }

    /// <summary>Index = Track.Index. Gaps in the list are allowed on load (missing tracks are created empty).</summary>
    public IReadOnlyList<TrackDto> Tracks { get; init; } = [];
    public IReadOnlyList<MarkerDto> Markers { get; init; } = [];

    /// <summary>Null = use defaults (Config.TimelineZoom, scroll 0, Config.DefaultTrackHeight).</summary>
    public TimelineViewDto? View { get; init; }
}

public sealed record TrackDto
{
    public required int Index { get; init; }
    public bool IsEnabled { get; init; } = true;
    public bool IsLocked { get; init; }
    public bool IsTargeted { get; init; } = true;
    public bool IsSyncLocked { get; init; } = true;

    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    public float AudioGainDb { get; init; }

    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    public float AudioPan { get; init; }

    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    public bool IsMuted { get; init; }

    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    public bool IsSolo { get; init; }

    public IReadOnlyList<ClipDto> Clips { get; init; } = [];
    public IReadOnlyList<TransitionDto> Transitions { get; init; } = [];
}

/// <summary>Mirrors <see cref="ClipData"/> (History) plus the init-only parts: Id, Type, AssetId. No SelectType.</summary>
public sealed record ClipDto
{
    public required int Id { get; init; }
    public required ClipType Type { get; init; }
    public int? AssetId { get; init; }
    public int Start { get; init; }
    public int Duration { get; init; }
    public int SourceIn { get; init; }
    public double Speed { get; init; } = 1.0;
    public bool IsReversed { get; init; }
    public bool IsEnabled { get; init; } = true;
    public bool IsViewLocked { get; init; }
    public bool FxEnabled { get; init; } = true;
    public LabelColor? Color { get; init; }
    public int? LinkId { get; init; }
    public int? GroupId { get; init; }

    /// <summary>The id of the shared transform asset this clip moves with (see SharedTransformAsset). Omitted when it has none. Not the same thing as <see cref="GroupId"/> (clips selected together).</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public int? SharedTransformId { get; init; }

    /// <summary>The id of the <see cref="ClipType.Template"/> clip on the same timeline whose effects this clip inherits live. Omitted when it has none.</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public int? TemplateClipId { get; init; }

    /// <summary>Effect parameters that differ from their defaults. Omitted from the file when the clip has none.</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public IReadOnlyList<EffectDto>? Effects { get; init; }
}

/// <summary>One effect of a clip. The id and parameter keys are stable strings (EffectRegistry): never renamed.</summary>
public sealed record EffectDto
{
    public required string Id { get; init; }
    public int Instance { get; init; }
    public bool Enabled { get; init; } = true;
    public IReadOnlyList<ParamDto> Params { get; init; } = [];

    /// <summary>
    /// Only for an effect of the Effects panel (a shader, see EffectLibrary): its whole definition (parameters and HLSL), so the project opens on a machine that does not have the effect's file.
    /// An effect the machine already has wins over this copy. Omitted for the built-in effects.
    /// </summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? Definition { get; init; }
}

/// <summary>One parameter: Value = static value (x, y, z, w trimmed to the kind); Keys = keyframe track when animated (every key holds the WHOLE value).</summary>
public sealed record ParamDto
{
    public required string Key { get; init; }
    public IReadOnlyList<double> Value { get; init; } = [];

    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public IReadOnlyList<KeyframeDto>? Keys { get; init; }

    /// <summary>Keyframing switched off: the keys are kept but ignored and Value is used. Omitted when false (older files simply lack it).</summary>
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    public bool KeysOff { get; init; }
}

/// <summary>
/// Frame is clip-local (0 = the clip's first frame). Curve = the speed curve of the segment from this key to the next, as flat
/// pairs [t, p, t, p ...] (the interior handles; both 0..1). Omitted = constant speed (older files simply lack it).
/// </summary>
public sealed record KeyframeDto
{
    public int Frame { get; init; }
    public IReadOnlyList<double> Value { get; init; } = [];
    public Interpolation Out { get; init; } = Interpolation.Linear;

    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public IReadOnlyList<double>? Curve { get; init; }

    /// <summary>The bezier handle of a Smooth key (a displacement from Value, same layout as Value); absent = automatic.</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public IReadOnlyList<double>? Handle { get; init; }

    /// <summary>The incoming bezier handle when it was bent on its own (Shift); absent = it mirrors Handle.</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public IReadOnlyList<double>? HandleIn { get; init; }
}

/// <summary>Clip references are clip ids; both clips must be on the same track as the transition.</summary>
public sealed record TransitionDto
{
    public required int Id { get; init; }
    public required int AssetId { get; init; }
    public required TransitionType Type { get; init; }
    public int? ClipLeftId { get; init; }
    public int? ClipRightId { get; init; }
    public int LeftDuration { get; init; }
    public int RightDuration { get; init; }

    /// <summary>
    /// What the user changed on the look's shader parameters: the .sptrans name of the parameter -> its value. Only parameters that differ from the look's default are written,
    /// and they are found by NAME (not position), so a transition file whose parameters were reordered still loads right. ("#0".."#3" when the look is unknown on this machine.)
    /// Omitted when there are none.
    /// </summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public Dictionary<string, double>? Params { get; init; }

    /// <summary>The speed curve of the transition as flat pairs [t, p, t, p ...] (see <see cref="KeyframeDto.Curve"/>). Omitted = constant speed.</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public IReadOnlyList<double>? Curve { get; init; }

    /// <summary>The sound effect of the transition (see <c>TransitionSfx</c>): a sound's id, or "auto" for the one that suits the look. Omitted = None (silent: what every project from before transition sounds means, and the default). An id this version does not know plays as Auto.</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? Sound { get; init; }

    /// <summary>The level of the transition's sound effect in percent. Omitted = 100 (as generated).</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public double? SoundVolume { get; init; }

    /// <summary>True = an audio-asset sound is stretched to the transition's length. Omitted = false (it plays at its own length).</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public bool? SoundStretch { get; init; }

    /// <summary>Stage 11: baked 3D mini-scene JSON for <c>"mode": "scene"</c> transitions so projects reopen identically even if the template file changes later. Omitted for non-scene transitions.</summary>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? BakedScene { get; init; }
}

public sealed record MarkerDto
{
    public required int Id { get; init; }
    public int Start { get; init; }
    public string Name { get; init; } = string.Empty;
    public LabelColor Color { get; init; } = LabelColor.Green;
}

/// <summary>Purely cosmetic. Restored best-effort; a missing or out-of-range value silently falls back to the default.</summary>
public sealed record TimelineViewDto
{
    public float Zoom { get; init; }
    public float ScrollX { get; init; }
    public float ScrollY { get; init; }
    public IReadOnlyList<double> TrackHeights { get; init; } = [];
}

// ------------------------------------------------------------------------------------------
// 3. PUBLIC CONTRACT  (reach it through SaveService.Instance, like SettingsStore.Instance)
// ------------------------------------------------------------------------------------------

public interface ISaveOperations
{
    // ---- current project (read-only view; the values live in ProjectContext) ----

    /// <summary>Path of the open project, null for an unsaved new project.</summary>
    string? CurrentPath { get; }

    /// <summary>
    /// True when there is anything to lose: any timeline's History.IsDirty(), or the asset pool changed since the
    /// last save (importing / deleting assets is not a History entry, so the service counts it itself), or the
    /// last save attempt failed.
    /// </summary>
    bool IsDirty { get; }

    // ---- commands ----

    /// <summary>
    /// Saves to <see cref="CurrentPath"/>. With no path yet it asks for one (same as SaveAs). Returns Cancelled when
    /// the user dismisses the picker. A failure never throws to the caller; it comes back in the result.
    /// </summary>
    Task<SaveResult> SaveAsync(CancellationToken ct = default);

    /// <summary>Asks for a new path, writes there, and makes that file the current project.</summary>
    Task<SaveResult> SaveAsAsync(CancellationToken ct = default);

    /// <summary>Writes to an explicit path without changing the current project or its dirty state ("Save a copy").</summary>
    Task<SaveResult> SaveCopyAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Opens a project. Runs the "unsaved changes?" guard first (Save / Don't save / Cancel). <paramref name="path"/>
    /// null = show the file picker. On failure the currently open project is untouched (rule 4).
    /// </summary>
    Task<LoadResult> OpenAsync(string? path = null, CancellationToken ct = default);

    /// <summary>Same guard, then replaces everything with one empty timeline (what MainWindow does today at startup).</summary>
    Task<bool> NewProjectAsync();

    /// <summary>
    /// Startup window: a new project with a name and frame rate, written to disk at once (so auto save has a path and the project is
    /// in the recent list straight away). <see cref="NewProjectOptions.Folder"/> is the PARENT folder; the file goes to
    /// <c>Folder/Name/Name.sparky</c> (see <see cref="SparkyPaths.ResolveNewProjectPath"/>). No unsaved-changes guard: it is only
    /// meant for the first project after launch. False = it could not be created (the user was told).
    /// </summary>
    Task<bool> NewProjectAsync(NewProjectOptions options);

    /// <summary>Runs the unsaved-changes guard; true = safe to continue (closing the window, opening another file ...).</summary>
    Task<bool> ConfirmCanDiscardAsync();

    // ---- events (UI only: window title, menus, notifications) ----

    /// <summary>Raised when CurrentPath, project name or IsDirty changed. The title bar listens ("name* - SparkyEdit").</summary>
    event Action? StateChanged;

    /// <summary>Raised after a save finished (success or failure), with the result.</summary>
    event Action<SaveResult>? Saved;

    /// <summary>Raised after a project was swapped in, with the report. Viewers / panels rebuild from the new engine state here.</summary>
    event Action<LoadResult>? Opened;
}

/// <summary>
/// Same idea as TimelineContext / AssetPanelContext: only HOLDS the values (global, one project at a time), no behaviour.
/// SaveService changes them, everybody else reads them and listens to Changed.
/// </summary>
public sealed class ProjectContext : ISingleton<ProjectContext>
{
    public static ProjectContext Instance { get; } = new();
    private ProjectContext() { }

    public event Action? Changed;

    private string? _path;
    private string _name = "Untitled";

    public string? Path { get => _path; set { if (_path == value) return; _path = value; Changed?.Invoke(); } }
    public string Name { get => _name; set { if (_name == value) return; _name = value; Changed?.Invoke(); } }
}

// ------------------------------------------------------------------------------------------
// 4. RESULTS AND ERRORS
// ------------------------------------------------------------------------------------------

public enum SaveOutcome { Saved, Cancelled, Failed }

public sealed record SaveResult(SaveOutcome Outcome, string? Path = null, Exception? Error = null);

public enum LoadOutcome
{
    Loaded,
    LoadedWithWarnings, // opened, but something was dropped / offline (see Warnings)
    Cancelled,          // user dismissed the picker or the unsaved-changes prompt
    Failed,             // nothing changed, the previous project is still open
}

public enum LoadWarningKind
{
    MediaMissing,        // source file not found at either path (asset opens offline, clips are kept)
    MediaChanged,        // found, but size / date differ from when saved
    CacheMissing,        // proxy / filmstrip / peaks file gone: asset needs re-processing, still editable
    DanglingAssetRef,    // a clip pointed at an asset id that is not in the file: clip dropped
    DanglingClipRef,     // a transition pointed at a clip id that does not exist: transition dropped
    InvalidClip,         // negative start / duration, speed <= 0 ... : clip dropped
    OverlappingClips,    // two clips overlap on one track: the later one was dropped (engine invariant)
    DuplicateId,         // same id (or track index) twice in one scope: the later one was dropped
    UnsupportedAsset,    // asset kind this build cannot restore (folder, text ...): dropped, clips using it are dropped too
    InvalidTrack,        // track index outside [0, Limits.TrackCount): track and its clips dropped
    InvalidEffect,       // unknown effect id / wrong clip type / bad numbers: the effect (or parameter) was dropped, the clip is kept
}

public sealed record LoadWarning(LoadWarningKind Kind, string Message, int? EntityId = null);

public sealed record LoadResult(
    LoadOutcome Outcome,
    string? Path = null,
    IReadOnlyList<LoadWarning>? Warnings = null,
    SparkyFileError? Error = null
);

public enum SparkyFileErrorCode
{
    NotFound,
    AccessDenied,
    NotASparkyFile,      // not JSON, or "format" != "sparky"
    Corrupt,             // JSON ends early / required structure missing
    TooNew,              // formatVersion > CurrentVersion: "update SparkyEdit to open this project"
    TooOld,              // formatVersion < OldestReadableVersion
    TooLarge,            // counts above Limits before anything is built
    WriteFailed,         // disk full, read-only target, locked by another process
}

/// <summary>User-facing failure. <see cref="Message"/> is safe to show in a Notification as-is.</summary>
public sealed class SparkyFileError(SparkyFileErrorCode code, string message, Exception? inner = null)
{
    public SparkyFileErrorCode Code { get; } = code;
    public string Message { get; } = message;
    public Exception? Inner { get; } = inner;
}

// ------------------------------------------------------------------------------------------
// 5. INTERNAL CONTRACTS  (what the implementation is split along; keeps SaveService testable)
// ------------------------------------------------------------------------------------------

/// <summary>A fully built project that is not part of the app yet (output of SparkyMapper.Build).</summary>
internal sealed class LoadedProject
{
    public required string Name { get; init; }

    /// <summary>The assets that go into the asset panel (Core.ReplaceAll). Assets that only exist through clips are not here.</summary>
    public required IReadOnlyList<Asset> PoolAssets { get; init; }

    /// <summary>Asset id -> why it cannot be used (media offline, never finished processing). Shown as Failed cards.</summary>
    public required IReadOnlyDictionary<int, string> FailedAssets { get; init; }

    public required IReadOnlyList<Timeline> Timelines { get; init; }
    public required Timeline Active { get; init; }

    /// <summary>View state per timeline id (zoom, scroll, track heights). Missing = defaults.</summary>
    public required IReadOnlyDictionary<int, TimelineViewDto> Views { get; init; }

    /// <summary>The tracks of the Track panel. Empty for a new project.</summary>
    public IReadOnlyList<SparkyEdit.Tracking.TrackAsset> TrackAssets { get; init; } = [];

    /// <summary>The roto effects of the Assets panel. Empty for a new project.</summary>
    public IReadOnlyList<SparkyEdit.RotoPanel.RotoAsset> RotoAssets { get; init; } = [];

    /// <summary>The folders of the Assets panel with the ids of their assets. Empty for a new project.</summary>
    public IReadOnlyList<AssetFolderDto> AssetFolders { get; init; } = [];

    /// <summary>The custom effects of the project (self-contained JSON each). Empty for a new project: opening it removes the custom effects of the project that was open.</summary>
    public IReadOnlyList<string> CustomEffects { get; init; } = [];

    /// <summary>The custom transitions of the project (self-contained JSON each). Empty for a new project.</summary>
    public IReadOnlyList<string> CustomTransitions { get; init; } = [];

    /// <summary>
    /// Assets whose media is there but whose cache files (proxy, thumbnail, filmstrip, peaks) are gone. Opening the project
    /// makes them again (SaveService starts <c>AssetCore.RegenerateAsync</c> for them after the project is swapped in).
    /// </summary>
    public IReadOnlyList<Asset> CacheMissingAssets { get; init; } = [];
}

/// <summary>Thrown inside the service for anything that must reach the user as a <see cref="SparkyFileError"/>.</summary>
internal sealed class SparkyFileException(SparkyFileErrorCode code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public SparkyFileError Error { get; } = new(code, message, inner);
}

/// <summary>One step v(N) -> v(N+1), applied to the raw JSON tree BEFORE it is mapped to DTOs, so old files never need old DTOs.</summary>
internal interface ISparkyMigration
{
    int FromVersion { get; }
    void Apply(Newtonsoft.Json.Linq.JObject root);
}

/// <summary>v1 -> v2 only ADDS the optional "effects" of a clip, so a v1 tree is already a valid v2 tree.</summary>
internal sealed class MigrateV1ToV2 : ISparkyMigration
{
    public int FromVersion => 1;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v2 -> v3 only ADDS the optional "curve" of a keyframe (no curve = constant speed), so a v2 tree is already a valid v3 tree.</summary>
internal sealed class MigrateV2ToV3 : ISparkyMigration
{
    public int FromVersion => 2;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v3 -> v4 only ADDS assets of kind "ThreeD" with an optional "shape", so a v3 tree is already a valid v4 tree.</summary>
internal sealed class MigrateV3ToV4 : ISparkyMigration
{
    public int FromVersion => 3;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v4 -> v5 only ADDS the optional "model" block of a "ThreeD" asset (imported glTF), so a v4 tree is already a valid v5 tree.</summary>
internal sealed class MigrateV4ToV5 : ISparkyMigration
{
    public int FromVersion => 4;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v5 -> v6 only ADDS the optional "params" / "curve" of a transition, so a v5 tree is already a valid v6 tree.</summary>
internal sealed class MigrateV5ToV6 : ISparkyMigration
{
    public int FromVersion => 5;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v6 -> v7 only ADDS the optional "trackAssets" list of the file and the Tracking effect of a clip, so a v6 tree is already a valid v7 tree.</summary>
internal sealed class MigrateV6ToV7 : ISparkyMigration
{
    public int FromVersion => 6;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v7 -> v8 only ADDS the optional "x2" / "y2" of a track (a second point), so a v7 tree is already a valid v8 tree.</summary>
internal sealed class MigrateV7ToV8 : ISparkyMigration
{
    public int FromVersion => 7;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v8 -> v9 only ADDS the optional "rotoAssets" list of the file, so a v8 tree is already a valid v9 tree.</summary>
internal sealed class MigrateV8ToV9 : ISparkyMigration
{
    public int FromVersion => 8;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v9 -> v10 only ADDS the optional "assetFolders" list of the file, so a v9 tree is already a valid v10 tree.</summary>
internal sealed class MigrateV9ToV10 : ISparkyMigration
{
    public int FromVersion => 9;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v10 -> v11 only ADDS the optional "customEffects" / "customTransitions" lists of the file, so a v10 tree is already a valid v11 tree.</summary>
internal sealed class MigrateV10ToV11 : ISparkyMigration
{
    public int FromVersion => 10;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v11 -> v12 only ADDS the optional "sharedEffects" of an asset and "sharedTransformId" of a clip, so a v11 tree is already a valid v12 tree.</summary>
internal sealed class MigrateV11ToV12 : ISparkyMigration
{
    public int FromVersion => 11;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v12 -> v13 only ADDS the optional PBR Material asset kind, so a v12 tree is already a valid v13 tree.</summary>
internal sealed class MigrateV12ToV13 : ISparkyMigration
{
    public int FromVersion => 12;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

/// <summary>v13 -> v14 only ADDS Template assets/clips and optional "templateClipId" on clips, so a v13 tree is already a valid v14 tree.</summary>
internal sealed class MigrateV13ToV14 : ISparkyMigration
{
    public int FromVersion => 13;

    public void Apply(Newtonsoft.Json.Linq.JObject root) { }
}

// ------------------------------------------------------------------------------------------
// 6. ALGORITHMS
//
// SAVE (SaveAsync / SaveAsAsync / SaveCopyAsync)
//   1. UI thread: if a save is already running, queue ONE follow-up save (coalesce), don't run two writers.
//   2. UI thread: path = target (picker for SaveAs / first save). Cancelled -> return Cancelled.
//   3. UI thread: file = mapper.Snapshot(...). Remember the History save point NOW (History.MarkSaved for every
//      timeline) so edits made while the file is being written correctly count as unsaved afterwards.
//      Remember the previous marks: if the write fails, restore them / force IsDirty = true.
//   4. Background: serialize (Newtonsoft), write "<path>.tmp", copy the old file to "<path>.bak" (one generation),
//      File.Move(tmp, path, overwrite: true). Any exception -> SparkyFileError(WriteFailed), project stays dirty.
//   5. UI thread: on success set ProjectContext.Path / Name (SaveAs only), delete the autosave sidecar,
//      raise StateChanged + Saved. On failure show an Error notification (NotificationPortal) with the message.
//
// OPEN (OpenAsync)
//   1. ConfirmCanDiscardAsync(). Cancel -> Cancelled.
//   2. Path from picker if null. Remembered in the recent list by RecentProjectsStore (Startup.Blueprint.cs): it hooks ProjectContext.Changed.
//   3. Background: read text -> JObject -> check "format" / "formatVersion" (TooNew / TooOld / NotASparkyFile)
//      -> run migrations from FormatVersion up to CurrentVersion -> deserialize to SparkyFile
//      -> pre-flight counts against Limits (TooLarge before allocating anything)
//      -> mapper.Build(...) (resolves media paths, validates, repairs, collects warnings).
//      Any thrown error here = Failed; nothing in the app has been touched yet.
//   4. UI thread, in this order (one place, so it can be reasoned about):
//        a. Stop playback, cancel a running interaction session, drop the clipboard (it points at the old project).
//           IdGenerators are NOT reset: they only grow, and every loaded id (including Clip.LinkId / GroupId, which
//           come from the clip generator) is passed to IdGenerator<>.Track, so new ids never collide with loaded ones.
//        b. Core.Instance.ReplaceAll(pool assets, failed)     (asset panel rebuilds its cards from Removed + Progress)
//        c. TimelineEditor.Timeline.ReplaceAll(timelines, active)  (clears the static list, sets TimelineContext.ActiveTimeline)
//        d. History.ClearAll(), then History.MarkSaved() for every new timeline
//        e. TimelineContext.RebindTimeline(active, view): the panel rebuilds its views for the new timeline
//           (TimelineViewState.Timeline became settable; Clip/Transition/MarkerSync got Reset())
//        f. ProjectContext.Path / Name set, saved marks taken, StateChanged + Opened raised
//   5. Warnings present -> one Warning notification: "Opened with 3 problems" (+ details in the log, SparkyLogger.Log).
//
// DIRTY TRACKING
//   IsDirty = any timeline History.IsDirty()  ||  _assetsRevision != _savedAssetsRevision  ||  _lastSaveFailed.
//   _assetsRevision increments on Core.Progress (import finished) and Core.Removed. Recomputed and StateChanged
//   raised on History.Changed and on those two events. (Selection / playhead never dirty the project: History
//   already ignores them. Decision for the future: moving the playhead is not a "change".)
//
// AUTOSAVE  (phase 2 - NOT part of this implementation)
//   Debounced like SettingsStore (e.g. 30 s after the last TimelineEditor.OnChange while dirty). Writes the
//   sidecar "<name>.sparky.autosave" (or %AppData%/SparkyEdit/Autosave/ for an unsaved project), never the real
//   file. Same atomic write. Deleted on successful Save / clean close. On Open, HasRecoverableAutosave offers
//   "Restore unsaved changes?". The OnChange comment in ITimelineEditor already names Autosave as a listener.
//
// DEFAULT LOCATION  (Save.Paths.cs: SparkyPaths)
//   Projects live in  <ProjectsRoot>/<Name>/<Name>.sparky.  ProjectsRoot = AppSettings.ProjectsFolder, or
//   Environment.SpecialFolder.MyDocuments/SparkyEdit when empty (Documents may be redirected to OneDrive or another
//   drive and may be localized, so it is never hardcoded).
//   - Save As opens the picker in ProjectsRoot (or in the open project's folder). A file saved DIRECTLY in ProjectsRoot
//     is wrapped in its own folder; a file saved anywhere else stays exactly where the user put it.
//   - The name is sanitized (invalid characters, trailing dots / spaces, Windows reserved names, length). If
//     <Name>/<Name>.sparky already exists the new project becomes "<Name> (2)", "<Name> (3)" ...: never a silent overwrite.
//   - The <Name>/ folder is the project's home: the .sparky, its .bak / .tmp / .autosave sidecars and, optionally, media
//     copied next to it (RelativePath below finds it again after the whole folder is moved).
//   - Cache files are NOT stored here (see CACHE PATHS). The autosave of a never-saved project stays in
//     %AppData%/SparkyEdit/Autosave/.
//   - OneDrive: the final replace is retried a few times on IOException (sync clients briefly lock files), and a
//     failed save in a OneDrive folder says so.
//
// MEDIA PATH RESOLUTION (mapper.Build, per asset, first hit wins)
//   1. Source.AbsolutePath exists            -> use it
//   2. Path.Combine(dirOfSparky, RelativePath) exists -> use it (project + media moved together)
//   3. otherwise                             -> MediaMissing: asset is created with Status Failed ("Offline"),
//                                               clips keep pointing at it, nothing is deleted. A later Relink feature
//                                               (out of scope here) can repair it without touching the clips.
//   Size mismatch on a found file -> MediaChanged warning only.
//
// VALIDATION ON LOAD  (mirrors the engine invariants; the engine itself is bypassed, so we must enforce them)
//   Structural (fail the whole load):  not JSON / wrong magic, version out of range, counts above Limits,
//                                      a timeline with zero tracks AND zero clips AND no id is fine (empty), but
//                                      duplicate timeline ids are not.
//   Repairable (drop / fix + warning): clip Start < 0, Duration <= 0 (zero-length clips are allowed by Add, so only < 0
//                                      is dropped), Speed <= 0 or NaN, Start+Duration > Limits.TimelineMaxFrames,
//                                      TrackIndex >= Limits.TrackCount, unknown AssetId, duplicate ids,
//                                      transition with missing / cross-track clips, overlapping clips on a track.
//   After building: sort each Track.Clips by Start (engine assumes sorted, GetLastClipFrame reads clips[^1]).
//   Do NOT call ClipOperations.Add for loading: it validates, may punch holes, emits StateChange per call and
//   records history. Build the lists directly, then emit one full rebuild (step 4e).
// ------------------------------------------------------------------------------------------

// ------------------------------------------------------------------------------------------
// 7. CHANGES MADE TO EXISTING CODE  (all additive)
//
//   AssetPanel/Core/Core.cs            + Revision, PoolChanged, ReplaceAll(assets, failed); Delete / import bump the revision.
//   TimelinePanel/Core/.../Timeline    + TimelineOperations.ReplaceAll(timelines, active)
//   TimelinePanel/Core/History.cs      + ClearAll()
//   TimelinePanel/Features/*Sync.cs    + Reset() on ClipSync / TransitionSync / MarkerSync
//   Timeline.Canvas.Contract.cs        TimelineViewState.Timeline: init -> set
//   TimelinePanel/Timeline.Context.cs  + RebindTimeline hook, set by TimelinePanelControl.Rebind(...)
//   MainWindow.cs                      Ctrl+N / Ctrl+O / Ctrl+S / Ctrl+Shift+S, title "name* - SparkyEdit", close guard.
//
// CACHE PATHS  (known problem the format has to live with)
//   The cache is made in-process by CacheGenerator. CacheConfig reads %LOCALAPPDATA%/SparkyEdit/config.json
//   ("CacheRoot", changed with CacheConfig.SetPath) and defaults to
//   %LOCALAPPDATA%/SparkyEdit/.SparkyEditCache. The editor has NO second cache setting: SparkyPaths.CacheRoot reads the
//   same file, so both always agree (used by SparkyCacheLoader.DefaultCacheDirectory and the VeldridTimelineRenderer
//   fallback lookup). Proxy / filmstrip / poster / peaks paths stored in a project are still absolute: they are derived
//   data, v1 saves them as-is, and a CacheMissing warning (not an error) tells the user the asset needs re-processing.
//   Next step: store them relative to SparkyPaths.CacheRoot so a project survives a different machine or a moved cache.
// ------------------------------------------------------------------------------------------

// ------------------------------------------------------------------------------------------
// 8. TESTS  (extend TimelinePanel/Core/Dev/Tests, same style as AddClip / MoveClip)
//
//   - Round trip: build a timeline with every clip type, links, groups, transitions, markers, locked track,
//     work area -> Snapshot -> JSON -> Build -> compare with the original on EDIT fields only (ClipData etc.).
//   - Golden file: a checked-in v1 .sparky must always load. Fails the build if a DTO / enum / metadata rename breaks it.
//   - Migration: one fixture per old version, run the chain, load.
//   - Hostile files: truncated, wrong magic, dangling ids, overlapping clips, negative frames, 10x Limits.
//   - Stress: Config.StressClipCount (50 000 clips) save + load timing, and memory (snapshot must not double the heap).
//   - Dirty: edit -> dirty; save -> clean; edit during a slow write -> still dirty afterwards; failed write -> dirty.
// ------------------------------------------------------------------------------------------

// ------------------------------------------------------------------------------------------
// 9. OPEN DECISIONS  (my default is first; each is cheap to change before implementation)
//
//   A. Container: plain JSON now. Later switch to a ZIP (manifest.json + timelines.json + embedded thumbnails) if
//      files get big; the reader can sniff the first bytes ("PK" vs "{"), so old files keep opening.
//   B. Assets: save full metadata (load is instant, no re-processing) vs. only SourcePath and re-probe on load
//      (smaller file, slow open). Chosen: full metadata.
//   C. Unknown fields from a newer build: ignore (chosen) vs. preserve on re-save ([JsonExtensionData]).
//   D. Multiple timelines: the model supports many (Limits.TimelineCount = 256) but the UI has one tab. The format
//      already stores a list, so nothing changes when tabs arrive.
//   E. TransitionAsset has no fields besides Id / Name. Saved as kind "Transition" + name. If transitions gain a
//      type id or parameters, add them to AssetDto (a backward-compatible, optional property).
//   F. Is the playhead part of "dirty"? Chosen: no (matches History: it records edit state only).
// ------------------------------------------------------------------------------------------
