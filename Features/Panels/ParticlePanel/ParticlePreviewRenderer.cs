namespace SparkyEdit.ParticlePanel;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The pictures of the library's cards: a preset drawn by the REAL particle renderer (<see cref="ParticleRenderer"/>, the one the timeline uses for a 2D particle clip) at a moment of a
/// <see cref="Seconds"/> second window, laid over a soft dusk backdrop so dark smoke and bright sparks both read. The particle picture has straight alpha, the card wants an opaque one: the
/// two are blended here, on the CPU, so a card needs no GPU renderer and no hidden window.
/// <para>
/// Everything here is safe to call from any thread. The picture is 16 x 9 (the same shape as a clip), <see cref="Width"/> x <see cref="Height"/>, a little more than the card shows so it stays crisp
/// on a high-DPI screen. The pictures are a pure function of (preset, moment), so the "resting" picture of every card is kept (<see cref="Rest"/>) and a card that comes back is filled at once.
/// </para>
/// </summary>
public static class ParticlePreviewRenderer
{
    /// <summary>Size of a preview picture (BGRA, 16:9).</summary>
    public const int Width = 320;
    public const int Height = 180;

    /// <summary>Length of the window the pointer scrubs: far left of a card = second 0, far right = second <see cref="Seconds"/>.</summary>
    public const double Seconds = 5.0;

    /// <summary>The moment a card shows while the pointer is not on it. Not 0: an emitter that starts empty (no pre-warm) has nothing to show there.</summary>
    public const double Rest = 2.0;

    /// <summary>Scrubbing steps in frames of this rate (about 150 pictures per window): a pointer that stays between two steps asks for nothing new.</summary>
    private const double StepsPerSecond = 30.0;

    private const int MaxStills = 64;

    // Top and bottom of the backdrop (0xRRGGBB): a calm blue-grey dusk, neither black (dark smoke would vanish) nor bright (glows would wash out)
    private const int BackTop = 0x1E2633;
    private const int BackBottom = 0x4A576B;

    private static readonly object StillGate = new();
    private static readonly Dictionary<string, byte[]> Stills = new(StringComparer.Ordinal);

    // At most two previews are drawn at the same time: a panel that fills 20 cards must not swamp every core (the renderer is itself parallel)
    private static readonly SemaphoreSlim Slots = new(2, 2);

    /// <summary>The moment of the window the pointer's place stands for (0..1 across the card), snapped to a step.</summary>
    public static double SecondsAt(double progress)
    {
        double p = double.IsFinite(progress) ? Math.Clamp(progress, 0.0, 1.0) : 0.0;
        return Math.Round(p * Seconds * StepsPerSecond) / StepsPerSecond;
    }

    /// <summary>
    /// The preview of <paramref name="preset"/> at <paramref name="seconds"/> as an opaque BGRA picture of <see cref="Width"/> x <see cref="Height"/>. Drawn on a worker thread (the caller is not blocked), at most two
    /// at a time. The array belongs to the caller, except the picture of <see cref="Rest"/>, which is shared with the cache: never write into it.
    /// </summary>
    public static async Task<byte[]> RenderAsync(ParticlePreset preset, double seconds)
    {
        bool rest = Math.Abs(seconds - Rest) < 1e-6;
        string key = rest ? preset.Id + "\n" + preset.Settings.ToJson() : string.Empty;
        if (rest)
        {
            lock (StillGate)
            {
                if (Stills.TryGetValue(key, out byte[]? hit))
                    return hit;
            }
        }

        ParticleSettings settings = preset.Settings;
        byte[] picture;
        await Slots.WaitAsync().ConfigureAwait(false);
        try
        {
            picture = await Task.Run(() => Compose(settings, seconds)).ConfigureAwait(false);
        }
        finally
        {
            Slots.Release();
        }

        if (rest)
        {
            lock (StillGate)
            {
                if (Stills.Count >= MaxStills)
                    Stills.Clear();
                Stills[key] = picture;
            }
        }
        return picture;
    }

    /// <summary>Forgets the kept resting pictures (the presets were read again: a file may have changed).</summary>
    public static void ClearStills()
    {
        lock (StillGate)
            Stills.Clear();
    }

    private static byte[] Compose(ParticleSettings settings, double seconds)
    {
        // A preview is always drawn at its own size and with the preset's own seed: the same preset always looks the same
        byte[] particles = ParticleRenderer.Render(settings, seconds, Width, Height);

        byte[] result = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
        {
            double t = y / (double)(Height - 1);
            int bgR = Mix((BackTop >> 16) & 255, (BackBottom >> 16) & 255, t);
            int bgG = Mix((BackTop >> 8) & 255, (BackBottom >> 8) & 255, t);
            int bgB = Mix(BackTop & 255, BackBottom & 255, t);

            for (int x = 0; x < Width; x++)
            {
                int o = ((y * Width) + x) * 4;
                int a = particles[o + 3];
                if (a == 0)
                {
                    result[o] = (byte)bgB;
                    result[o + 1] = (byte)bgG;
                    result[o + 2] = (byte)bgR;
                }
                else
                {
                    int inv = 255 - a;
                    result[o] = (byte)(((particles[o] * a) + (bgB * inv) + 127) / 255);
                    result[o + 1] = (byte)(((particles[o + 1] * a) + (bgG * inv) + 127) / 255);
                    result[o + 2] = (byte)(((particles[o + 2] * a) + (bgR * inv) + 127) / 255);
                }
                result[o + 3] = 255;
            }
        }
        return result;
    }

    private static int Mix(int a, int b, double t) => (int)Math.Round(a + ((b - a) * t));
}
