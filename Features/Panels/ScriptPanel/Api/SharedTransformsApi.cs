namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// Shared transforms (the asset panel's "Shared Transform"): ONE movement (position, rotation, scale, pivot) that any number of clips share, while each clip keeps its own
/// layer height, blend mode, trim and own animation. Make one with <c>Sparky.SharedTransforms.Create("Frame group")</c>, put clips in it with <c>group.Add(clip1, clip2)</c>,
/// then move it with <c>group.SetPosition(...)</c> / <c>SetRotation(...)</c> / <c>SetScale(...)</c>. A second group is a second call to <c>Create</c>; a clip is in at most one.
/// </summary>
public sealed class SharedTransformsApi
{
    internal SharedTransformsApi() { }

    /// <summary>Every shared transform in the project.</summary>
    public IReadOnlyList<SharedTransformHandle> All => Ui.Run(() => Pool().Select(a => new SharedTransformHandle(a)).ToList());

    /// <summary>
    /// Makes a new, empty shared transform (it moves nothing until you set something on it). <paramref name="name"/> null = "Shared Transform", "Shared Transform 2" ...
    /// Like adding an adjustment layer, this is not an undo step of its own.
    /// </summary>
    public SharedTransformHandle Create(string? name = null) => Ui.Run(() => new SharedTransformHandle(SharedTransforms.Create(name)));

    /// <summary>
    /// Finds a shared transform by name: an exact match (ignoring case) wins, otherwise the only one whose name contains the text.
    /// Returns null when nothing matches; throws when several do (use a longer name).
    /// </summary>
    public SharedTransformHandle? Find(string name)
    {
        return Ui.Run(() =>
        {
            List<SharedTransformAsset> all = Pool();
            SharedTransformAsset? exact = all.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return new SharedTransformHandle(exact);

            List<SharedTransformAsset> partial = all.Where(a => a.Name.Contains(name ?? string.Empty, StringComparison.OrdinalIgnoreCase)).ToList();
            if (partial.Count == 1)
                return new SharedTransformHandle(partial[0]);
            if (partial.Count > 1)
                throw new ArgumentException($"'{name}' matches {partial.Count} shared transforms: {string.Join(", ", partial.Select(a => "\"" + a.Name + "\""))}. Use a longer name.");
            return null;
        });
    }

    internal static List<SharedTransformAsset> Pool() => [.. AssetCore.Instance.GetProjectItems().SharedTransforms];
}

/// <summary>
/// One shared transform. Units are the ones of a clip's Transform effect: Position and Pivot are percent of the canvas, Rotation is degrees, Scale is percent.
/// Times are SECONDS on the TIMELINE (not on a clip): every member gets exactly the same movement at the same moment, whenever it starts.
/// A value that is not animated is simply set (its time is ignored); after <c>Animate("position")</c> each Set call at another time adds a key.
/// Every method is one undo step.
/// </summary>
public sealed class SharedTransformHandle
{
    internal SharedTransformHandle(SharedTransformAsset asset) => Asset = asset;

    internal SharedTransformAsset Asset { get; }

    public int Id => Asset.Id;

    public string Name => Asset.Name;

    /// <summary>The clips that move with it, in every timeline that is open.</summary>
    public IReadOnlyList<ClipHandle> Members => Ui.Run(() => SharedTransforms.MembersOf(Asset).Select(c => new ClipHandle(c)).ToList());

    public override string ToString() => $"Shared transform #{Id} \"{Name}\" ({Ui.Run(() => SharedTransforms.MembersOf(Asset).Count)} clips)";

    /// <summary>
    /// Puts clips in the group. A clip that is in another group leaves it (a clip has one). Nothing jumps: a group that has not been moved changes nothing.
    /// Throws when a clip cannot join (it is on a locked track, or it has no Transform such as audio or an adjustment layer).
    /// </summary>
    public SharedTransformHandle Add(params ClipHandle[] clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        Ui.Run(() =>
        {
            List<TlClip> list = [];
            foreach (ClipHandle handle in clips)
            {
                handle.Alive();
                if (!SharedTransforms.CanJoin(handle.Clip))
                    throw new InvalidOperationException($"Clip #{handle.Id} cannot join a shared transform: it is on a locked track or has no Transform (audio, adjustment layer).");
                list.Add(handle.Clip);
            }
            SharedTransforms.Apply(list, Asset);
        });
        return this;
    }

    /// <summary>Takes clips out of the group. They go back to their own movement (they do not keep the group's movement).</summary>
    public SharedTransformHandle Remove(params ClipHandle[] clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        Ui.Run(() => SharedTransforms.Remove([.. clips.Select(c => c.Clip)]));
        return this;
    }

    /// <summary>How far the whole group has moved, percent of the canvas (X right, Y as a clip's Position). Animated: sets a key at <paramref name="time"/>.</summary>
    public SharedTransformHandle SetPosition(double x, double y, double time = 0) => Set("position", new ParamValue(x, y), Components.X | Components.Y, time);

    /// <summary>Turns the whole group, degrees, about its pivot.</summary>
    public SharedTransformHandle SetRotation(double degrees, double time = 0) => Set("rotation", new ParamValue(0, 0, degrees), Components.Z, time);

    /// <summary>Scales the whole group, percent (100 = unchanged), about its pivot.</summary>
    public SharedTransformHandle SetScale(double x, double y, double time = 0) => Set("scale", new ParamValue(x, y), Components.X | Components.Y, time);

    /// <summary>Scales the whole group the same in both directions, percent (100 = unchanged).</summary>
    public SharedTransformHandle SetUniformScale(double percent, double time = 0) => SetScale(percent, percent, time);

    /// <summary>
    /// The pivot the group turns and scales about, percent of the canvas from its centre. It does not move the members by itself, but a turned or scaled group is drawn
    /// about the new pivot. Animated: sets a key at <paramref name="time"/>.
    /// </summary>
    public SharedTransformHandle SetPivot(double x, double y, double time = 0) => Set("anchor", new ParamValue(x, y), Components.X | Components.Y, time);

    /// <summary>
    /// Turns the animation of one value on or off (the stopwatch): "position", "rotation", "scale" or "pivot". Turning it on starts an empty set of keys: the next Set call
    /// at a time adds the first key, so set the starting value at the time it begins, then the next value later. Turning it off keeps the value at <paramref name="time"/>.
    /// </summary>
    public SharedTransformHandle Animate(string value, bool on = true, double time = 0)
    {
        string key = KeyOf(value);
        Ui.Run(() => SharedTransforms.SetAnimated(Asset, key, on, ApiUtil.ToFrames(time)));
        return this;
    }

    /// <summary>The power switch of the Shared Transform card. Off = the clips are drawn with their own movement only; the group keeps its values and keys.</summary>
    public SharedTransformHandle SetEnabled(bool enabled)
    {
        Ui.Run(() => SharedTransforms.SetEnabled(Asset, enabled));
        return this;
    }

    /// <summary>Where the clips turn and scale from: "median" (one shared pivot, the default) or "individual" (each clip around its own centre).</summary>
    public SharedTransformHandle SetPivotMode(string mode)
    {
        SharedPivotMode parsed = mode?.Trim().ToLowerInvariant() switch
        {
            "median" or "median point" => SharedPivotMode.Median,
            "individual" or "individual origins" => SharedPivotMode.Individual,
            _ => throw new ArgumentException("mode must be \"median\" or \"individual\""),
        };
        Ui.Run(() => SharedTransforms.SetPivotMode(Asset, parsed));
        return this;
    }

    public (double X, double Y) GetPosition(double time = 0) => Read("position", time, v => (v.X, v.Y));

    public double GetRotation(double time = 0) => Read("rotation", time, v => v.Z);

    public (double X, double Y) GetScale(double time = 0) => Read("scale", time, v => (v.X, v.Y));

    public (double X, double Y) GetPivot(double time = 0) => Read("anchor", time, v => (v.X, v.Y));

    private SharedTransformHandle Set(string key, ParamValue value, Components mask, double time)
    {
        Ui.Run(() => SharedTransforms.SetParam(Asset, key, value, mask, ApiUtil.ToFrames(time)));
        return this;
    }

    private T Read<T>(string key, double time, Func<ParamValue, T> pick) => Ui.Run(() => pick(SharedTransforms.GetParam(Asset, key, ApiUtil.ToFrames(time))));

    private static string KeyOf(string value) => ApiUtil.Norm(value) switch
    {
        "position" or "move" => "position",
        "rotation" or "rotate" => "rotation",
        "scale" or "size" => "scale",
        "pivot" or "anchor" or "anchorpoint" => "anchor",
        _ => throw new ArgumentException($"A shared transform has position, rotation, scale and pivot, not '{value}'."),
    };
}
