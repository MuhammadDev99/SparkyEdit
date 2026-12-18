namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

// Conformed WAV (48 kHz stereo s16) and waveform peaks, one pair per audio track.
internal sealed partial class CacheJob
{
    private async Task MakeAudioAsync(IReadOnlyList<JsonObject> audioStreams)
    {
        string source = _primary.FullPath;
        int baseAudioPct = (int)(_wVideo * 100);
        double pctPerTrack = _wAudio * 100 / audioStreams.Count;

        for (int idx = 0; idx < audioStreams.Count; idx++)
        {
            long tAudio = Stopwatch.GetTimestamp();
            string streamIndex = CacheProbe.Str(audioStreams[idx]["index"]) ?? "0";
            string aOut = Path.Combine(_cacheRoot, "Audio", $"{_contentHash}_{idx}.wav");
            string pOut = Path.Combine(_cacheRoot, "Peaks", $"{_contentHash}_{idx}.peak");
            double trackStartPct = baseAudioPct + idx * pctPerTrack;
            int track = idx;

            void OnAudioProgress(int stagePct)
            {
                int overall = Math.Min(80, (int)(trackStartPct + (stagePct * 0.70 / 100.0) * pctPerTrack));
                Progress($"AudioTrack_{track}", stagePct, overall);
            }

            void OnPeakProgress(int stagePct)
            {
                int overall = Math.Min(80, (int)(trackStartPct + ((70.0 + stagePct * 0.30) / 100.0) * pctPerTrack));
                Progress($"Peaks_{track}", stagePct, overall);
            }

            // --- conformed WAV
            bool wavOk = IsWavReusable(aOut);
            string wavError = string.Empty;
            if (wavOk)
            {
                OnAudioProgress(100);
            }
            else
            {
                string aTmp = CacheFiles.PartialPath(aOut);
                _scratch.Add(aTmp);
                string[] head = { "-y", "-i", source, "-map", "0:" + streamIndex, "-vn" };
                var attempts = new List<string[]>
                {
                    // pad leading silence so audio that starts later than video stays in sync; RF64 past 4 GB
                    Join(head, new[] { "-af", "aresample=async=1:first_pts=0", "-acodec", "pcm_s16le", "-ar", "48000", "-ac", "2", "-rf64", "auto", aTmp }),
                    Join(head, new[] { "-acodec", "pcm_s16le", "-ar", "48000", "-ac", "2", aTmp }),
                };

                foreach (string[] args in attempts)
                {
                    CacheFiles.Discard(aTmp);
                    (wavOk, wavError) = await FfmpegTools.RunAsync(args, _totalDuration, OnAudioProgress, _ct);
                    if (wavOk && CacheFiles.FileOk(aTmp))
                    {
                        await CacheFiles.CommitAsync(aTmp, aOut, _ct);
                        break;
                    }
                    wavOk = false;
                }
            }

            if (!wavOk)
            {
                if (_isAudio)
                    throw new CacheJobException($"Audio could not be converted. {wavError}");
                Warn($"Audio track {idx} was skipped: {wavError}");
                continue;
            }

            _timings[$"AudioTrack_{idx}"] = CacheMetadata.RoundSeconds(Since(tAudio));
            Progress($"AudioTrack_{idx}", 100, (int)(trackStartPct + 0.70 * pctPerTrack));

            // --- peaks
            long tPeaks = Stopwatch.GetTimestamp();
            bool peaksOk;
            string peaksError = string.Empty;
            if (!_force && CachePeaks.IsCurrent(pOut))
            {
                peaksOk = true;
                OnPeakProgress(100);
            }
            else
            {
                (peaksOk, peaksError) = await CachePeaks.GenerateAsync(aOut, pOut, _totalDuration, OnPeakProgress, _ct);
            }
            _timings[$"Peaks_{idx}"] = CacheMetadata.RoundSeconds(Since(tPeaks));
            Progress($"Peaks_{idx}", 100, (int)(trackStartPct + pctPerTrack));

            if (!peaksOk)
                Warn($"Waveform for audio track {idx} could not be created: {peaksError}");

            _artifacts.AudioTracks.Add(aOut);
            _artifacts.PeakTracks.Add(peaksOk ? pOut : string.Empty); // keep index-aligned with AudioTracks
        }

        if (_isAudio && _artifacts.AudioTracks.Count == 0)
            throw new CacheJobException("No audio track could be converted.");
    }

    /// <summary>A WAV is raw PCM, so its real length follows exactly from its size on disk.</summary>
    private bool IsWavReusable(string path)
    {
        if (_force || _totalDuration <= 0 || !CacheFiles.FileOk(path))
            return false;
        double real = new FileInfo(path).Length / (double)(CachePeaks.SampleRate * CachePeaks.Channels * 2);
        return Math.Abs(real - _totalDuration) <= Math.Max(1.0, 0.01 * _totalDuration);
    }
}
