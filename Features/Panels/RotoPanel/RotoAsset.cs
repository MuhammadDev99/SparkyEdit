namespace SparkyEdit.RotoPanel;

using SparkyEdit.EffectsPanel;
using SparkyEdit.Features;
using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.Tracking;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>The matte settings that live inside a saved roto effect and are put on every clip it is applied to.</summary>
public readonly record struct RotoMatte(double Feather, double Expansion, double Opacity, bool Invert, bool Smooth)
{
    public static RotoMatte Default => new(RotoMask.DefaultFeatherPercent, 0.0, 100.0, false, false);
}

/// <summary>
/// A finished rotoscope kept in the project (the Assets panel shows it as a card, like a saved track): the cutout outline of ONE video, frame by frame, plus the matte settings
/// (feather, expansion, opacity, invert, smooth curve). It is dropped on clips like an effect (see <see cref="RotoLinks"/>), but ONLY on clips that play the same video file.
/// The outlines are stored against the VIDEO (not the clip it was made on), so any clip of that file gets the right outline whatever part of the file it shows, however it was trimmed,
/// moved, sped up or reversed: grid frame n shows the moment <c>n / <see cref="GridFps"/></c> seconds of the file. Outlines are closed polygons in picture UV space (0..1, y down).
/// Only the name changes after creation; everything else is read only.
/// </summary>
public sealed class RotoAsset
{
    /// <summary>How many grid frames away from a wanted moment an outline may be found (clips played faster than the rotoscope was made leave gaps).</summary>
    private const int Tolerance = 3;

    public RotoAsset(int id, string name, int sourceAssetId, int sourceClipId, int sourceWidth, int sourceHeight, double gridFps, int firstFrame, Vector2[]?[] contours, RotoMatte matte)
    {
        Id = id;
        Name = name;
        SourceAssetId = sourceAssetId;
        SourceClipId = sourceClipId;
        SourceWidth = Math.Max(1, sourceWidth);
        SourceHeight = Math.Max(1, sourceHeight);
        GridFps = gridFps > 0.0 && double.IsFinite(gridFps) ? gridFps : 30.0;
        FirstFrame = firstFrame;
        Contours = contours;
        Matte = matte;

        int first = -1, last = -1, covered = 0;
        for (int i = 0; i < contours.Length; i++)
        {
            if (contours[i] is not { Length: >= 3 })
                continue;
            if (first < 0)
                first = i;
            last = i;
            covered++;
        }
        FirstCovered = first;
        LastCovered = last;
        CoveredFrames = covered;
    }

    /// <summary>Stable within a project (saved).</summary>
    public int Id { get; }

    public string Name { get; internal set; }

    /// <summary>The video asset the outlines belong to: the effect only goes on clips that play this one.</summary>
    public int SourceAssetId { get; }

    /// <summary>The clip it was made on (only used to find the video again when the asset id is gone).</summary>
    public int SourceClipId { get; }

    public int SourceWidth { get; }
    public int SourceHeight { get; }

    /// <summary>Frames per second of the grid of <see cref="Contours"/>.</summary>
    public double GridFps { get; }

    /// <summary>Grid frame of <c>Contours[0]</c>.</summary>
    public int FirstFrame { get; }

    /// <summary>One outline per grid frame; null where nothing was rotoscoped.</summary>
    public Vector2[]?[] Contours { get; }

    public RotoMatte Matte { get; }

    public int FrameCount => Contours.Length;
    public int CoveredFrames { get; }

    /// <summary>Index into <see cref="Contours"/> of the first / last outline; -1 when there is none.</summary>
    public int FirstCovered { get; }
    public int LastCovered { get; }

    /// <summary>Length of the rotoscoped range as time, for the Duration column of the Assets panel.</summary>
    public double Seconds => FirstCovered < 0 ? 0.0 : (LastCovered - FirstCovered + 1) / GridFps;

    /// <summary>The outline that belongs to this moment of the video file (seconds into the file); null when that part of the video was not rotoscoped.</summary>
    public Vector2[]? ContourAt(double sourceSeconds)
    {
        int wanted = (int)Math.Round(sourceSeconds * GridFps) - FirstFrame;
        for (int d = 0; d <= Tolerance; d++)
        {
            if (Pick(wanted - d) is { } before)
                return before;
            if (d > 0 && Pick(wanted + d) is { } after)
                return after;
        }
        return null;
    }

    private Vector2[]? Pick(int index) => index >= 0 && index < Contours.Length && Contours[index] is { Length: >= 3 } c ? c : null;

    private TrackAsset? _thumbProxy;

    /// <summary>
    /// A track made of this roto effect's frames (sample n = outline n of the covered range, the point = middle of the outline) that only exists so the card can reuse the code that
    /// finds and draws the video behind a track. Never saved, never shown in the Track panel.
    /// </summary>
    internal TrackAsset ThumbProxy => _thumbProxy ??= BuildProxy();

    private TrackAsset BuildProxy()
    {
        int count = FirstCovered < 0 ? 1 : LastCovered - FirstCovered + 1;
        var x = new float[count];
        var y = new float[count];
        var state = new SampleState[count];
        if (FirstCovered >= 0)
        {
            for (int n = 0; n < count; n++)
            {
                if (Contours[FirstCovered + n] is not { Length: >= 3 } c)
                    continue;
                float sx = 0f, sy = 0f;
                for (int i = 0; i < c.Length; i++)
                {
                    sx += c[i].X;
                    sy += c[i].Y;
                }
                x[n] = sx / c.Length * SourceWidth;
                y[n] = sy / c.Length * SourceHeight;
                state[n] = SampleState.Good;
            }
        }

        double start = (FirstFrame + Math.Max(0, FirstCovered)) / GridFps;
        return new TrackAsset(-Id, Name, SourceClipId, SourceWidth, SourceHeight, 0, x, y, state, new TrackFootageInfo(SourceAssetId, start, 1.0 / GridFps, GridFps));
    }
}

/// <summary>
/// The roto effects of the project, shown as cards in the Assets panel and saved with the project. UI thread only. Adding or removing a card is not an undo step (like importing an asset),
/// but it does count as an unsaved change (<see cref="Revision"/>). The clips that carry the outline keep their keyframes whatever happens to the card.
/// </summary>
public static class RotoLibrary
{
    private static readonly List<RotoAsset> Assets = [];
    private static int _nextId = 1;

    public static IReadOnlyList<RotoAsset> Items => Assets;

    public static int Count => Assets.Count;

    /// <summary>Bumped on every change (the save service compares it with the one it saved).</summary>
    public static int Revision { get; private set; }

    /// <summary>The list or a name changed.</summary>
    public static event Action? Changed;

    public static RotoAsset? Find(int id)
    {
        for (int i = 0; i < Assets.Count; i++)
        {
            if (Assets[i].Id == id)
                return Assets[i];
        }
        return null;
    }

    /// <summary>Keeps a finished rotoscope as a new card. The name is made unique ("Van roto", "Van roto 2" ...).</summary>
    public static RotoAsset Add(string baseName, int sourceAssetId, int sourceClipId, int sourceWidth, int sourceHeight, double gridFps, int firstFrame, Vector2[]?[] contours, RotoMatte matte)
    {
        var asset = new RotoAsset(_nextId++, UniqueName(baseName), sourceAssetId, sourceClipId, sourceWidth, sourceHeight, gridFps, firstFrame, contours, matte);
        Assets.Add(asset);
        Touch();
        return asset;
    }

    /// <summary>Puts new outlines into an existing card (same id and name): a fixed rotoscope. Null when the card is gone.</summary>
    public static RotoAsset? Replace(int id, int sourceClipId, int sourceWidth, int sourceHeight, double gridFps, int firstFrame, Vector2[]?[] contours, RotoMatte matte)
    {
        int index = Assets.FindIndex(a => a.Id == id);
        if (index < 0)
            return null;
        RotoAsset old = Assets[index];
        var asset = new RotoAsset(id, old.Name, old.SourceAssetId, sourceClipId, sourceWidth, sourceHeight, gridFps, firstFrame, contours, matte);
        Assets[index] = asset;
        Touch();
        return asset;
    }

    public static void Remove(int id)
    {
        int index = Assets.FindIndex(a => a.Id == id);
        if (index < 0)
            return;
        Assets.RemoveAt(index);
        Touch();
    }

    public static void Rename(int id, string name)
    {
        RotoAsset? asset = Find(id);
        name = (name ?? string.Empty).Trim();
        if (asset == null || name.Length == 0)
            return;
        name = UniqueName(name, id); // two roto effects never share a name (the mask list of the Rotoscoping panel shows these names)
        if (string.Equals(asset.Name, name, StringComparison.Ordinal))
            return;
        asset.Name = name;
        Touch();
    }

    /// <summary>A project was opened (or a new one started): these are its roto effects, nothing else.</summary>
    public static void ReplaceAll(IEnumerable<RotoAsset> items)
    {
        Assets.Clear();
        _nextId = 1;
        foreach (RotoAsset item in items)
        {
            if (Find(item.Id) != null)
                continue; // a damaged file with the same number twice: the first one wins
            Assets.Add(item);
            _nextId = Math.Max(_nextId, item.Id + 1);
        }
        Touch();
    }

    private static string UniqueName(string baseName, int exceptId = -1)
    {
        baseName = string.IsNullOrWhiteSpace(baseName) ? "Roto" : baseName.Trim();
        string name = baseName;
        for (int n = 2; Assets.Exists(a => a.Id != exceptId && string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)); n++)
            name = baseName + " " + n;
        return name;
    }

    private static void Touch()
    {
        Revision++;
        Changed?.Invoke();
    }
}

/// <summary>What dropping a roto effect on clips did.</summary>
public sealed class RotoApplyResult
{
    /// <summary>Clips that now carry the outline.</summary>
    public int Applied { get; init; }

    /// <summary>Why nothing (or not everything) was applied; null when all went well.</summary>
    public string? Problem { get; init; }
}

/// <summary>
/// Putting a <see cref="RotoAsset"/> on clips, like an effect. A clip takes it only when it plays the SAME video file the outline was made on. The clip gets a new Rotoscope mask
/// (see <see cref="RotoMask"/>) whose outline is keyed from the saved frames, mapped through the clip's own trim, speed and direction, and whose feather / expansion / opacity / invert / smooth
/// curve are the ones saved in the effect. After that it is an ordinary mask of the clip: it can be edited in the Rotoscoping panel, keyframed, undone. One call = ONE undo step.
/// Locked tracks and clips of another video are skipped.
/// </summary>
public static class RotoLinks
{
    /// <summary>True when this clip plays the video the roto effect was made on (and can carry a mask at all).</summary>
    public static bool CanApply(TlClip clip, RotoAsset asset)
        => clip.Track != null
            && clip.Type == ClipType.Video
            && RotoSession.SupportsRoto(clip)
            && clip.Asset is SparkyEdit.AssetPanel.VideoAsset video
            && video.Id == asset.SourceAssetId;

    public static RotoApplyResult Apply(IReadOnlyList<TlClip> clips, RotoAsset asset, EffectRef? replace = null)
    {
        var plan = new List<(TlClip Clip, ClipEffects? Next, EffectRef Fx)>();
        string? problem = null;
        Timeline? timeline = null;

        foreach (TlClip clip in clips)
        {
            if (clip.Track?.Timeline is not Timeline clipTimeline || clip.Track.IsLocked || clip.Duration < 1)
                continue;
            if (!CanApply(clip, asset))
            {
                problem ??= "A roto effect only works on clips of the same video it was made on.";
                continue;
            }

            timeline ??= clipTimeline;
            if (clipTimeline != timeline)
                continue;

            double fps = clipTimeline.FrameRate.ToFps();
            if (fps <= 0.0)
                fps = 30.0;

            var batch = new List<(int LocalFrame, Vector2[] Contour)>();
            int longest = 0;
            for (int f = 0; f < clip.Duration; f++)
            {
                double seconds = Math.Max(0.0, ClipResolver.SourceFrameAt(clip, clip.Start + f) / fps);
                if (asset.ContourAt(seconds) is not { } contour)
                    continue;
                batch.Add((f, contour));
                longest = Math.Max(longest, contour.Length);
            }
            if (batch.Count == 0)
            {
                problem ??= "The part of the video this clip shows was not rotoscoped.";
                continue;
            }

            // Rotoscope masks cut the picture out TOGETHER (only what every mask keeps stays). A mask this effect came from (or the one the caller names) would cut the moving subject
            // away wherever it left its old outline, so the effect REPLACES that mask (one undo step brings it back). Every other mask of the clip stays; a clip can carry several.
            EffectRef? target = replace ?? RotoSession.Instance.LinkedMask(clip.Id, asset.Id);
            ClipEffects? baseEffects = clip.Effects;
            bool replacing = false;
            if (target is { } wanted)
            {
                foreach (EffectInstance old in RotoSession.GetMasks(clip))
                {
                    if (old.Ref == wanted)
                    {
                        baseEffects = ClipEffects.WithoutEffect(baseEffects, old.Ref);
                        replacing = true;
                    }
                }
            }

            // a clip can carry several roto masks (they cut the picture out together): adding another one is normal, so there is no warning for it

            EffectRef fx = replacing ? target!.Value : new EffectRef(RotoMask.DefId, RotoSession.NextFreeInstance(clip));
            if (!replacing && EffectLibrary.IsFull(clip, EffectLibrary.Find(fx.DefId)))
            {
                problem = "This clip has no room for another effect.";
                continue;
            }

            // every frame needs the same number of points: a shorter outline repeats its last point
            int count = Math.Clamp(longest, 3, RotoMask.MaxPoints);
            for (int i = 0; i < batch.Count; i++)
            {
                Vector2[] source = batch[i].Contour;
                if (source.Length == count)
                    continue;
                var padded = new Vector2[count];
                for (int p = 0; p < count; p++)
                    padded[p] = source[Math.Min(p, source.Length - 1)];
                batch[i] = (batch[i].LocalFrame, padded);
            }

            RotoMatte matte = asset.Matte;
            ClipEffects? next = ClipEffects.WithRotoContours(baseEffects, fx, batch, count, true, matte.Smooth);
            next = ClipEffects.WithValue(next, fx, EffectMask.Prefix + "feather", new ParamValue(matte.Feather), Components.X, 0, Interpolation.Linear);
            next = ClipEffects.WithValue(next, fx, EffectMask.Prefix + "expand", new ParamValue(matte.Expansion), Components.X, 0, Interpolation.Linear);
            next = ClipEffects.WithValue(next, fx, EffectMask.Prefix + "opacity", new ParamValue(matte.Opacity), Components.X, 0, Interpolation.Linear);
            next = ClipEffects.WithValue(next, fx, EffectMask.Prefix + "invert", ParamValue.Of(matte.Invert), Components.X, 0, Interpolation.Linear);
            plan.Add((clip, next, fx));
        }

        if (plan.Count == 0 || timeline == null)
            return new RotoApplyResult { Applied = 0, Problem = problem ?? "No clip here can take a roto effect." };

        using (ChangeTracker.Track(timeline, "Apply roto effect"))
        {
            foreach ((TlClip clip, ClipEffects? next, EffectRef fx) in plan)
            {
                if (!Equals(next, clip.Effects))
                    clip.Effects = next;
            }
        }

        // the Rotoscoping panel shows the new mask (its feather / expansion / opacity are the ones saved in the effect), and remembers which card it came from
        foreach ((TlClip clip, _, EffectRef fx) in plan)
        {
            RotoSession.Instance.LinkMask(clip.Id, fx.Instance, asset.Id);
            RotoSession.Instance.SelectMask(clip, fx);
        }
        return new RotoApplyResult { Applied = plan.Count, Problem = problem };
    }
}

/// <summary>What the UI does with a roto effect: drop it on a clip, or apply it to the selection. Same shape as <see cref="TrackLinkCommands"/>.</summary>
public static class RotoLinkCommands
{
    /// <summary>A roto card was dropped on <paramref name="clip"/>. When the clip is part of a multiple selection the whole selection gets it.</summary>
    public static void ApplyToClip(RotoAsset asset, TlClip clip)
    {
        IReadOnlyList<TlClip> selected = TimelineEditor.Clips.GetSelected();
        IReadOnlyList<TlClip> targets = clip.SelectType != ClipSelectType.None && selected.Count > 1 ? selected : new List<TlClip> { clip };
        Run(asset, targets);
    }

    /// <summary>Puts the roto effect on the selected clips (double click on a card).</summary>
    public static void ApplyToSelection(RotoAsset asset)
    {
        IReadOnlyList<TlClip> selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
        {
            Warn("Select a clip of the same video, or drag the roto effect onto it.");
            return;
        }
        Run(asset, selected);
    }

    private static void Run(RotoAsset asset, IReadOnlyList<TlClip> targets)
    {
        try
        {
            RotoApplyResult result = RotoLinks.Apply(targets, asset);
            if (result.Problem != null)
                Warn(result.Problem);
        }
        catch (Exception ex)
        {
            NotificationPortal.Instance.Show(new Notification { Type = NotificationType.Error, Title = "Could not apply the roto effect", Content = ex.Message, DurationMs = 6000 });
        }
    }

    private static void Warn(string message)
        => NotificationPortal.Instance.Show(new Notification { Type = NotificationType.Warning, Title = "Rotoscoping", Content = message, DurationMs = 6000 });
}
