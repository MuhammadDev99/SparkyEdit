namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.EffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>
/// Easing for scripts: <c>Animate</c> (two keys and an ease in one call), <c>Ease</c> (the ease of a segment that is already keyed),
/// <c>EaseAll</c> (every segment of a parameter). See <see cref="Easing"/> for the names and for which ones need extra keys.
/// </summary>
public sealed partial class EffectHandle
{
    /// <summary>Longest a baked ease (Back, Elastic, Bounce) can be in keys: a longer segment gets a key every 2nd, 3rd ... frame.</summary>
    private const int MaxBakedKeys = 60;

    /// <summary>
    /// Animates one number from <paramref name="from"/> at <paramref name="t0"/> to <paramref name="to"/> at <paramref name="t1"/> (seconds from the START OF THE CLIP) with an ease,
    /// for example <c>Animate("opacity", 0, 0, 0.4, 100, "outCubic")</c>. Keys already inside the range are replaced.
    /// </summary>
    public EffectHandle Animate(string param, double t0, double from, double t1, double to, string ease = "inOutCubic") =>
        Animate(param, t0, [from], t1, [to], ease);

    /// <summary>
    /// Animates a vector (or the first components of it) from <paramref name="from"/> to <paramref name="to"/> with an ease:
    /// <c>Animate("scale", 0, new[] {0.0, 0, 100}, 0.6, new[] {100.0, 100, 100}, "outBack")</c>.
    /// Plain eases (inOutCubic, outExpo ...) write two keys and one speed curve. Overshooting eases (outBack, outElastic, outBounce ...) write a key every few frames
    /// (at most 60 for the whole move). Values past the parameter's range are clamped like everywhere else.
    /// </summary>
    public EffectHandle Animate(string param, double t0, double[] from, double t1, double[] to, string ease = "inOutCubic")
    {
        if (from == null || to == null || from.Length == 0 || from.Length != to.Length)
            throw new ArgumentException("Animate: 'from' and 'to' need the same number of values (at least one).");
        if (!(t1 > t0))
            throw new ArgumentException($"Animate: the end time ({Sec(t1)}s) must be after the start time ({Sec(t0)}s).");
        EaseSpec spec = Easing.Parse(ease);

        Ui.Run(() =>
        {
            _clip.Alive();
            ParamDef p = FindParam(param);
            Ensure();
            RequireApplies(p);
            if (!p.Animatable)
                throw new InvalidOperationException($"'{p.Key}' of the '{_def.Name}' effect cannot be animated: use Set instead of Animate.");
            RequireInterpolable(p);

            int f0 = LocalFrame(t0);
            int f1 = LocalFrame(t1);
            if (f1 <= f0)
                throw new ArgumentException($"Animate: {Sec(t0)}s to {Sec(t1)}s is less than one frame. Make the move longer.");

            // Keys inside the range would bend the move: they go
            List<KeyRef> inside = KeyFramesOf(p.Key).Where(f => f > f0 && f < f1).Select(f => new KeyRef(Ref, p.Key, f)).ToList();
            if (inside.Count > 0)
                TimelineEditor.Effects.DeleteKeys([Clip], inside);

            if (!spec.Bakes)
            {
                WriteKeyAt(p, f0, from);
                WriteKeyAt(p, f1, to);
                TimelineEditor.Effects.SetKeySpeedCurve([Clip], [new KeyRef(Ref, p.Key, f0)], spec.ToSpeedCurve());
            }
            else
            {
                int length = f1 - f0;
                int step = Math.Max(1, (int)Math.Ceiling(length / (double)MaxBakedKeys));
                var baked = new List<KeyRef>();
                for (int f = f0; f < f1; f += step)
                {
                    WriteKeyAt(p, f, Mix(from, to, spec.Fn((f - f0) / (double)length)));
                    baked.Add(new KeyRef(Ref, p.Key, f));
                }
                WriteKeyAt(p, f1, to);
                // Straight lines between the baked keys: a speed curve left on a key that was here before would double the ease
                TimelineEditor.Effects.SetKeySpeedCurve([Clip], baked, null);
            }
            _clip.Refresh();
        });
        return this;
    }

    /// <summary>
    /// Sets the ease of the segment that STARTS at the keyframe at <paramref name="time"/> (seconds from the start of the clip):
    /// <c>fx.Key("scale", 0, 0, 0, 100).Key("scale", 1, 100, 100, 100).Ease("scale", 0, "outCubic")</c>. Not for the overshooting eases: use Animate.
    /// </summary>
    public EffectHandle Ease(string param, double time, string ease)
    {
        EaseSpec spec = Easing.Parse(ease);
        Ui.Run(() =>
        {
            _clip.Alive();
            ParamDef p = FindParam(param);
            RequireApplies(p);
            RequireInterpolable(p);
            if (spec.Bakes)
                throw BakedNeedsAnimate(spec);

            int frame = LocalFrame(time);
            List<int> frames = KeyFramesOf(p.Key);
            if (!frames.Contains(frame))
                throw new InvalidOperationException($"There is no keyframe on '{p.Key}' at {Sec(time)}s. Write the keys first with Key (an ease belongs to the segment that starts at a key), or use Animate.");
            if (frame == frames.Max())
                throw new InvalidOperationException($"The keyframe at {Sec(time)}s is the LAST one of '{p.Key}', so no segment starts there. Put the ease on the earlier key.");

            TimelineEditor.Effects.SetKeySpeedCurve([Clip], [new KeyRef(Ref, p.Key, frame)], spec.ToSpeedCurve());
            _clip.Refresh();
        });
        return this;
    }

    /// <summary>The same ease on every segment of the parameter (it needs at least two keyframes). Not for the overshooting eases: use Animate.</summary>
    public EffectHandle EaseAll(string param, string ease)
    {
        EaseSpec spec = Easing.Parse(ease);
        Ui.Run(() =>
        {
            _clip.Alive();
            ParamDef p = FindParam(param);
            RequireApplies(p);
            RequireInterpolable(p);
            if (spec.Bakes)
                throw BakedNeedsAnimate(spec);

            List<int> frames = KeyFramesOf(p.Key);
            if (frames.Count < 2)
                throw new InvalidOperationException($"'{p.Key}' has {frames.Count} keyframe(s): an ease needs at least two (write them with Key).");

            // The last key starts no segment
            List<KeyRef> starts = frames.Take(frames.Count - 1).Select(f => new KeyRef(Ref, p.Key, f)).ToList();
            TimelineEditor.Effects.SetKeySpeedCurve([Clip], starts, spec.ToSpeedCurve());
            _clip.Refresh();
        });
        return this;
    }

    // ---------------------------------------------------------------- helpers (UI thread)

    private static string Sec(double seconds) => seconds.ToString("0.###", CultureInfo.InvariantCulture);

    private static InvalidOperationException BakedNeedsAnimate(EaseSpec spec) =>
        new($"'{spec.Name}' goes past its end value, so it needs extra keyframes and cannot be put on a key you already wrote. Use Animate(param, t0, from, t1, to, \"{spec.Name}\") instead.");

    private void RequireInterpolable(ParamDef p)
    {
        if (!p.IsInterpolable)
            throw new InvalidOperationException($"'{p.Key}' of the '{_def.Name}' effect is a switch or a choice: it jumps at its keys, so there is nothing to ease.");
    }

    /// <summary>The clip-local frames that carry a key of this parameter, in order.</summary>
    private List<int> KeyFramesOf(string key)
    {
        var frames = new List<int>();
        if (Clip.Effects == null)
            return frames;
        foreach (EffectInstance inst in Clip.Effects.Items)
        {
            if (inst.Ref.DefId != _def.Id)
                continue;
            foreach (ParamEntry entry in inst.Entries)
            {
                if (entry.Key == key && entry.Track != null && entry.KeysOn)
                    frames.AddRange(entry.Track.Keys.Select(static k => k.Frame));
            }
        }
        frames.Sort();
        return frames;
    }

    /// <summary>One key at a clip-local frame (the parameter starts animating with it when it is not animated yet).</summary>
    private void WriteKeyAt(ParamDef p, int frame, double[] values)
    {
        ParamValue value = ToValue(p, values, out Components mask);
        if (!ClipEffects.IsAnimated(Clip.Effects, Ref, p.Key))
            TimelineEditor.Effects.SetAnimated([Clip], Ref, p.Key, true, frame);
        TimelineEditor.Effects.SetParam([Clip], Ref, p.Key, value, mask, frame);
    }

    private static double[] Mix(double[] from, double[] to, double progress)
    {
        var values = new double[from.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = from[i] + ((to[i] - from[i]) * progress);
        return values;
    }
}
