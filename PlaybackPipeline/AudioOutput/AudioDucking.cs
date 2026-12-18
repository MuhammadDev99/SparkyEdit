namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;

/// <summary>
/// Deterministic envelope-follower sidechain ducker (e.g. ducks music underneath dialogue).
/// </summary>
internal static class SidechainDucker
{
    public static void Apply(
        ReadOnlySpan<float> keyInterleaved,
        Span<float> targetInterleaved,
        int sampleRate,
        float thresholdDb = -24f,
        float duckDb = -12f,
        float attackMs = 15f,
        float releaseMs = 200f)
    {
        int frames = Math.Min(keyInterleaved.Length, targetInterleaved.Length) / 2;
        if (frames <= 0 || sampleRate <= 0)
            return;

        float threshLin = MathF.Pow(10f, thresholdDb / 20f);
        float duckGain = MathF.Pow(10f, Math.Min(0f, duckDb) / 20f);
        float attackCoeff = MathF.Exp(-1f / (Math.Max(0.5f, attackMs) * 0.001f * sampleRate));
        float releaseCoeff = MathF.Exp(-1f / (Math.Max(1f, releaseMs) * 0.001f * sampleRate));

        float env = 0f;
        float gain = 1f;

        for (int i = 0; i < frames; i++)
        {
            float key = MathF.Max(MathF.Abs(keyInterleaved[i * 2]), MathF.Abs(keyInterleaved[i * 2 + 1]));
            float c = key > env ? attackCoeff : releaseCoeff;
            env = c * env + (1f - c) * key;

            float targetGain = env > threshLin ? duckGain : 1f;
            float gc = targetGain < gain ? attackCoeff : releaseCoeff;
            gain = gc * gain + (1f - gc) * targetGain;

            targetInterleaved[i * 2] *= gain;
            targetInterleaved[i * 2 + 1] *= gain;
        }
    }
}
