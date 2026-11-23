namespace SparkyEdit.Mcp;

using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Threading;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlMarker = global::SparkyEdit.TimelinePanel.Core.Marker;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>The audible timeline as one mono signal.</summary>
internal sealed record MixdownResult(float[] Mono, int SampleRate, double StartSeconds);

/// <summary>What <see cref="AudioHooks.PlanMixdown"/> read from the editor.</summary>
internal sealed record MixdownPlan(AudioPlan Plan, long N0, long N1, double StartSeconds);

/// <summary>
/// Where the beat tools touch the editor. Audio is read like the <c>listen</c> tool does (AudioMixdown), in two steps:
///   1. <see cref="PlanMixdown"/>   UI thread (reads the editor's lists).
///   2. <see cref="RenderMixdown"/> any other thread (waits for 3D speakers, takes a while).
/// </summary>
internal static class AudioHooks
{
    private const int Decimate = 2; // 48 kHz / 2 = 24 kHz mono

    public static MixdownPlan? PlanMixdown(double startSeconds, double endSeconds)
    {
        TlTimeline? tl = TimelineContext.Instance.ActiveTimeline;
        if (tl == null)
            throw new InvalidOperationException("No project is open in the editor.");

        double fps = tl.FrameRate.ToFps();
        if (fps <= 0)
            fps = 30.0;
        int startFrame = Math.Max(0, (int)Math.Round(startSeconds * fps));
        int endFrame = Math.Max(startFrame + 1, (int)Math.Round(endSeconds * fps));

        (long n0, long n1) = AudioMixdown.SampleRange(tl, startFrame, endFrame);
        AudioPlan? plan = AudioMixdown.Plan(tl, n0, n1, transitionSounds: false); // beat tools listen to the music, not the transition effects
        return plan == null ? null : new MixdownPlan(plan, n0, n1, startFrame / fps);
    }

    public static MixdownResult RenderMixdown(MixdownPlan plan, CancellationToken ct)
    {
        float[] mono = AudioMixdown.RenderMono(plan.Plan, plan.N0, plan.N1, Decimate, ct);
        return new MixdownResult(mono, AudioMixdown.SampleRate / Decimate, plan.StartSeconds);
    }

    /// <summary>UI thread. One marker per time; MarkerOperations.Add makes the batch ONE undo step.</summary>
    public static int AddMarkers(IReadOnlyList<double> seconds, string label)
    {
        var markers = new List<TlMarker>(seconds.Count);
        foreach (double t in seconds)
        {
            int frame = ApiUtil.ToFrames(t);
            if (frame >= 0)
                markers.Add(new TlMarker { Start = frame, Name = label ?? string.Empty, Color = LabelColor.Green });
        }
        if (markers.Count == 0)
            return 0;
        TimelineEditor.Markers.Add(markers);
        return markers.Count;
    }

    /// <summary>UI thread. End of the last clip in seconds (0 for an empty timeline).</summary>
    public static double TimelineEndSeconds()
    {
        int end = 0;
        foreach (TlClip clip in TimelineEditor.Clips.GetAll())
            end = Math.Max(end, clip.End);
        return end / ApiUtil.Fps();
    }
}
