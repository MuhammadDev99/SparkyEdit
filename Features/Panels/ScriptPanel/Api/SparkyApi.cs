namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

/// <summary>
/// The object a script talks to: <c>Sparky.Timeline</c>, <c>Sparky.Assets</c>, <c>Sparky.Effects</c>, <c>Sparky.Transitions</c>, <c>Sparky.Markers</c>, <c>Sparky.Tracks</c>, <c>Sparky.Motion</c>, <c>Sparky.Audio</c>.
/// <c>Sparky.Recipes</c>. Scripts also get a global <c>Log(...)</c>. Times are SECONDS, tracks are 0-based (0 = T1, the bottom track; higher = on top).
/// </summary>
public sealed class SparkyApi
{
    private readonly Action<string> _output;

    internal SparkyApi(Action<string> output, CancellationToken cancel)
    {
        _output = output;
        Cancel = cancel;
        Timeline = new TimelineApi();
        Assets = new AssetsApi();
        Effects = new EffectsApi();
        Recipes = new RecipesApi(Timeline);
        Transitions = new TransitionsApi(Recipes);
        Markers = new MarkersApi();
        Tracks = new TracksApi();
        Export = new ExportApi();
        Motion = new MotionApi(Timeline);
        Audio = new AudioBeatsApi();
        SharedTransforms = new SharedTransformsApi();
    }

    /// <summary>Cancelled when the user presses Stop. Long loops can check <c>Sparky.Cancel.IsCancellationRequested</c>; every API call checks it already.</summary>
    public CancellationToken Cancel { get; }

    public TimelineApi Timeline { get; }
    public AssetsApi Assets { get; }
    public EffectsApi Effects { get; }
    public TransitionsApi Transitions { get; }

    /// <summary>Ready-made multi step looks, each one undo step: <c>Sparky.Recipes.Disintegrate(clip, start, seconds, "dust" | "embers" | "sparks", direction)</c> and <c>Assemble(...)</c> (Stage 09, particles born from the clip's own picture).</summary>
    public RecipesApi Recipes { get; }
    public MarkersApi Markers { get; }
    public TracksApi Tracks { get; }
    public ExportApi Export { get; }

    /// <summary>Ready-made moves (PunchIn, PopIn, SlamIn, SlideIn/Out, WhipPan, FlashCut, ShakeOnBeats, SpeedRamp, Stagger, KineticWords).</summary>
    public MotionApi Motion { get; }

    /// <summary>The beats of the timeline's audio: <c>Sparky.Audio.Beats()</c>.</summary>
    public AudioBeatsApi Audio { get; }

    /// <summary>Shared transforms: one movement (position, rotation, scale, pivot) that several clips share, each keeping its own layer, blend and animation. <c>Sparky.SharedTransforms.Create("Frame group").Add(photo, label)</c>.</summary>
    public SharedTransformsApi SharedTransforms { get; }

    /// <summary>Writes a line to the Script panel's output.</summary>
    public void Log(object? message) => _output(Convert.ToString(message, CultureInfo.InvariantCulture) ?? string.Empty);

    /// <summary>A text snapshot of the project: timeline settings, tracks, every clip with its effects, markers, assets, transitions.</summary>
    public string Describe() => Ui.Run(Describer.Project);

    /// <summary>A text list of everything that exists: effects and their parameters, transitions, text presets, shapes, fonts.</summary>
    public string Catalog() => Ui.Run(Describer.Catalog);
}

/// <summary>What a script's top level sees: the <c>Sparky</c> object and <c>Log</c>.</summary>
public sealed class ScriptGlobals
{
    internal ScriptGlobals(SparkyApi sparky) => Sparky = sparky;

    public SparkyApi Sparky { get; }

    public void Log(object? message) => Sparky.Log(message);
}

internal static class ApiUtil
{
    /// <summary>Frame rate of the active timeline (nominal: 23.976 counts as 24, 29.97 as 30). UI thread only.</summary>
    public static double Fps()
    {
        double fps = TimelineEditor.Timeline.GetActive().FrameRate.ToFps();
        return fps > 0 ? fps : 30.0;
    }

    /// <summary>Seconds to whole frames of the active timeline (rounded). UI thread only.</summary>
    public static int ToFrames(double seconds)
    {
        if (!double.IsFinite(seconds))
            throw new ArgumentException("A time must be a finite number of seconds.");
        return (int)Math.Round(seconds * Fps());
    }

    /// <summary>Lower-case, letters and digits only: "Field of View" == "fieldofview" == "field-of-view".</summary>
    public static string Norm(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return string.Empty;
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static string List(IEnumerable<string> items, int max = 40)
    {
        var all = new List<string>(items);
        if (all.Count <= max)
            return string.Join(", ", all);
        return string.Join(", ", all.GetRange(0, max)) + $", ... ({all.Count - max} more)";
    }

    /// <summary>"#RRGGBB" or "#RRGGBBAA" (sRGB, like CSS) to linear-light RGBA, which is what colour parameters store.</summary>
    public static double[] HexToLinear(string hex)
    {
        string h = hex.Trim().TrimStart('#');
        if (h.Length == 3)
            h = string.Concat(h[0], h[0], h[1], h[1], h[2], h[2]);
        if ((h.Length != 6 && h.Length != 8) || !uint.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v))
            throw new ArgumentException($"'{hex}' is not a colour. Use \"#RRGGBB\" or \"#RRGGBBAA\", e.g. \"#ff8800\".");

        double r, g, b, a = 1.0;
        if (h.Length == 6)
        {
            r = ((v >> 16) & 0xFF) / 255.0;
            g = ((v >> 8) & 0xFF) / 255.0;
            b = (v & 0xFF) / 255.0;
        }
        else
        {
            r = ((v >> 24) & 0xFF) / 255.0;
            g = ((v >> 16) & 0xFF) / 255.0;
            b = ((v >> 8) & 0xFF) / 255.0;
            a = (v & 0xFF) / 255.0;
        }
        return [ToLinear(r), ToLinear(g), ToLinear(b), a];
    }

    /// <summary>"#RRGGBB" or "#RRGGBBAA" to a 0xAARRGGBB value (what a text asset stores).</summary>
    public static uint HexToArgb(string hex)
    {
        string h = hex.Trim().TrimStart('#');
        if (h.Length == 3)
            h = string.Concat(h[0], h[0], h[1], h[1], h[2], h[2]);
        if ((h.Length != 6 && h.Length != 8) || !uint.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v))
            throw new ArgumentException($"'{hex}' is not a colour. Use \"#RRGGBB\" or \"#RRGGBBAA\", e.g. \"#ff8800\".");
        return h.Length == 6 ? 0xFF000000u | v : ((v & 0xFFu) << 24) | (v >> 8);
    }

    public static string LinearToHex(double r, double g, double b)
    {
        static int B(double c) => (int)Math.Round(Math.Clamp(FromLinear(c), 0, 1) * 255.0);
        return $"#{B(r):x2}{B(g):x2}{B(b):x2}";
    }

    private static double ToLinear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static double FromLinear(double c) => c <= 0.0031308 ? c * 12.92 : (1.055 * Math.Pow(c, 1.0 / 2.4)) - 0.055;
}
