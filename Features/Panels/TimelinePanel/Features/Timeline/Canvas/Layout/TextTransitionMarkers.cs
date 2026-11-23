using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Features;

/// <summary>
/// A text animation of the Text Effects panel is not a <see cref="Transition"/> object: it is ordinary keys on the clip's Opacity, Transform and Text effects. So that it is still
/// visible on the timeline (like a picture transition over the edge of a clip), the canvas draws a marker where such keys fill the start (Head) or the end (Tail) of a text clip.
/// The markers are derived from the keys every frame (nothing is stored, nothing is selectable), so they follow undo, trims and edits in the Effect Controls panel by themselves.
/// Looping / burst / emphasis keys (many keys) and keys in the middle of the clip are not an in / out animation and get no marker.
/// </summary>
internal static class TextTransitionMarkers
{
    private static readonly (string Fx, string Param)[] Params =
    [
        ("opacity", "opacity"),
        ("transform", "position"),
        ("transform", "scale"),
        ("transform", "rotation"),
        ("text", "color"),
        ("text", "letterProgress"),
    ];

    /// <summary>Frames the markers cover, counted from the clip's first frame (<see cref="HeadFrames"/>) and back from its last (<see cref="TailFrames"/>); 0 = no marker.</summary>
    public readonly record struct Result(int HeadFrames, int TailFrames, bool Letters);

    /// <summary>One marker waiting to be drawn.</summary>
    public readonly record struct Pending(Clip Clip, bool AtEnd, int Frames, bool Letters, bool Ghost);

    public static Result Find(Clip clip)
    {
        if (clip.Type != ClipType.Text || clip.Effects == null || clip.Duration < 4)
            return default;

        int duration = clip.Duration;
        int lastFrame = duration - 1;
        int head = 0;
        int tailStart = duration;
        bool letters = false;

        foreach ((string fx, string param) in Params)
        {
            var effect = new EffectRef(fx);
            if (!ClipEffects.IsAnimated(clip.Effects, effect, param))
                continue;

            IReadOnlyList<Keyframe> keys = ClipEffects.KeysOf(clip.Effects, effect, param);
            int n = keys.Count;
            if (n < 2 || n > 4)
                continue; // a loop / burst / emphasis, not an arrival or a departure

            bool starts = keys[0].Frame <= 1;
            bool ends = keys[n - 1].Frame >= lastFrame - 1;
            int before = 0;
            int after = duration;

            if (n == 2)
            {
                if (starts)
                    before = keys[1].Frame;
                else if (ends)
                    after = keys[0].Frame;
            }
            else if (n == 4)
            {
                if (starts && ends)
                {
                    before = keys[1].Frame;
                    after = keys[2].Frame;
                }
                else if (starts)
                {
                    before = keys[3].Frame; // four keys that all sit at the start (a bounce)
                }
                else if (ends)
                {
                    after = keys[0].Frame;
                }
            }
            else if (starts && keys[2].Frame < duration * 0.6)
            {
                before = keys[2].Frame; // three keys that all sit at the start: an arrival with an overshoot
            }
            else if (ends && keys[0].Frame > duration * 0.4)
            {
                after = keys[0].Frame;
            }

            if (before > 0 || after < duration)
                letters |= param == "letterProgress";
            head = Math.Max(head, before);
            tailStart = Math.Min(tailStart, after);
        }

        // Never let the two markers run into each other
        head = Math.Clamp(head, 0, duration / 2);
        int tail = Math.Clamp(duration - tailStart, 0, duration / 2);
        return new Result(head, tail, letters);
    }

    public static string NameOf(bool atEnd, bool letters) => (letters ? "Letters " : "Text ") + (atEnd ? "Out" : "In");
}
