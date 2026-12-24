namespace SparkyEdit.AssetPanel;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;

public enum AssetStatus
{
    Queued,
    Processing,
    Ready,
    Failed,
}

public enum AssetType
{
    Folder,
    Video,
    Audio,
    Image,
    Text,
    AdjustmentLayer,
    Sequence,
    Vector,
    ThreeD,
    Transition,

    /// <summary>A saved point track (see <see cref="TrackItemAsset"/>). Added last: the type is a sort key and is never saved.</summary>
    Track,

    /// <summary>A saved roto effect (see <see cref="RotoItemAsset"/>). Added last: the type is a sort key and is never saved.</summary>
    Roto,

    /// <summary>The saved SRT of a transcribed audio clip (see <see cref="CaptionItemAsset"/>). Added last: the type is a sort key and is never saved.</summary>
    Caption,

    /// <summary>A project played like a video (see <see cref="ProjectAsset"/>). Added last.</summary>
    Project,

    /// <summary>The clip(s) of a timeline saved with their edits (see <see cref="EditedClipAsset"/>). Added last.</summary>
    EditedClip,

    /// <summary>The depth of one video / image source (see <see cref="DepthItemAsset"/>). Added last: the type is a sort key and is never saved.</summary>
    Depth,

    /// <summary>A live custom clip backed by a .spcustom manifest (see <see cref="CustomAsset"/>). Added last.</summary>
    Custom,

    /// <summary>One movement shared by the clips that have it (see <see cref="SharedTransformAsset"/>). Added last.</summary>
    SharedTransform,

    /// <summary>A reusable PBR surface material for 3D objects, models, and 3D text (see <see cref="MaterialAsset"/>). Added last.</summary>
    Material,

    /// <summary>A non-rendering template clip whose effects other clips can inherit live (see <see cref="TemplateAsset"/>). Added last.</summary>
    Template,
}

public enum ProcessingStage
{
    Queued,
    VideoProxy,
    AudioConform,
    AudioPeaks,
    ImageProxy,
    Filmstrip,
    Poster,
    Completed,
    Failed,
    Model,
}

public record AssetProgressUpdate(
    Asset Asset,
    AssetStatus Status,
    ProcessingStage CurrentStage,
    double Progress,
    int? TrackIndex = null,
    string? ErrorMessage = null,
    // The file was read: its length and audio tracks are known, so the asset can already be placed on the timeline (it plays from the
    // ORIGINAL file until the cache - proxy, conformed audio, filmstrip - is made). Only meaningful while Status is Processing.
    bool Usable = false

);
public record AssetsProgressUpdate(
    IReadOnlyList<AssetProgressUpdate> AssetProgressUpdates,
    double Progress,
    bool Finished,
    string? ErrorMessage = null
);

public abstract class Asset
{
    public static int GenerateNextId() => IdGenerator<Asset>.Next();

    private int? _id;

    public int Id
    {
        get => _id ??= IdGenerator<Asset>.Next();
        init
        {
            _id = value;
            IdGenerator<Asset>.Track(value);
        }
    }

    public abstract AssetType Type { get; }
    public string Name { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public ImageMetadata? ThumbnailMetadata { get; set; }
}

public class VideoAsset : Asset
{
    public override AssetType Type => AssetType.Video;

    public VideoMetadata Metadata { get; set; } = null!;
    public VideoMetadata? VideoProxyMetadata { get; set; }
    public IReadOnlyList<AudioAsset> AudioProjectItems { get; set; } = [];
    public FilmstripInfo? FilmstripInfo { get; set; }
}

public class AudioAsset : Asset
{
    public override AssetType Type => AssetType.Audio;

    public AudioMetadata Metadata { get; set; } = null!;
    public AudioMetadata? ProxyMetadata { get; set; }
    public string? PeaksPath { get; set; }

    /// <summary>True when this audio asset is a Vocals or Noise stem produced by the Vocal Isolator and should be ignored as a Vocal Isolator input.</summary>
    public bool IgnoreInVocalIsolator { get; set; }
}

public class ImageAsset : Asset
{
    public override AssetType Type => AssetType.Image;

    public ImageMetadata Metadata { get; set; } = null!;
    public ImageMetadata? ProxyMetadata { get; set; }

    /// <summary>
    /// Set = this is a particle emitter (smoke, cloud, gas, steam ...), not a picture: the settings as JSON (see <c>ParticleSettings</c>). Its file is only a white carrier like a Quad's (see <see cref="QuadCarrier"/>);
    /// the picture is drawn per frame from these settings. Saved with the project. Change it through <c>AssetCore.NotifyParticlesChanged</c>.
    /// </summary>
    public string? ParticleJson { get; set; }
}

/// <summary>
/// A sequence in the asset panel: a timeline that can be placed as a clip inside another timeline (a nested sequence).
/// Every clip that plays this asset shares the SAME timeline, so a change to the sequence shows in all of them (copy / paste
/// and duplicate keep sharing it). "Make Unique" gives a clip its own copy.
/// </summary>
public class SequenceAsset : Asset
{
    public override AssetType Type => AssetType.Sequence;

    /// <summary>The sequence itself. Never null once the project is built (a sequence whose timeline is lost gets an empty one).</summary>
    public Timeline Timeline { get; set; } = new();

    /// <summary>Length of the sequence in frames: the end of its last clip.</summary>
    public int DurationFrames
    {
        get
        {
            int end = 0;
            foreach (Clip clip in Timeline.Clips)
                end = Math.Max(end, clip.End);
            return end;
        }
    }

    /// <summary>Length of the sequence as time (for the Duration column).</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds(DurationFrames / Math.Max(1.0, Timeline.FrameRate.ToFps()));

    /// <summary>True when <paramref name="timeline"/> is this sequence or sits inside it (directly or through other sequences). Used to stop a sequence from being placed into itself.</summary>
    public bool Contains(Timeline timeline)
    {
        return Contains(timeline, []);
    }

    private bool Contains(Timeline timeline, HashSet<SequenceAsset> visited)
    {
        if (ReferenceEquals(Timeline, timeline))
            return true;
        if (!visited.Add(this))
            return false;

        foreach (Clip clip in Timeline.Clips)
        {
            if (clip.Asset is SequenceAsset inner && inner.Contains(timeline, visited))
                return true;
        }
        return false;
    }
}

/// <summary>
/// A project in the asset panel that is played like a video: its timeline is an isolated world (own camera, sky, lights, resolution and frame rate) that is rendered to a flat
/// picture, and the clip that plays it shows that picture. A sequence's clips are flattened into the outer scene; nothing of a project is: nothing inside leaks out and nothing outside
/// reaches in. The asset itself is a <see cref="SequenceAsset"/> (a named timeline in the asset panel: it opens in a tab, renames, duplicates and shows its waveform like one); what
/// makes it a project is the clip that plays it (<see cref="ClipType.Project"/>, resolved and drawn by ProjectPlan / ProjectTextureCache) and its own type name below.
/// <see cref="LinkedFile"/> null = the timeline is stored in this project file; set = it comes from that other project file (read again when the project file is opened, or on "Reload Linked Project").
/// </summary>
public class ProjectAsset : SequenceAsset
{
    public override AssetType Type => AssetType.Project;

    /// <summary>Path of the other project file this one plays (a linked project), or null when the timeline is embedded in this file.</summary>
    public string? LinkedFile { get; set; }

    /// <summary>When the linked file was last written (UTC ticks) at the time it was read: a newer file on disk means the project is out of date and is read again.</summary>
    public long LinkedStamp { get; set; }
}

/// <summary>
/// An EDITED CLIP in the asset panel ("Save to Assets" on the timeline): the clip (or the few linked / selected clips) exactly as it is edited now - cut, speed, direction,
/// effects, transitions, links, groups, colour - kept as a snapshot. It is NOT played like a sequence: placing it puts the real clips back on the timeline (on the tracks
/// they were on, relative to each other), each one an ordinary clip of its media that can be edited on its own. The snapshot is stored as a timeline (like a
/// <see cref="SequenceAsset"/>, which it is derived from so that it is saved, renamed, duplicated and opened in a tab the same way), but no clip ever plays it as a sequence:
/// see <c>AssetPlacement.Plan</c>. Its tracks are counted from the lowest clip: track 0 of the snapshot is the lowest track the saved clips were on.
/// </summary>
public class EditedClipAsset : SequenceAsset
{
    public override AssetType Type => AssetType.EditedClip;

    /// <summary>How many tracks the snapshot needs: the highest track a clip is on, plus one (0 when it holds no clip).</summary>
    public int TrackLevels
    {
        get
        {
            int levels = 0;
            foreach (Clip clip in Timeline.Clips)
                levels = Math.Max(levels, clip.Track.Index + 1);
            return levels;
        }
    }

    /// <summary>
    /// True when it is placed like a video (on a video lane with the sound on the tracks right under it): it holds something that is not audio, or sits on more than one track.
    /// A single audio clip is placed like an audio file instead.
    /// </summary>
    public bool NeedsVideoLane => TrackLevels > 1 || Timeline.Clips.Any(static c => c.Type != ClipType.Audio);
}

/// <summary>The built-in 3D objects the asset panel can add without importing a file. Names are part of the project file: never rename a member.</summary>
public enum PrimitiveShape
{
    Cube,
    Sphere,

    /// <summary>A light source, not an object: parallel rays like the sun. The clip's Rotation aims it, Opacity is its strength. Nothing is drawn for it.</summary>
    Sun,

    /// <summary>A light source, not an object: a bulb. The clip's Position places it, Scale is its reach, Opacity is its strength. Nothing is drawn for it.</summary>
    Light,

    /// <summary>
    /// The camera that looks at the 3D scene, not an object: nothing is drawn for it. The clip's Position (an offset from the default camera) and Rotation place and aim it,
    /// the Camera effect's Field of View is its lens; all of them can be keyframed. Several camera clips may overlap in time: the one on the highest track wins.
    /// </summary>
    Camera,

    /// <summary>
    /// The sky and the weather, not an object: a procedural sky (time of day, sun, moon, stars, clouds) drawn behind everything, fog, rain and snow over the 3D scene, and the light the sky throws on it
    /// (unless a Sun clip is on the timeline). The clip's length is how long the weather lasts; its Sky effect is keyframable. Two Sky clips on the timeline: the one on the highest track wins.
    /// </summary>
    Sky,
}

public static class PrimitiveShapeInfo
{
    /// <summary>true for <see cref="PrimitiveShape.Sun"/> and <see cref="PrimitiveShape.Light"/>: they light the scene instead of being drawn.</summary>
    public static bool IsLight(this PrimitiveShape shape) => shape is PrimitiveShape.Sun or PrimitiveShape.Light;

    /// <summary>true for <see cref="PrimitiveShape.Camera"/>: it frames the scene instead of being drawn.</summary>
    public static bool IsCamera(this PrimitiveShape shape) => shape == PrimitiveShape.Camera;

    /// <summary>true for <see cref="PrimitiveShape.Sky"/>: it paints the backdrop and the weather instead of being an object.</summary>
    public static bool IsSky(this PrimitiveShape shape) => shape == PrimitiveShape.Sky;
}

/// <summary>
/// A built-in 3D object (cube or sphere), a light source (sun, light) or the camera, in the asset panel. Nothing to import or process, so it is ready the moment it is added (like a
/// <see cref="SequenceAsset"/>). It plays as a <see cref="ClipType.ThreeD"/> clip, drawn by <c>PrimitiveRasterizer</c>; the clip's Transform moves it.
/// </summary>
public class PrimitiveAsset : Asset
{
    public override AssetType Type => AssetType.ThreeD;

    public PrimitiveShape Shape { get; init; } = PrimitiveShape.Cube;
}

/// <summary>LEGACY: the three looks that were once built into the code (they are files in Transitions\Basic now). Only kept so projects saved before transition files still load: a project without a saved transition id means the file whose id is the lower case name of its member. Never rename or remove a member.</summary>
public enum TransitionKind
{
    /// <summary>The incoming picture fades in over the outgoing one.</summary>
    CrossDissolve,

    /// <summary>The incoming picture pushes the outgoing one off the canvas, from right to left.</summary>
    Slide,

    /// <summary>The incoming picture grows into place while it fades in; the outgoing one drifts towards the viewer.</summary>
    Zoom,
}

/// <summary>
/// A transition in the project: what a <see cref="SparkyEdit.TimelinePanel.Core.Transition"/> on the timeline plays. It is made when a transition is first
/// applied (see <c>TransitionLibrary.AssetFor</c>), so it is never in the asset panel's pool. It only decides WHICH look is used; the length belongs to the
/// timeline transition. Transitions only play on 2D clips (see <c>TransitionOperations.CanTransition</c>).
/// </summary>
public class TransitionAsset : Asset
{
    public override AssetType Type => AssetType.Transition;

    /// <summary>LEGACY, only read when <see cref="DefinitionId"/> is null (projects from before transition files). Saved with the project; no value reads as <see cref="TransitionKind.CrossDissolve"/>.</summary>
    public TransitionKind Kind { get; init; } = TransitionKind.CrossDissolve;

    /// <summary>
    /// Which transition of the <c>TransitionLibrary</c> (which .sptrans file) this is. Null = the transition named by the legacy <see cref="Kind"/>
    /// (every project from before transition files). Saved with the project.
    /// </summary>
    public string? DefinitionId { get; init; }

    /// <summary>
    /// A TEXT transition: the id of the preset of the Text Effects panel (<c>TextEffectLibrary</c>) that plays on the edge of a text clip. Null = a picture or audio transition (see <see cref="DefinitionId"/>).
    /// Such a transition is a normal Head / Tail transition of the timeline, only its look is a letter / text animation instead of a shader. Saved with the project.
    /// </summary>
    public string? TextPresetId { get; init; }
}
