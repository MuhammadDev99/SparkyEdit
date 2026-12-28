namespace SparkyEdit.Features;

using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Exports a range of the timeline as a single mixed audio file (WAV 16-bit, WAV 24-bit, MP3, FLAC, or AAC/M4A).
/// Planning runs on the UI thread via <see cref="AudioMixdown.Plan"/>; mixing and optional ffmpeg encoding run off the UI thread.
/// Output is written to a sibling temp file and moved into place on success so cancelling or failing never corrupts an existing file.
/// </summary>
internal static class AudioRangeExport
{
    /// <summary>UI thread for validation and planning; runs file I/O and encoding on a background thread.</summary>
    public static Task<ExportResult> RunAsync(
        Timeline timeline,
        int startFrame,
        int endFrame,
        ExportAudioFormat format,
        int audioBitrateKbps,
        string finalPath,
        Action<double, string> report,
        CancellationToken ct)
    {
        if (endFrame <= startFrame)
            return Task.FromResult(Fail("The range to export is empty."));

        string? ffmpeg = null;
        if (ExportAudioFormats.NeedsFfmpeg(format))
        {
            ffmpeg = FfmpegTools.Find("ffmpeg");
            if (ffmpeg == null)
                return Task.FromResult(Fail("ffmpeg was not found (it has to be next to SparkyEdit or on PATH)."));
        }

        (long n0, long n1) = AudioMixdown.SampleRange(timeline, startFrame, endFrame);
        AudioPlan? plan = AudioMixdown.Plan(timeline, n0, n1);
        if (plan == null)
            return Task.FromResult(Fail("There is no audio in the selected range (no audio clips, or all tracks/clips in range are muted)."));

        PlaybackManager.Instance.StopPlayback();

        string ext = ExportAudioFormats.Extension(format);
        string partPath = Path.ChangeExtension(finalPath, ".exporting" + ext);
        bool needsFfmpeg = ExportAudioFormats.NeedsFfmpeg(format);

        return Task.Run(async () =>
        {
            Stopwatch clock = Stopwatch.StartNew();
            string? tempWav = null;
            Process? process = null;
            FfmpegTools.StderrTail? stderr = null;
            try
            {
                string? parent = Path.GetDirectoryName(Path.GetFullPath(finalPath));
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                if (!needsFfmpeg)
                {
                    AudioMixdown.WavFormat wavFmt = format == ExportAudioFormat.Wav24
                        ? AudioMixdown.WavFormat.Pcm24
                        : AudioMixdown.WavFormat.Pcm16;
                    AudioMixdown.WriteWav(plan, n0, n1, partPath, f => report(f, "Mixing the audio"), ct, wavFmt);
                }
                else
                {
                    tempWav = Path.Combine(Path.GetTempPath(), "SparkyEdit-audio-export-" + Guid.NewGuid().ToString("N") + ".wav");
                    AudioMixdown.WriteWav(plan, n0, n1, tempWav, f => report(f * 0.75, "Mixing the audio"), ct, AudioMixdown.WavFormat.Pcm24);

                    ct.ThrowIfCancellationRequested();
                    report(0.80, "Encoding audio");

                    ProcessStartInfo info = FfmpegTools.CreateStartInfo(
                        "ffmpeg",
                        ExportAudioFormats.Arguments(format, tempWav, partPath, audioBitrateKbps),
                        binaryStdout: false,
                        exe: ffmpeg);
                    process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg could not be started.");
                    stderr = new FfmpegTools.StderrTail(process.StandardError);
                    await process.WaitForExitAsync(ct);

                    string tail = await Task.Run(stderr.Text);
                    if (process.ExitCode != 0)
                    {
                        TryDelete(partPath);
                        return Fail("ffmpeg stopped with code " + process.ExitCode + (tail.Length > 0 ? ": " + tail : "."));
                    }
                }

                File.Move(partPath, finalPath, overwrite: true);
                report(1.0, "Done");
                return new ExportResult(ExportOutcome.Done, $"Exported {Path.GetFileName(finalPath)} in {ExportJob.FormatDuration(clock.Elapsed)}.", finalPath);
            }
            catch (OperationCanceledException)
            {
                if (process != null)
                    FfmpegTools.Kill(process);
                TryDelete(partPath);
                return new ExportResult(ExportOutcome.Cancelled, "Export cancelled.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (process != null)
                    FfmpegTools.Kill(process);
                TryDelete(partPath);
                string tail = stderr != null ? await Task.Run(stderr.Text) : string.Empty;
                return Fail("Could not export audio: " + ex.Message + (tail.Length > 0 ? " ffmpeg said: " + tail : string.Empty));
            }
            finally
            {
                process?.Dispose();
                TryDelete(tempWav);
            }
        }, CancellationToken.None);
    }

    private static void TryDelete(string? path)
    {
        if (path == null)
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // temp or partial file
        }
    }

    private static ExportResult Fail(string message) => new(ExportOutcome.Failed, message);
}
