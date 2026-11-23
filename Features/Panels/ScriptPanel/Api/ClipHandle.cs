namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.Tracking;
using System;
using System.Collections.Generic;
using System.Linq;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// One clip on the timeline. Reading a property gives the value from when the handle was made or last changed by one of its own methods;
/// after an edit that moves or replaces OTHER clips (ripple, split, delete, insert) get the clips again from <c>Sparky.Timeline.Clips</c>.
/// Times are seconds. Methods return the clip itself so calls can be chained.
/// A video clip and its audio are "linked": by default move / trim / split / delete / speed / enable act on both (pass <c>withLinked: false</c> to touch only this one).
/// </summary>
public sealed class ClipHandle
{
    private int _track;
    private string _type = string.Empty;
    private string _name = string.Empty;
    private int _startFrame;
    private int _durationFrames;
    private double _speed = 1.0;
    private bool _reversed;
    private bool _enabled = true;
    private int? _linkId;
    private int? _assetId;
    private int _sourceInFrames;
    private string? _text;
    private IReadOnlyList<string> _effects = [];
    private double _fps = 30.0;

    internal ClipHandle(TlClip clip)
    {
        Clip = clip;
        Id = clip.Id;
        Snap();
    }

    internal TlClip Clip { get; }

    /// <summary>Unique id of the clip. Stays the same while the clip lives.</summary>
    public int Id { get; }

    /// <summary>0-based track index (0 = T1, the bottom track). Higher tracks draw on top of lower ones.</summary>
    public int Track => _track;

    /// <summary>"Video", "Audio", "Image", "Text", "ThreeD", "Adjustment", "Sequence" or "Vector".</summary>
    public string Type => _type;

    /// <summary>Name of the asset the clip plays (file name, text name, shape name).</summary>
    public string Name => _name;

    public int? AssetId => _assetId;

    /// <summary>Start on the timeline, in seconds.</summary>
    public double Start => _startFrame / _fps;

    /// <summary>End on the timeline, in seconds (the first moment after the clip).</summary>
    public double End => (_startFrame + _durationFrames) / _fps;

    /// <summary>Length on the timeline, in seconds.</summary>
    public double Duration => _durationFrames / _fps;

    public int StartFrame => _startFrame;
    public int EndFrame => _startFrame + _durationFrames;
    public int DurationFrames => _durationFrames;

    /// <summary>Where in the source file the clip starts playing, in seconds.</summary>
    public double SourceStart => _sourceInFrames / _fps;

    public double Speed => _speed;
    public bool Reversed => _reversed;
    public bool Enabled => _enabled;

    /// <summary>Clips that share a LinkId move together (a video and its audio). Null = not linked.</summary>
    public int? LinkId => _linkId;

    /// <summary>The text of a Text clip; null for other clips.</summary>
    public string? Text => _text;

    /// <summary>Names of the effects that have non-default state on this clip (e.g. "Transform", "Blur").</summary>
    public IReadOnlyList<string> Effects => _effects;

    /// <summary>Posable bone names of a rigged 3D model clip (empty for other clips), in bone index order (0..Count-1).</summary>
    public IReadOnlyList<string> Bones => Ui.Run<IReadOnlyList<string>>(() =>
    {
        Alive();
        var sk = EffectHandle.EnsureSkeleton(Clip);
        return sk == null ? [] : sk.Names.Take(sk.PosableCount).ToList();
    });

    /// <summary>The other clips linked to this one (for a video: its audio clips).</summary>
    public IReadOnlyList<ClipHandle> Linked => Ui.Run(() => LinkedClips().Select(c => new ClipHandle(c)).ToList());

    public override string ToString() => $"Clip #{Id} {Type} \"{Name}\" track {Track} {Start:0.###}s-{End:0.###}s";

    // ---------------------------------------------------------------- editing

    /// <summary>Moves the clip so it starts at <paramref name="start"/> seconds, optionally onto another track. Overwrites clips in the way.</summary>
    public ClipHandle MoveTo(double start, int? track = null, bool withLinked = true)
    {
        Ui.Run(() =>
        {
            Alive();
            int frameDelta = ApiUtil.ToFrames(start) - Clip.Start;
            int trackDelta = track.HasValue ? track.Value - Clip.TrackIndex : 0;
            TimelineEditor.Clips.Move(Group(withLinked), trackDelta, frameDelta);
            Snap();
        });
        return this;
    }

    /// <summary>Moves the clip by a number of seconds (negative = earlier) and optionally some tracks up (positive) or down.</summary>
    public ClipHandle Move(double seconds, int tracks = 0, bool withLinked = true)
    {
        Ui.Run(() =>
        {
            Alive();
            TimelineEditor.Clips.Move(Group(withLinked), tracks, ApiUtil.ToFrames(seconds));
            Snap();
        });
        return this;
    }

    /// <summary>Cuts <paramref name="seconds"/> off the start of the clip: the clip starts later, the picture/sound at its new start is what was <paramref name="seconds"/> into it. Negative = reveal more of the source. Nothing else moves unless <paramref name="ripple"/>.</summary>
    public ClipHandle TrimStart(double seconds, bool ripple = false, bool withLinked = true)
    {
        Ui.Run(() =>
        {
            Alive();
            TimelineEditor.Clips.Resize(Group(withLinked), ClipEdge.Head, ApiUtil.ToFrames(seconds), ripple);
            Snap();
        });
        return this;
    }

    /// <summary>Cuts <paramref name="seconds"/> off the end of the clip (negative = reveal more of the source).</summary>
    public ClipHandle TrimEnd(double seconds, bool ripple = false, bool withLinked = true)
    {
        Ui.Run(() =>
        {
            Alive();
            TimelineEditor.Clips.Resize(Group(withLinked), ClipEdge.Tail, -ApiUtil.ToFrames(seconds), ripple);
            Snap();
        });
        return this;
    }

    /// <summary>Makes the clip exactly <paramref name="seconds"/> long by moving its end (the start stays).</summary>
    public ClipHandle SetLength(double seconds, bool ripple = false, bool withLinked = true)
    {
        if (seconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Length must be greater than 0.");
        return TrimEnd(Duration - seconds, ripple, withLinked);
    }

    /// <summary>
    /// Cuts the clip in two at <paramref name="at"/> (TIMELINE seconds, must be inside the clip). This clip keeps the left part; the right part is returned.
    /// Linked clips are cut at the same time (the returned clip is the right part of THIS clip).
    /// </summary>
    public ClipHandle Split(double at, bool withLinked = true)
    {
        return Ui.Run(() =>
        {
            Alive();
            int frame = ApiUtil.ToFrames(at);
            if (frame <= Clip.Start || frame >= Clip.End)
                throw new ArgumentOutOfRangeException(nameof(at), $"Cannot split clip #{Id} at {at:0.###}s: it runs from {Start:0.###}s to {End:0.###}s. Give a time strictly inside the clip.");

            var before = new HashSet<int>(TimelineEditor.Clips.GetAll().Select(c => c.Id));
            var splits = Group(withLinked).Select(c => new SplitClip(c, frame)).ToList();
            TimelineEditor.Clips.Split(splits);

            TlClip? right = TimelineEditor.Clips.GetAll().FirstOrDefault(c => !before.Contains(c.Id) && c.TrackIndex == Clip.TrackIndex && c.Start == frame);
            Snap();
            return right != null
                ? new ClipHandle(right)
                : throw new InvalidOperationException($"Splitting clip #{Id} did not produce a second part.");
        });
    }

    /// <summary>Removes the clip. <paramref name="ripple"/>: everything after it closes the gap.</summary>
    public void Delete(bool ripple = false, bool withLinked = true)
    {
        Ui.Run(() =>
        {
            Alive();
            TimelineEditor.Clips.Delete(Group(withLinked), ripple);
        });
    }

    /// <summary>Plays the clip at <paramref name="speed"/> times normal speed (2 = twice as fast, 0.5 = half). The clip's length on the timeline changes to match, and everything behind it ripples. Video and audio only.</summary>
    public ClipHandle SetSpeed(double speed, bool reverse = false, bool withLinked = true)
    {
        if (speed <= 0 || !double.IsFinite(speed))
            throw new ArgumentOutOfRangeException(nameof(speed), "Speed must be greater than 0. Use reverse: true to play backwards.");
        Ui.Run(() =>
        {
            Alive();
            List<TlClip> group = Group(withLinked);
            if (group.Any(c => c.Type is not (ClipType.Video or ClipType.Audio)))
                throw new InvalidOperationException("Speed only works on Video and Audio clips.");

            // Same source span, new length: the editor's length command changes the speed to fill it and ripples what is behind
            using var scope = ChangeTracker.Track(label: "Clip Speed");
            foreach (TlClip c in group)
            {
                if (c.IsReversed != reverse)
                    c.IsReversed = reverse;
            }
            int newLength = Math.Max(1, (int)Math.Round(Clip.SourceDuration / speed));
            if (newLength != Clip.Duration)
                TimelineEditor.Clips.SetLengthAndGap(group, newLength, null);
            Snap();
        });
        return this;
    }

    /// <summary>Turns the clip on or off (an off clip is not rendered and not heard).</summary>
    public ClipHandle SetEnabled(bool enabled, bool withLinked = true)
    {
        Ui.Run(() =>
        {
            Alive();
            TimelineEditor.Clips.SetEnabled(Group(withLinked), enabled);
            Snap();
        });
        return this;
    }

    /// <summary>Changes the words of a Text clip. Other clips that share the same text are not changed.</summary>
    public ClipHandle SetText(string text)
    {
        Ui.Run(() =>
        {
            Alive();
            if (Clip.Asset is not TextAsset)
                throw new InvalidOperationException($"Clip #{Id} is a {Type} clip, not a Text clip.");
            TimelineEditor.Clips.MakeTextUnique(Clip);
            var asset = (TextAsset)Clip.Asset!;
            asset.Text = text ?? string.Empty;
            AssetCore.Instance.NotifyTextChanged(asset);
            Snap();
        });
        return this;
    }

    /// <summary>
    /// Gives some characters of a Text clip their own look (a bigger or coloured word, one bold word ...). Characters [start, end) of the text count; a line break counts as one character.
    /// Only the members you pass change; the rest of those characters keep their look. Other clips that share the same text are not changed. Undo takes it back in one step.
    /// <paramref name="color"/> and <paramref name="outlineColor"/> are "#RRGGBB"; <paramref name="size"/> and <paramref name="outlineWidth"/> are px; <paramref name="font"/> is a family name (see Sparky.Catalog()).
    /// </summary>
    public ClipHandle StyleText(int start, int end, double? size = null, string? color = null, bool? bold = null, bool? italic = null, string? font = null, double? outlineWidth = null, string? outlineColor = null)
    {
        Ui.Run(() =>
        {
            Alive();
            if (Clip.Asset is not TextAsset)
                throw new InvalidOperationException($"Clip #{Id} is a {Type} clip, not a Text clip.");

            uint? argb = color != null ? ApiUtil.HexToArgb(color) : null;
            uint? outlineArgb = outlineColor != null ? ApiUtil.HexToArgb(outlineColor) : null;

            using var _ = ChangeTracker.Track(label: "Text Style");
            TimelineEditor.Clips.MakeTextUnique(Clip);
            var asset = (TextAsset)Clip.Asset!;
            int length = TextSpans.NormalizeText(asset.Text).Length;
            if (start < 0 || end > length || end <= start)
                throw new ArgumentOutOfRangeException(nameof(start), $"Give a range inside the text: 0 <= start < end <= {length} (the text has {length} characters).");

            IReadOnlyList<TextSpan> before = asset.Spans;
            asset.Spans = TextSpans.Apply(before, length, start, end, s => s with
            {
                Size = size ?? s.Size,
                Color = argb ?? s.Color,
                Bold = bold ?? s.Bold,
                Italic = italic ?? s.Italic,
                FontFamily = font ?? s.FontFamily,
                OutlineWidth = outlineWidth ?? s.OutlineWidth,
                OutlineColor = outlineArgb ?? s.OutlineColor,
            });
            ChangeTracker.RecordTextSpans(asset, before, asset.Spans);
            AssetCore.Instance.NotifyTextChanged(asset);
            Snap();
        });
        return this;
    }

    /// <summary>Takes away every part-look of a Text clip (StyleText), so the whole text has the base look again.</summary>
    public ClipHandle ClearTextStyle()
    {
        Ui.Run(() =>
        {
            Alive();
            if (Clip.Asset is not TextAsset)
                throw new InvalidOperationException($"Clip #{Id} is a {Type} clip, not a Text clip.");

            using var _ = ChangeTracker.Track(label: "Text Style");
            TimelineEditor.Clips.MakeTextUnique(Clip);
            var asset = (TextAsset)Clip.Asset!;
            IReadOnlyList<TextSpan> before = asset.Spans;
            asset.Spans = TextSpans.None;
            ChangeTracker.RecordTextSpans(asset, before, asset.Spans);
            AssetCore.Instance.NotifyTextChanged(asset);
            Snap();
        });
        return this;
    }

    // ---------------------------------------------------------------- depth mesh (Stage 10)

    /// <summary>
    /// 2.5D footage: draws this video / image clip in the 3D scene on a grid pushed out by its depth, so a camera move shows real parallax. Needs depth generated in the Depth panel (without it the clip stays flat).
    /// <paramref name="strength"/> = how far the nearest point stands in front of the farthest, in picture heights (0.3 = 30%, 0..2). <paramref name="resolution"/> = grid cells along the long side (64..512).
    /// <paramref name="cut"/> = drop the stretched triangles over a depth jump (clean silhouettes; false keeps a rubber sheet), <paramref name="edgeCut"/> = that jump in % of the depth range, <paramref name="smoothing"/> = frames of video depth averaged (0..5).
    /// Also switches the clip to 3D (a camera clip is needed to see it: see Sparky.Recipes.Parallax). One undo step.
    /// </summary>
    public ClipHandle SetDepthMesh(double strength = 0.3, int resolution = 256, bool cut = true, double edgeCut = 8.0, int smoothing = 0)
    {
        return Ui.Run(() =>
        {
            Alive();
            if (Clip.Type is not (ClipType.Video or ClipType.Image))
                throw new InvalidOperationException($"Depth mesh works on video and image clips (this is a {Clip.Type} clip).");
            using var scope = ChangeTracker.Track(label: "Depth Mesh");
            EffectHandle t = Effect("transform");
            t.Set("mode3d", true).Set("depthMesh", true).Set("depthStrength", Math.Clamp(strength, 0.0, 2.0) * 100.0).Set("meshResolution", Math.Clamp(resolution, 64, 512))
             .Set("edgeFill", cut ? 0.0 : 1.0).Set("edgeCut", Math.Clamp(edgeCut, 0.5, 100.0)).Set("depthSmoothing", Math.Clamp(smoothing, 0, 5));
            return this;
        });
    }

    // ---------------------------------------------------------------- effects

    /// <summary>
    /// An effect of this clip, by id or name ("transform", "opacity", "volume", "text", "blur", "Film Grain" ...; see <c>Sparky.Catalog()</c>).
    /// A shader effect from the Effects panel is put on the clip the first time you set something on it.
    /// </summary>
    public EffectHandle Effect(string name)
    {
        return Ui.Run(() =>
        {
            Alive();
            EffectDef def = EffectHandle.Resolve(name, Clip);
            if (def.Id == EffectRegistry.Pose.Id)
                EffectHandle.EnsureSkeleton(Clip);
            return new EffectHandle(this, def);
        });
    }

    /// <summary>The Pose effect of a rigged 3D model clip (bones can be addressed by bone name or "b0", "b1", ...).</summary>
    public EffectHandle Pose() => Effect(EffectRegistry.Pose.Id);

    /// <summary>Puts a shader effect (Effects panel) on the clip with its default values. Does nothing if it is already there.</summary>
    public ClipHandle AddEffect(string name)
    {
        Effect(name).Ensure();
        return this;
    }

    /// <summary>Takes a shader effect off the clip again.</summary>
    public ClipHandle RemoveEffect(string name)
    {
        Effect(name).Remove();
        return this;
    }

    /// <summary>Opacity in percent (0 = invisible, 100 = solid). Not for audio.</summary>
    public ClipHandle SetOpacity(double percent) => Chain(Effect("opacity").Set("opacity", percent));

    /// <summary>
    /// How the picture mixes with what is under it (the Opacity effect's Blend Mode): "Normal", "Darken", "Multiply", "Color Burn", "Linear Burn", "Lighten", "Screen", "Color Dodge", "Add", "Overlay", "Soft Light",
    /// "Hard Light", "Linear Light", "Vivid Light", "Pin Light", "Difference", "Exclusion", "Subtract", "Divide", "Hue", "Saturation", "Color", "Luminosity" (case, spaces and dashes do not matter). Works on 2D clips
    /// (video, image, text, vector, sequence, particles) and on 3D clips (shapes, models, 3D pictures). Not for audio or adjustment layers. 3D particle clouds are drawn Normal. The Scene Viewer shows Normal; the Camera viewer and the export show the mode.
    /// </summary>
    public ClipHandle SetBlendMode(string mode) => Chain(Effect("opacity").Set("blendMode", mode));

    /// <summary>Volume in dB: 0 = unchanged, -6 = half as loud, -96 = silent, +15 is the maximum. Audio (and sequence) clips.</summary>
    public ClipHandle SetVolume(double decibel) => Chain(Effect("volume").Set("level", decibel));

    /// <summary>Position in scene units (0,0 = centre). Only x and y are changed.</summary>
    public ClipHandle SetPosition(double x, double y) => Chain(Effect("transform").Set("position", x, y));

    /// <summary>Position in scene units including depth (z, for 3D).</summary>
    public ClipHandle SetPosition(double x, double y, double z) => Chain(Effect("transform").Set("position", x, y, z));

    /// <summary>Uniform scale in percent (100 = original size).</summary>
    public ClipHandle SetScale(double percent) => Chain(Effect("transform").Set("scale", percent, percent, percent));

    /// <summary>Non-uniform scale in percent for x and y.</summary>
    public ClipHandle SetScale(double xPercent, double yPercent) => Chain(Effect("transform").Set("scale", xPercent, yPercent));

    /// <summary>Flat (2D) rotation in degrees, clockwise-positive on screen. Resets the x / y rotation to 0.</summary>
    public ClipHandle SetRotation(double degrees) => Chain(Effect("transform").Set("rotation", 0, 0, degrees));

    /// <summary>3D rotation in degrees around x, y and z.</summary>
    public ClipHandle SetRotation(double x, double y, double z) => Chain(Effect("transform").Set("rotation", x, y, z));

    /// <summary>Fades in over <paramref name="seconds"/> from the clip's start: opacity 0 to 100 for picture clips, volume -60 dB to 0 dB for audio clips.</summary>
    public ClipHandle FadeIn(double seconds)
    {
        var (effect, param, from, to) = FadeSetup();
        double len = FadeLength(seconds);
        var fx = Effect(effect);
        fx.Key(param, 0, from);
        fx.Key(param, len, to);
        return this;
    }

    /// <summary>Fades out over <paramref name="seconds"/> ending at the clip's last frame.</summary>
    public ClipHandle FadeOut(double seconds)
    {
        var (effect, param, from, to) = FadeSetup();
        double len = FadeLength(seconds);
        var fx = Effect(effect);
        fx.Key(param, Duration - len, to);
        fx.Key(param, Duration, from);
        return this;
    }

    /// <summary>Removes every keyframe on this clip (the value at the start of the clip stays as a plain value).</summary>
    public ClipHandle ClearAllKeyframes()
    {
        Ui.Run(() =>
        {
            Alive();
            TimelineEditor.Effects.ClearKeyframes([Clip], null, null, 0);
            Snap();
        });
        return this;
    }

    // ---------------------------------------------------------------- internals

    /// <summary>
    /// Follows ONE point of this video clip and, when <paramref name="pin"/> is given, pins that clip to it (Position keyframes, one undo step), so a
    /// sticker, a title or a blur stays on the spot. <paramref name="x"/>, <paramref name="y"/> are pixels of the video picture (0, 0 = the top left
    /// pixel; the size comes back in the summary), <paramref name="time"/> is seconds from the START OF THE CLIP where the point is at x, y.
    /// It follows forward to the end of the clip (<paramref name="forward"/>) and / or backward to its start (<paramref name="backward"/>) and stops
    /// when the point leaves the picture or is lost for too long. <paramref name="patch"/> (16..64) is the size of the patch that is followed,
    /// <paramref name="search"/> (8..256) how far the point may move between two frames, <paramref name="tolerance"/> how far in canvas pixels the
    /// keys may stray from the raw track. The pinned clip follows the point as it is SEEN on the canvas, including this clip's own position, scale and rotation.
    /// Pick a corner or a sharp mark: check <c>WeakSpot</c> in the result.
    /// </summary>
    public TrackSummary TrackPoint(double x, double y, double time = 0, ClipHandle? pin = null, bool forward = true, bool backward = false,
        int patch = 24, int search = 64, double tolerance = 0.25)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(time) || !double.IsFinite(tolerance))
            throw new ArgumentException("TrackPoint: x, y, time and tolerance must be finite numbers.");
        if (!forward && !backward)
            throw new ArgumentException("TrackPoint: follow forward, backward or both.");

        TkOptions options = NativeTracker.DefaultOptions();
        options.PatchSize = Math.Clamp(patch / 4 * 4, 16, 64);
        options.SearchRadius = Math.Clamp(search, 8, 256);

        // The model is read on the UI thread, the (long) analysis runs here on the script's own thread
        PointTrackRequest request = Ui.Run(() =>
        {
            Alive();
            pin?.Alive();
            return PointTrackRequest.From(Clip, time, (float)x, (float)y, forward, backward, options);
        });

        PointTrack track = PointTrackJob.Run(request, null, Ui.Cancel);

        BakeResult? bake = null;
        if (pin != null)
        {
            bake = Ui.Run(() =>
            {
                Alive();
                pin.Alive();
                BakeResult result = TrackBaker.BakeToPosition(track, Clip, pin.Clip, new BakeOptions { TolerancePixels = Math.Max(0.0, tolerance) });
                pin.Refresh();
                return result;
            });
        }

        return new TrackSummary(track, bake);
    }

    private ClipHandle Chain(EffectHandle _) => this;

    private (string Effect, string Param, double From, double To) FadeSetup()
    {
        string type = Type;
        return type == "Audio" ? ("volume", "level", -60.0, 0.0) : ("opacity", "opacity", 0.0, 100.0);
    }

    private double FadeLength(double seconds)
    {
        if (seconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(seconds), "A fade needs a length greater than 0.");
        // Whole frames, at least 1, and always shorter than the clip so the two keys stay inside it
        double frames = Math.Clamp(Math.Round(seconds * _fps), 1, Math.Max(1, _durationFrames - 1));
        return frames / _fps;
    }

    internal void Alive()
    {
        bool alive = Clip.Track != null && Clip.Track.Clips.Contains(Clip);
        if (!alive)
            throw new InvalidOperationException($"Clip #{Id} no longer exists (it was deleted, or replaced by an edit such as a split). Get the clips again from Sparky.Timeline.Clips.");
    }

    internal List<TlClip> Group(bool withLinked)
    {
        var list = new List<TlClip> { Clip };
        if (withLinked)
            list.AddRange(LinkedClips());
        return list;
    }

    private IEnumerable<TlClip> LinkedClips()
    {
        if (Clip.LinkId is not int link)
            return [];
        return TimelineEditor.Clips.GetAll().Where(c => c.LinkId == link && !ReferenceEquals(c, Clip));
    }

    internal void Refresh() => Ui.Run(Snap);

    private void Snap()
    {
        TlClip c = Clip;
        _fps = ApiUtil.Fps();
        _track = c.TrackIndex;
        _type = c.Type.ToString();
        _name = c.Asset?.Name ?? string.Empty;
        _assetId = c.Asset?.Id;
        _startFrame = c.Start;
        _durationFrames = c.Duration;
        _sourceInFrames = c.SourceIn;
        _speed = c.Speed;
        _reversed = c.IsReversed;
        _enabled = c.IsEnabled;
        _linkId = c.LinkId;
        _text = (c.Asset as TextAsset)?.Text;
        _effects = c.Effects == null
            ? []
            : c.Effects.Items.Select(i => EffectRegistry.Find(i.Ref.DefId)?.Name ?? i.Ref.DefId).ToList();
    }
}
