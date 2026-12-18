namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using AssetPlacement = global::SparkyEdit.TimelinePanel.Features.AssetPlacement;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// The active timeline: read it, add clips, cut, delete. Times are seconds, tracks are 0-based (0 = T1 = the bottom track, higher = on top).
/// Adding a clip OVERWRITES whatever is in the way on its track, like dropping a clip in the editor.
/// </summary>
public sealed class TimelineApi
{
    internal TimelineApi() { }

    public string Name => Ui.Run(() => Active().Name);

    /// <summary>Frames per second (nominal: 23.976 reads as 24, 29.97 as 30).</summary>
    public double FrameRate => Ui.Run(ApiUtil.Fps);

    public int Width => Ui.Run(() => Active().Width);
    public int Height => Ui.Run(() => Active().Height);

    /// <summary>Length of the timeline in seconds: the end of the last clip.</summary>
    public double Duration => Ui.Run(() => LastFrame() / ApiUtil.Fps());

    /// <summary>The playhead position in seconds.</summary>
    public double Playhead => Ui.Run(() => Active().PlayheadPosition / ApiUtil.Fps());

    /// <summary>Number of tracks that exist (tracks appear when a clip needs them).</summary>
    public int TrackCount => Ui.Run(() => Active().Tracks.Count);

    /// <summary>Every clip on the timeline, ordered by track then start.</summary>
    public IReadOnlyList<ClipHandle> Clips =>
        Ui.Run(() => TimelineEditor.Clips.GetAll().OrderBy(c => c.TrackIndex).ThenBy(c => c.Start).Select(c => new ClipHandle(c)).ToList());

    /// <summary>The clips that are selected in the editor.</summary>
    public IReadOnlyList<ClipHandle> Selected => Ui.Run(() => TimelineEditor.Clips.GetSelected().Select(c => new ClipHandle(c)).ToList());

    public ClipHandle? Clip(int id) => Ui.Run(() => TimelineEditor.Clips.GetAll().FirstOrDefault(c => c.Id == id) is { } c ? new ClipHandle(c) : null);

    /// <summary>The clips on one track, in time order.</summary>
    public IReadOnlyList<ClipHandle> ClipsOnTrack(int track) =>
        Ui.Run(() => TimelineEditor.Clips.GetAll().Where(c => c.TrackIndex == track).OrderBy(c => c.Start).Select(c => new ClipHandle(c)).ToList());

    /// <summary>The clips that are playing at a moment (in seconds).</summary>
    public IReadOnlyList<ClipHandle> ClipsAt(double time) =>
        Ui.Run(() =>
        {
            int frame = ApiUtil.ToFrames(time);
            return TimelineEditor.Clips.GetAll().Where(c => c.Start <= frame && frame < c.End).OrderBy(c => c.TrackIndex).Select(c => new ClipHandle(c)).ToList();
        });

    public int ToFrames(double seconds) => Ui.Run(() => ApiUtil.ToFrames(seconds));

    public double ToSeconds(int frames) => Ui.Run(() => frames / ApiUtil.Fps());

    /// <summary>Moves the playhead.</summary>
    public void SetPlayhead(double seconds)
    {
        Ui.Run(() => TimelineEditor.Timeline.SetPlayhead(Math.Max(0, ApiUtil.ToFrames(seconds))));
    }

    // ---------------------------------------------------------------- adding

    /// <summary>
    /// Puts an asset on the timeline at <paramref name="start"/> seconds. Returns the main clip (the video, image, ...); a video's audio goes on the track just below it
    /// and is linked: <c>clip.Linked</c>. A video with audio needs track 1 or higher (its audio takes the track under it; track 0 is moved up for you).
    /// <paramref name="duration"/>: how long to play on the timeline (default: the whole media; stills and 3D default to 5 s).
    /// <paramref name="sourceStart"/>: where in the media to start playing, in seconds.
    /// </summary>
    public ClipHandle AddClip(AssetHandle asset, int track, double start, double? duration = null, double sourceStart = 0)
    {
        if (asset == null)
            throw new ArgumentNullException(nameof(asset), "No asset. Get one from Sparky.Assets.Import(...) or Sparky.Assets.Find(...).");

        return Ui.Run(() =>
        {
            Asset a = asset.Asset;
            if (a is EditedClipAsset)
                throw new InvalidOperationException($"'{a.Name}' is an edited clip: it brings back several clips with their own cuts, speeds and effects, so it cannot be placed with AddClip. Drag it from the Assets panel instead.");
            int startFrame = ApiUtil.ToFrames(start);
            if (startFrame < 0)
                throw new ArgumentOutOfRangeException(nameof(start), "A clip cannot start before 0 seconds.");
            int srcIn = ApiUtil.ToFrames(sourceStart);
            if (srcIn < 0)
                throw new ArgumentOutOfRangeException(nameof(sourceStart), "sourceStart cannot be negative.");
            int? wanted = duration.HasValue ? ApiUtil.ToFrames(duration.Value) : null;
            if (wanted is <= 0)
                throw new ArgumentOutOfRangeException(nameof(duration), "duration must be greater than 0.");

            List<AssetPlacement.PlannedClip> plan = AssetPlacement.Plan([a], startFrame, Math.Max(0, track), out _);
            if (plan.Count == 0)
                throw new InvalidOperationException($"'{a.Name}' cannot be put on the timeline (it has no duration, it is still being imported, or it is a sequence that would contain itself).");

            var linkIds = new Dictionary<int, int>();
            var clips = new List<TlClip>();
            foreach (AssetPlacement.PlannedClip p in plan)
            {
                bool timed = p.Type is ClipType.Video or ClipType.Audio;
                int inFrames = timed ? srcIn : 0;
                int frames = timed ? p.Frames - inFrames : p.Frames;
                if (frames <= 0)
                    throw new ArgumentOutOfRangeException(nameof(sourceStart), $"sourceStart {sourceStart:0.###}s is past the end of '{a.Name}'.");
                if (wanted is int w)
                    frames = timed ? Math.Min(frames, w) : w;

                int? linkId = null;
                if (p.Group >= 0)
                {
                    if (!linkIds.TryGetValue(p.Group, out int id))
                        linkIds[p.Group] = id = TlClip.GenerateNextId();
                    linkId = id;
                }

                clips.Add(new TlClip
                {
                    TrackIndex = p.Track,
                    Type = p.Type,
                    Start = p.Start,
                    Duration = frames,
                    SourceIn = inFrames,
                    Asset = p.Asset,
                    LinkId = linkId,
                    Effects = p.Asset is TextAsset styled ? TextStyling.Seed(styled, null)
                        : p.Type == ClipType.Particles && p.Asset is ImageAsset emitter ? ParticleStyling.SeedNew(emitter)
                        : p.Type == ClipType.Custom && p.Asset is CustomAsset world ? CustomWorldStyling.SeedNew(world)
                        : null,
                });
            }

            TimelineEditor.Clips.Add(clips);
            return new ClipHandle(clips[0]);
        });
    }

    /// <summary>
    /// Adds a new text. <paramref name="track"/> -1 = on top of everything. Optional look: <paramref name="size"/> in px (default 96), <paramref name="color"/> "#RRGGBB",
    /// <paramref name="bold"/>, <paramref name="align"/> "Left" / "Center" / "Right", <paramref name="font"/> a font family name (see Sparky.Catalog()),
    /// <paramref name="outlineWidth"/> in px, <paramref name="outlineColor"/> "#RRGGBB", <paramref name="shadow"/>.
    /// The text sits in the middle of the picture; move it with SetPosition.
    /// </summary>
    public ClipHandle AddText(
        string text,
        double start,
        double duration = 5,
        int track = -1,
        double? size = null,
        string? color = null,
        bool? bold = null,
        string? align = null,
        string? font = null,
        double? outlineWidth = null,
        string? outlineColor = null,
        bool? shadow = null
    )
    {
        return Ui.Run(() =>
        {
            var asset = new TextAsset { Name = UniqueName("Text", AssetCore.Instance.GetProjectItems().Texts.Select(t => t.Name)), Text = text ?? string.Empty };
            if (size.HasValue)
                asset.FontSize = size.Value;
            if (color != null)
                asset.Color = ApiUtil.HexToArgb(color);
            if (bold.HasValue)
                asset.Bold = bold.Value;
            if (align != null)
            {
                if (!Enum.TryParse(align, true, out TextAlign parsed))
                    throw new ArgumentException($"align must be Left, Center or Right, not '{align}'.");
                asset.Align = parsed;
            }
            if (font != null)
                asset.FontFamily = font;
            if (outlineWidth.HasValue)
                asset.OutlineWidth = outlineWidth.Value;
            if (outlineColor != null)
                asset.OutlineColor = ApiUtil.HexToArgb(outlineColor);
            if (shadow.HasValue)
                asset.Shadow = shadow.Value;

            AssetCore.Instance.Add(asset);
            return PlaceNew(asset, ClipType.Text, track, start, duration, TextStyling.Seed(asset, null));
        });
    }

    /// <summary>Adds a built-in 3D object: "Cube", "Sphere", "Sun", "Light", "Camera" or "Sky" (sky and weather: tune it with <c>clip.Effect("sky")</c>).</summary>
    public ClipHandle AddShape(string shape, double start, double duration = 5, int track = -1)
    {
        return Ui.Run(() =>
        {
            if (!Enum.TryParse(shape, true, out PrimitiveShape parsed) || !Enum.IsDefined(parsed))
                throw new ArgumentException($"shape must be one of: {string.Join(", ", Enum.GetNames<PrimitiveShape>())}.");

            string baseName = parsed.ToString();
            var asset = new PrimitiveAsset
            {
                Name = UniqueName(baseName, AssetCore.Instance.GetProjectItems().Primitives.Select(p => p.Name)),
                Shape = parsed,
            };
            AssetCore.Instance.Add(asset);
            return PlaceNew(asset, ClipType.ThreeD, track, start, duration, null);
        });
    }

    /// <summary>
    /// Adds a particle emitter (smoke, fire, sparks ...) as a clip, the same as dragging a preset from the Particles panel. <paramref name="preset"/> is a preset id or name
    /// (see the PARTICLE PRESETS list in Sparky.Catalog()). The clip is a Particles clip; tune it afterwards with <c>clip.Effect("particles")</c> (position, size, rate, colours ...).
    /// Each call makes an emitter of its own with its own random seed. <paramref name="track"/> -1 = on top of everything.
    /// </summary>
    public ClipHandle AddParticle(string preset, double start, double duration = 5, int track = -1)
    {
        if (string.IsNullOrWhiteSpace(preset))
            throw new ArgumentException("Give a particle preset id or name.", nameof(preset));
        ParticlePreset? found = ParticleLibrary.Find(preset);
        if (found == null)
            throw new ArgumentException($"There is no particle preset '{preset}'. Known presets: {string.Join(", ", ParticleLibrary.All.Select(p => p.Id))}.", nameof(preset));
        if (duration <= 0)
            throw new ArgumentOutOfRangeException(nameof(duration), "duration must be greater than 0.");

        string path = Ui.Run(() =>
        {
            // the emitter is an image asset whose file is a white carrier picture; each one needs a file of its own because the asset pool does not take a file twice
            var images = AssetCore.Instance.GetProjectItems().Images;
            int n = 1;
            while (true)
            {
                string fileName = n == 1 ? "Particles.png" : $"Particles {n}.png";
                string candidate = System.IO.Path.Combine(QuadCarrier.Folder, fileName);
                if (!images.Any(i => string.Equals(i.SourcePath, candidate, StringComparison.OrdinalIgnoreCase)))
                    return QuadCarrier.Ensure(fileName);
                n++;
            }
        });

        AssetsResult result = Ui.Await(() => AssetCore.Instance.LoadMediaAsync([path]));

        return Ui.Run(() =>
        {
            ImageAsset? asset = result.Images.FirstOrDefault()
                ?? AssetCore.Instance.GetProjectItems().Images.FirstOrDefault(i => string.Equals(i.SourcePath, path, StringComparison.OrdinalIgnoreCase));
            if (asset == null)
                throw new InvalidOperationException("The particle emitter could not be added to the assets.");

            asset.ParticleJson = found.Settings.ToJson();
            asset.Name = UniqueName(found.Name, AssetCore.Instance.GetProjectItems().Images.Where(i => !ReferenceEquals(i, asset)).Select(i => i.Name));
            AssetCore.Instance.NotifyRenamed(asset);
            AssetCore.Instance.NotifyParticlesChanged(asset);

            int placeTrack = track;
            if (placeTrack < 0)
            {
                int top = 0;
                foreach (TlClip c in TimelineEditor.Clips.GetAll())
                    top = Math.Max(top, c.TrackIndex + 1);
                placeTrack = Math.Min(Math.Max(1, top), global::SparkyEdit.TimelinePanel.Core.Limits.TrackCount - 1);
            }
            return AddClip(new AssetHandle(asset), placeTrack, start, duration);
        });
    }

    /// <summary>
    /// Adds an adjustment layer clip. Effects put on it (clip.AddEffect(...)) apply to everything on LOWER tracks (and the whole 3D scene); the clip's opacity is the master strength.
    /// Put it on a track above what it should affect. <paramref name="track"/> -1 = on top of everything.
    /// </summary>
    public ClipHandle AddAdjustment(double start, double duration, int track = -1)
    {
        return Ui.Run(() =>
        {
            var asset = new AdjustmentAsset { Name = UniqueName("Adjustment Layer", AssetCore.Instance.GetProjectItems().Adjustments.Select(a => a.Name)) };
            AssetCore.Instance.Add(asset);
            return PlaceNew(asset, ClipType.Adjustment, track, start, duration, null);
        });
    }

    /// <summary>
    /// Nests clips into ONE sequence clip (like Nest in the editor): they become a sequence you can move, scale, fade and put effects on as a single clip.
    /// Linked audio goes along. Returns the new sequence clip. Get the other clips again from Sparky.Timeline.Clips afterwards.
    /// </summary>
    public ClipHandle Nest(IEnumerable<ClipHandle> clips)
    {
        return Ui.Run(() =>
        {
            var all = new List<TlClip>();
            foreach (ClipHandle handle in clips)
            {
                handle.Alive();
                foreach (TlClip c in handle.Group(true))
                {
                    if (!all.Contains(c))
                        all.Add(c);
                }
            }
            if (all.Count == 0)
                throw new ArgumentException("Give at least one clip to nest.", nameof(clips));
            return new ClipHandle(TimelineEditor.Clips.Nest(all));
        });
    }

    /// <summary>Opens a sequence clip back into the clips it contains (the opposite of Nest). Returns the clips that were created.</summary>
    public IReadOnlyList<ClipHandle> UnNest(ClipHandle sequenceClip)
    {
        return Ui.Run(() =>
        {
            sequenceClip.Alive();
            if (sequenceClip.Clip.Type != ClipType.Sequence)
                throw new InvalidOperationException($"Clip #{sequenceClip.Id} is a {sequenceClip.Type} clip, not a Sequence clip.");
            return (IReadOnlyList<ClipHandle>)TimelineEditor.Clips.UnNest([sequenceClip.Clip]).Select(c => new ClipHandle(c)).ToList();
        });
    }

    // ---------------------------------------------------------------- bulk editing

    /// <summary>Deletes clips (each one together with its linked clips). <paramref name="ripple"/>: the clips behind close the gap.</summary>
    public void Delete(IEnumerable<ClipHandle> clips, bool ripple = false)
    {
        Ui.Run(() =>
        {
            var all = new List<TlClip>();
            foreach (ClipHandle handle in clips)
            {
                handle.Alive();
                foreach (TlClip c in handle.Group(true))
                {
                    if (!all.Contains(c))
                        all.Add(c);
                }
            }
            if (all.Count > 0)
                TimelineEditor.Clips.Delete(all, ripple);
        });
    }

    /// <summary>Closes every gap on a track: its clips slide left until none has empty space in front of it.</summary>
    public void CloseGaps(int track)
    {
        Ui.Run(() =>
        {
            TlTimeline timeline = Active();
            if (track < 0 || track >= timeline.Tracks.Count)
                throw new ArgumentOutOfRangeException(nameof(track), $"There is no track {track}. Tracks 0 to {timeline.Tracks.Count - 1} exist.");
            TimelineEditor.Gaps.Close([timeline.Tracks[track]]);
        });
    }

    // ---------------------------------------------------------------- internals

    internal static TlTimeline Active() => TimelineEditor.Timeline.GetActive();

    private static int LastFrame()
    {
        int end = 0;
        foreach (TlClip c in TimelineEditor.Clips.GetAll())
            end = Math.Max(end, c.End);
        return end;
    }

    private static ClipHandle PlaceNew(Asset asset, ClipType type, int track, double start, double duration, ClipEffects? effects)
    {
        int startFrame = ApiUtil.ToFrames(start);
        int frames = ApiUtil.ToFrames(duration);
        if (startFrame < 0)
            throw new ArgumentOutOfRangeException(nameof(start), "A clip cannot start before 0 seconds.");
        if (frames <= 0)
            throw new ArgumentOutOfRangeException(nameof(duration), "duration must be greater than 0.");

        if (track < 0)
        {
            int top = 0;
            foreach (TlClip c in TimelineEditor.Clips.GetAll())
                top = Math.Max(top, c.TrackIndex + 1);
            track = Math.Min(Math.Max(1, top), global::SparkyEdit.TimelinePanel.Core.Limits.TrackCount - 1);
        }

        var clip = new TlClip
        {
            TrackIndex = track,
            Type = type,
            Start = startFrame,
            Duration = frames,
            Asset = asset,
            Effects = effects,
        };
        TimelineEditor.Clips.Add([clip]);
        return new ClipHandle(clip);
    }

    private static string UniqueName(string baseName, IEnumerable<string> used)
    {
        var set = new HashSet<string>(used, StringComparer.OrdinalIgnoreCase);
        string name = baseName;
        for (int i = 2; set.Contains(name); i++)
            name = $"{baseName} {i}";
        return name;
    }
}
