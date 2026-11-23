namespace SparkyEdit.ScriptPanel.Api;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// <c>Sparky.Motion</c>: ready-made animation moves. Each one writes the keyframes, the eases and the overshoot for you, so a script says WHAT happens
/// (<c>PunchIn</c>, <c>WhipPan</c>, <c>ShakeOnBeats</c> ...) instead of working out keys.
/// <para>
/// <b>Times are TIMELINE seconds</b> (the same as <c>clip.Start</c> and the beat times of <c>Sparky.Audio.Beats()</c>), not seconds from the clip start like <c>Key</c>.
/// A move has to fit inside its clip, otherwise it throws and says by how much. Every move starts from the value the clip has at that moment and comes back to it,
/// so moves can be stacked on one clip and used on a clip that is already animated. They work on picture clips (video, image, text, 3D, vector, sequence); not on audio.
/// </para>
/// The keyframe maths is in <see cref="MotionMath"/> (and <c>Dev/Reference/motion_ref.py</c>); this class reads the clip, calls the maths and writes the result.
/// </summary>
public sealed class MotionApi
{
    private readonly TimelineApi _timeline;

    internal MotionApi(TimelineApi timeline) => _timeline = timeline;

    // ---------------------------------------------------------------- one clip, one hit

    /// <summary>
    /// A quick zoom hit: the clip's scale jumps to <paramref name="amount"/> times its current size and eases back, starting at <paramref name="at"/> (timeline seconds).
    /// 1.1 is subtle, 1.15 a clear punch, 1.4 aggressive. <paramref name="settle"/> false = it stays zoomed (a hard punch-in). Needs about 0.2 to 0.4 s.
    /// </summary>
    public ClipHandle PunchIn(ClipHandle clip, double at, double amount = 1.15, double duration = 0.25, bool settle = true)
    {
        Prepare(clip, "PunchIn", at, duration, out double fps, out double local);
        double[] scale = Base(clip, "transform", "scale", local);
        return Run(clip, () => MotionMath.PunchIn(scale, local, amount, duration, settle, fps));
    }

    /// <summary>
    /// Pops the clip in: scale 0 to full size with a small overshoot while it fades up. <paramref name="at"/> is where it starts (default: the clip's own start).
    /// The clip is invisible before that moment. Good for text and stickers, 0.3 to 0.5 s.
    /// </summary>
    public ClipHandle PopIn(ClipHandle clip, double? at = null, double duration = 0.4)
    {
        double start = at ?? clip.Start;
        Prepare(clip, "PopIn", start, duration, out double fps, out double local);
        double[] scale = Base(clip, "transform", "scale", local);
        double opacity = Base(clip, "opacity", "opacity", local)[0];
        return Run(clip, () => MotionMath.PopIn(scale, opacity, local, duration, fps));
    }

    /// <summary>
    /// A hard entrance: the clip starts <paramref name="from"/> times too big and slams down to its size (outExpo) while it appears. 1.6 is a clear slam. 0.15 to 0.3 s.
    /// <paramref name="at"/> defaults to the clip's start.
    /// </summary>
    public ClipHandle SlamIn(ClipHandle clip, double? at = null, double from = 1.6, double duration = 0.2)
    {
        double start = at ?? clip.Start;
        Prepare(clip, "SlamIn", start, duration, out double fps, out double local);
        double[] scale = Base(clip, "transform", "scale", local);
        double opacity = Base(clip, "opacity", "opacity", local)[0];
        return Run(clip, () => MotionMath.SlamIn(scale, opacity, local, from, duration, fps));
    }

    /// <summary>
    /// Slides the clip in from a side (<paramref name="from"/>: "left", "right", "top" or "bottom") to where it is now. <paramref name="distance"/> is in percent of the
    /// picture (110 = fully off screen for a full-frame clip; a small text needs less). <paramref name="ease"/> default outCubic (any name from the Easing section).
    /// <paramref name="at"/> defaults to the clip's start. Before it, the clip waits off screen.
    /// </summary>
    public ClipHandle SlideIn(ClipHandle clip, string from = "left", double? at = null, double duration = 0.5, double distance = 110, string? ease = null)
    {
        double start = at ?? clip.Start;
        Prepare(clip, "SlideIn", start, duration, out double fps, out double local);
        double[] pos = Base(clip, "transform", "position", local);
        return Run(clip, () => MotionMath.Slide(true, pos, local, duration, from, distance, ease, fps));
    }

    /// <summary>Slides the clip out to a side (<paramref name="to"/>), ease default inCubic. <paramref name="at"/> defaults to so that it ends at the clip's end. After it the clip stays off screen.</summary>
    public ClipHandle SlideOut(ClipHandle clip, string to = "left", double? at = null, double duration = 0.5, double distance = 110, string? ease = null)
    {
        double start = at ?? (clip.End - duration);
        Prepare(clip, "SlideOut", start, duration, out double fps, out double local);
        double[] pos = Base(clip, "transform", "position", local);
        return Run(clip, () => MotionMath.Slide(false, pos, local, duration, to, distance, ease, fps));
    }

    /// <summary>
    /// A whip pan: a very fast slide with a motion-blur smear, the classic cut between two shots. <paramref name="entering"/> true: the clip whips IN from
    /// <paramref name="direction"/> (default at its start); false: it whips OUT toward it (default so that it ends at the clip's end). Use an out and an in of
    /// two touching clips (the in one on a higher track) for the cut. <paramref name="blur"/> 0 to 100 (40 = strong). 0.2 to 0.35 s.
    /// </summary>
    public ClipHandle WhipPan(ClipHandle clip, string direction = "left", bool entering = true, double? at = null, double duration = 0.3, double distance = 110, double blur = 40)
    {
        double start = at ?? (entering ? clip.Start : clip.End - duration);
        Prepare(clip, "WhipPan", start, duration, out double fps, out double local);
        double[] pos = Base(clip, "transform", "position", local);
        return Run(clip, () => MotionMath.WhipPan(entering, pos, local, duration, direction, distance, blur, fps));
    }

    /// <summary>
    /// A flash of colour over the clip: it jumps to <paramref name="peak"/> (0 to 1) in two frames and fades out over <paramref name="duration"/> (at least 4 frames).
    /// Put it on the INCOMING clip at its start for a flash cut. Uses the "Solid Color" effect (one of the clip's 4 shader effects).
    /// </summary>
    public ClipHandle FlashCut(ClipHandle clip, double at, double duration = 0.2, string color = "#ffffff", double peak = 1.0)
    {
        Prepare(clip, "FlashCut", at, duration, out double fps, out double local);
        double[] rgb = ApiUtil.HexToLinear(color);
        return Run(clip, () => MotionMath.Flash(local, duration, rgb, peak, fps));
    }

    // ---------------------------------------------------------------- beats

    /// <summary>
    /// Shakes the clip on every time in <paramref name="beats"/> (timeline seconds, for example <c>grid.Times</c> or <c>grid.Every(2)</c>): each hit lands one frame after the beat,
    /// rattles back and forth and settles exactly where the clip was, in at most <paramref name="duration"/> (cut short by the next beat). <paramref name="amount"/> is in percent
    /// of the picture (1.5 = clear, 4 = violent), <paramref name="rotate"/> adds a twist in degrees (0 = none). The same <paramref name="seed"/> gives the same shake.
    /// Beats outside the clip are ignored. Returns how many shakes were written (0 means no beat fell inside the clip).
    /// </summary>
    public int ShakeOnBeats(ClipHandle clip, IEnumerable<double> beats, double amount = 1.5, double duration = 0.2, double rotate = 0, int seed = 1)
    {
        if (beats == null)
            throw new ArgumentNullException(nameof(beats));
        RequirePicture(clip, "ShakeOnBeats");
        if (!double.IsFinite(amount) || amount <= 0)
            throw new ArgumentException("ShakeOnBeats: amount is a percent of the picture above 0 (1.5 = clear, 4 = violent).");
        if (!double.IsFinite(rotate) || rotate < 0)
            throw new ArgumentException("ShakeOnBeats: rotate is a number of degrees, 0 or more.");
        if (seed < 0)
            throw new ArgumentException("ShakeOnBeats: seed is 0 or more.");

        double fps = Fps();
        double tolerance = 0.25 / fps;
        List<double> local = beats
            .Where(double.IsFinite)
            .Select(b => b - clip.Start)
            .Where(l => l >= -tolerance && l < clip.Duration)
            .Select(l => Math.Max(0.0, l))
            .Distinct()
            .OrderBy(l => l)
            .ToList();

        int applied = 0;
        for (int i = 0; i < local.Count; i++)
        {
            double t = local[i];
            double? gap = i + 1 < local.Count ? local[i + 1] - t : null;
            double[] pos = Base(clip, "transform", "position", t);
            double[] rot = Base(clip, "transform", "rotation", t);
            MotionPlan? plan = MotionMath.Shake(pos, rot, t, duration, amount, rotate, seed, i, fps, clip.Duration, gap);
            if (plan == null)
                continue;
            Apply(clip, plan);
            applied++;
        }
        return applied;
    }

    // ---------------------------------------------------------------- speed

    /// <summary>
    /// A speed ramp on a video clip: from <paramref name="at"/> for <paramref name="duration"/> seconds of the clip (timeline seconds, measured before the change) the speed
    /// glides to <paramref name="speed"/> in the middle and back to normal (0.25 = quarter speed slow motion, 2.5 = a fast burst). The clip is cut into <paramref name="steps"/>
    /// pieces (3 to 12, fewer for a short ramp) that each get their own speed, so it is a staircase of speeds, not a smooth curve; 6 or more looks smooth.
    /// <b>This changes the length of the clip</b> (slow motion makes the section longer) and everything behind it on the track moves: read the clips again afterwards
    /// (<c>Sparky.Timeline.Clip(id)</c>), and do the ramp BEFORE placing things behind it. Returns the pieces in order.
    /// </summary>
    public IReadOnlyList<ClipHandle> SpeedRamp(ClipHandle clip, double at, double duration, double speed = 0.25, int steps = 6)
    {
        if (clip == null)
            throw new ArgumentNullException(nameof(clip));
        if (clip.Type != "Video")
            throw new InvalidOperationException($"SpeedRamp: only works on a Video clip (clip #{clip.Id} is {clip.Type}).");

        double fps = Fps();
        (int n, double[] factors) = MotionMath.Ramp(duration, speed, steps, fps);
        double tolerance = 0.25 / fps;
        if (at < clip.Start - tolerance || at + duration > clip.End + tolerance)
            throw new ArgumentOutOfRangeException(nameof(at), $"SpeedRamp: {at:0.###}s to {at + duration:0.###}s is not inside clip #{clip.Id} ({clip.Start:0.###}s to {clip.End:0.###}s). Times are TIMELINE seconds.");

        double[] bounds = MotionMath.RampBounds(at, duration, n);
        int startFrame = MotionMath.Frames(at, fps);
        ClipHandle current = clip;
        if (startFrame > clip.StartFrame)
            current = clip.Split(at); // the right part starts at `at`

        var pieces = new List<ClipHandle>(n);
        for (int i = 1; i <= n; i++)
        {
            int boundFrame = MotionMath.Frames(bounds[i], fps);
            if (boundFrame >= current.EndFrame)
            {
                pieces.Add(current); // the ramp runs to the end of the clip: nothing to cut off
                break;
            }
            ClipHandle right = current.Split(bounds[i]);
            pieces.Add(current);
            current = right;
        }

        // All cuts first (their times are the ones measured before any speed changed), then the speeds, left to right
        for (int i = 0; i < pieces.Count; i++)
            pieces[i].SetSpeed(pieces[i].Speed * factors[i], pieces[i].Reversed);
        return pieces;
    }

    // ---------------------------------------------------------------- many clips

    /// <summary>
    /// Runs a move on several clips one after another with a delay: <c>Sparky.Motion.Stagger(words, 1.0, 0.08, (c, t) => Sparky.Motion.PopIn(c, t))</c>.
    /// <paramref name="motion"/> gets each clip and ITS start time in timeline seconds (<paramref name="start"/> + place * <paramref name="step"/>).
    /// <paramref name="order"/>: "forward", "reverse", "center" (middle first) or "edges" (outside first). 0.05 to 0.12 s per clip reads as one wave.
    /// Returns the time each clip got.
    /// </summary>
    public IReadOnlyList<double> Stagger(IEnumerable<ClipHandle> clips, double start, double step, Action<ClipHandle, double> motion, string order = "forward")
    {
        if (clips == null)
            throw new ArgumentNullException(nameof(clips));
        if (motion == null)
            throw new ArgumentNullException(nameof(motion));

        List<ClipHandle> list = clips.ToList();
        double[] times = MotionMath.StaggerTimes(list.Count, start, step, order);
        for (int i = 0; i < list.Count; i++)
            motion(list[i], times[i]);
        return times;
    }

    /// <summary>
    /// Kinetic text: one word at a time in the middle of the picture, each popping in on its time and staying until the next word (the last until <paramref name="end"/>).
    /// <paramref name="times"/> are timeline seconds, usually beats: <c>KineticWords(words, beats.Every(2).Take(words.Length).ToList(), end)</c>.
    /// <paramref name="style"/>: "pop" (overshoot, default) or "slam" (comes in big and hits). Words whose slot is under 3 frames are skipped.
    /// Returns the text clips (all on one track).
    /// </summary>
    public IReadOnlyList<ClipHandle> KineticWords(IReadOnlyList<string> words, IReadOnlyList<double> times, double end, double size = 160, string color = "#ffffff",
        bool bold = true, string? font = null, string style = "pop", double? outlineWidth = null, string? outlineColor = null, bool shadow = true)
    {
        if (words == null || times == null)
            throw new ArgumentNullException(words == null ? nameof(words) : nameof(times));
        if (words.Count != times.Count)
            throw new ArgumentException($"KineticWords: {words.Count} word(s) but {times.Count} time(s): give one time per word.");

        string key = new((style ?? string.Empty).ToLowerInvariant().Where(char.IsLetter).ToArray());
        if (key is not ("pop" or "slam"))
            throw new ArgumentException($"KineticWords: unknown style '{style}'. Use pop or slam.");

        double fps = Fps();
        List<(int Index, double Start, double Duration)> slots = MotionMath.WordSlots(times, end, fps);
        var clips = new List<ClipHandle>(slots.Count);
        int track = -1;
        foreach ((int index, double start, double duration) in slots)
        {
            ClipHandle word = _timeline.AddText(words[index], start, duration, track, size, color, bold, "Center", font, outlineWidth, outlineColor, shadow);
            track = word.Track;
            double entrance = Math.Min(key == "pop" ? 0.35 : 0.2, duration * 0.8);
            if (key == "pop")
                PopIn(word, word.Start, entrance);
            else
                SlamIn(word, word.Start, 1.6, entrance);
            clips.Add(word);
        }
        return clips;
    }

    // ---------------------------------------------------------------- internals

    private static double Fps() => Ui.Run(() => ApiUtil.Fps());

    private static void RequirePicture(ClipHandle clip, string name)
    {
        if (clip == null)
            throw new ArgumentNullException(nameof(clip));
        if (clip.Type == "Audio")
            throw new InvalidOperationException($"{name}: works on picture clips (video, image, text, 3D ...); clip #{clip.Id} is Audio.");
    }

    /// <summary>Checks the clip and that [at, at + duration] lies inside it; gives the frame rate and the start in seconds from the START OF THE CLIP.</summary>
    private static void Prepare(ClipHandle clip, string name, double at, double duration, out double fps, out double local)
    {
        RequirePicture(clip, name);
        if (!double.IsFinite(at) || !double.IsFinite(duration) || duration <= 0)
            throw new ArgumentException($"{name}: at and duration have to be numbers of seconds, duration above 0.");

        fps = Fps();
        double tolerance = 0.25 / fps;
        local = at - clip.Start;
        if (local < -tolerance || local + duration > clip.Duration + tolerance)
            throw new ArgumentOutOfRangeException(nameof(at), $"{name}: {at:0.###}s to {at + duration:0.###}s is not inside clip #{clip.Id} ({clip.Start:0.###}s to {clip.End:0.###}s). Times are TIMELINE seconds; shorten the duration or move the time.");
        local = Math.Max(0.0, local);
    }

    /// <summary>The value of a parameter at <paramref name="local"/> seconds from the start of the clip, one number per component.</summary>
    private static double[] Base(ClipHandle clip, string effect, string param, double local) => clip.Effect(effect).Get(param, local);

    private static ClipHandle Run(ClipHandle clip, Func<MotionPlan> plan)
    {
        try
        {
            Apply(clip, plan());
        }
        catch (MotionException e)
        {
            throw new ArgumentException(e.Message);
        }
        return clip;
    }

    private static void Apply(ClipHandle clip, MotionPlan plan)
    {
        foreach (MotionSet set in plan.Sets)
            clip.Effect(set.Effect).Set(set.Param, set.Values);
        foreach (MotionMove move in plan.Moves)
            clip.Effect(move.Effect).Animate(move.Param, move.T0, move.From, move.T1, move.To, move.Ease);
        foreach (MotionRun run in plan.Runs)
            clip.Effect(run.Effect).KeyRun(run.Param, run.Times, run.Values);
    }
}
