namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;
using System.IO;

/// <summary>
/// Turns a synthesized transition sound into a small 16-bit stereo 48 kHz WAV file in the temp folder, so the audio plan can play it through the SAME path as any clip
/// (<see cref="WavCache"/> maps it, the mixer and the export read it): nothing downstream knows these sounds are generated.
/// The file name holds everything the sound depends on (sound, length, accent, seed, algorithm version), so a sound is rendered once and reused by every plan build
/// after it, across runs too. Written to a temporary name and renamed, so a half-written file is never opened.
/// </summary>
internal static class TransitionSfxCache
{
    private static readonly object Gate = new();
    private static bool _trimmed;

    private static string Folder => Path.Combine(Path.GetTempPath(), "SparkyEdit", "Sfx");

    /// <summary>The WAV of this sound (made when it does not exist yet), or null when it could not be written (the transition is then silent).</summary>
    public static string? PathFor(string id, int frames, double accent, uint seed)
    {
        string name = $"{id}_{frames}_{(int)Math.Round(accent * 1000.0)}_{seed:X8}_v{TransitionSfxSynth.Version}.wav";
        lock (Gate)
        {
            try
            {
                string dir = Folder;
                Directory.CreateDirectory(dir);
                TrimOldFiles(dir);

                string path = Path.Combine(dir, name);
                if (File.Exists(path))
                    return path;

                float[] samples = TransitionSfxSynth.Render(id, frames, accent, seed);
                string temp = path + "." + Environment.ProcessId + ".tmp";
                WriteWav(temp, samples);
                File.Move(temp, path, overwrite: true);
                return path;
            }
            catch (Exception ex)
            {
                SparkyLogger.Log($"Transition sound '{id}' could not be made: {ex.Message}", "Audio");
                return null;
            }
        }
    }

    /// <summary>Once per run: sounds nobody has asked for in two weeks are deleted (a project reopened later simply renders them again).</summary>
    private static void TrimOldFiles(string dir)
    {
        if (_trimmed)
            return;
        _trimmed = true;
        try
        {
            DateTime limit = DateTime.UtcNow.AddDays(-14);
            foreach (string file in Directory.EnumerateFiles(dir, "*.wav"))
            {
                if (File.GetLastAccessTimeUtc(file) < limit && File.GetLastWriteTimeUtc(file) < limit)
                    File.Delete(file);
            }
        }
        catch
        {
            // housekeeping only
        }
    }

    private static void WriteWav(string path, float[] interleaved)
    {
        int frames = interleaved.Length / 2;
        int dataBytes = frames * 4;
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        using var w = new BinaryWriter(file, System.Text.Encoding.ASCII, leaveOpen: true);
        w.Write("RIFF"u8);
        w.Write((uint)(36 + dataBytes));
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16u);
        w.Write((ushort)1);
        w.Write((ushort)2);
        w.Write((uint)TransitionSfxSynth.Rate);
        w.Write((uint)(TransitionSfxSynth.Rate * 4));
        w.Write((ushort)4);
        w.Write((ushort)16);
        w.Write("data"u8);
        w.Write((uint)dataBytes);

        byte[] pcm = new byte[dataBytes];
        for (int i = 0; i < interleaved.Length; i++)
        {
            short v = (short)Math.Round(Math.Clamp(interleaved[i], -1f, 1f) * 32767f);
            pcm[i * 2] = (byte)(v & 0xFF);
            pcm[(i * 2) + 1] = (byte)((v >> 8) & 0xFF);
        }
        w.Write(pcm);
    }
}
