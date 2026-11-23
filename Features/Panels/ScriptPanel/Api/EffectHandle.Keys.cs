namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.EffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Stage 4: writing a whole polyline of keys in ONE trip to the UI thread (a shake is 5 to 30 keys; one <c>Key</c> call each would be 5 to 30 trips).
/// Internal: scripts reach it through <c>Sparky.Motion</c>. Needs the Stage 1 <c>EffectHandle.Easing.cs</c> (it uses <c>WriteKeyAt</c>, <c>KeyFramesOf</c>, <c>RequireInterpolable</c>).
/// </summary>
public sealed partial class EffectHandle
{
    /// <summary>
    /// Writes keys at <paramref name="times"/> (seconds from the START OF THE CLIP, strictly increasing frames) with straight lines between them.
    /// Keys that were already between the first and the last time are replaced; the ease of every key written is cleared, so the lines really are straight.
    /// </summary>
    internal EffectHandle KeyRun(string param, IReadOnlyList<double> times, IReadOnlyList<double[]> values)
    {
        if (times == null || values == null || times.Count < 2 || times.Count != values.Count)
            throw new ArgumentException("KeyRun: needs at least two times and one value per time.");

        Ui.Run(() =>
        {
            _clip.Alive();
            ParamDef p = FindParam(param);
            Ensure();
            RequireApplies(p);
            if (!p.Animatable)
                throw new InvalidOperationException($"'{p.Key}' of the '{_def.Name}' effect cannot be animated: use Set instead.");
            RequireInterpolable(p);

            var frames = new List<int>(times.Count);
            foreach (double t in times)
                frames.Add(LocalFrame(t));
            for (int i = 1; i < frames.Count; i++)
            {
                if (frames[i] <= frames[i - 1])
                    throw new ArgumentException($"The keys of '{p.Key}' fall on the same frame ({Sec(times[i - 1])}s and {Sec(times[i])}s). Make the move longer.");
            }

            int first = frames[0];
            int last = frames[^1];
            List<KeyRef> inside = KeyFramesOf(p.Key).Where(f => f > first && f < last).Select(f => new KeyRef(Ref, p.Key, f)).ToList();
            if (inside.Count > 0)
                TimelineEditor.Effects.DeleteKeys([Clip], inside);

            var written = new List<KeyRef>(frames.Count);
            for (int i = 0; i < frames.Count; i++)
            {
                WriteKeyAt(p, frames[i], values[i]);
                written.Add(new KeyRef(Ref, p.Key, frames[i]));
            }

            // Straight lines: an ease left on a key that was here before would bend the segment
            TimelineEditor.Effects.SetKeySpeedCurve([Clip], written, null);
            _clip.Refresh();
        });
        return this;
    }
}
