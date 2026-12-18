namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

/// <summary>One file as the generator knows it.</summary>
/// <param name="FullPath">Canonical full path (see <see cref="CacheFiles.CanonicalPath"/>).</param>
/// <param name="Source">The path exactly as the caller passed it in.</param>
/// <param name="Id">The per-file id (<see cref="CacheHash.FileId"/>).</param>
internal sealed record CacheTarget(string FullPath, string Source, string Id)
{
    public string Name => Path.GetFileName(FullPath);
}

/// <summary>
/// Makes everything the editor needs for one media file (and, through <c>duplicates</c>, for every other file with the same content):
/// video proxy, conformed audio, waveform peaks, image proxy, filmstrip, posters, then the metadata JSON last. A file is only reported
/// complete when everything the editor needs for it exists. Otherwise exactly one error event per file is sent and no metadata is
/// written. Optional artifacts (filmstrip, posters, one broken audio track) degrade to a warning.
/// The stages live in Cache.Video.cs, Cache.Audio.cs and Cache.Filmstrip.cs.
/// </summary>
internal sealed partial class CacheJob
{
    private readonly CacheTarget _primary;
    private readonly IReadOnlyList<CacheTarget> _duplicates;
    private readonly string _contentHash;
    private readonly string _cacheRoot;
    private readonly bool _force;
    private readonly Action<CacheEvent> _emit;
    private readonly CancellationToken _ct;

    /// <summary>Temp files and folders to remove no matter how the job ends.</summary>
    private readonly List<string> _scratch = new();
    private readonly JsonObject _timings = new();
    private readonly CacheArtifacts _artifacts = new();

    // What the probe found. Set once in ProcessAsync, read by the stages.
    private bool _isVideo;
    private bool _isAudio;
    private bool _isImage;
    private double _totalDuration;
    private double _wVideo;
    private double _wAudio;
    private double _wFilm;
    private int _dispW;
    private int _dispH;
    private bool _special;
    private int _tileW;
    private int _tileH;
    private double _aspectRatio;

    // What the probe read (set by ProbeAsync, used by ProcessAsync).
    private JsonNode? _format;
    private List<JsonObject> _videoStreams = new();
    private List<JsonObject> _audioStreams = new();
    private string _mediaType = "Unknown";
    private Task? _probeTask;

    public CacheJob(
        CacheTarget primary, IReadOnlyList<CacheTarget> duplicates, string contentHash, string cacheRoot,
        bool force, Action<CacheEvent> emit, CancellationToken ct)
    {
        _primary = primary;
        _duplicates = duplicates;
        _contentHash = contentHash;
        _cacheRoot = cacheRoot;
        _force = force;
        _emit = emit;
        _ct = ct;
    }

    private IEnumerable<CacheTarget> Targets
    {
        get
        {
            yield return _primary;
            foreach (CacheTarget d in _duplicates)
                yield return d;
        }
    }

    private void EmitFor(CacheTarget t, CacheEventType type, string? stage = null, int stagePct = 0, int pct = 0, string? meta = null, string? message = null)
        => _emit(new CacheEvent(type, t.Name, t.Source, t.Id, stage, stagePct, pct, meta, message));

    private void Progress(string stage, int stagePct, int overallPct)
    {
        foreach (CacheTarget t in Targets)
            EmitFor(t, CacheEventType.Progress, stage, stagePct, overallPct);
    }

    private void Warn(string message) => EmitFor(_primary, CacheEventType.Warning, message: message);

    private static double Since(long start) => Stopwatch.GetElapsedTime(start).TotalSeconds;

    private void SetTiming(string key, long start) => _timings[key] = CacheMetadata.RoundSeconds(Since(start));

    /// <summary>
    /// Reads the file with ffprobe and tells the editor what it found (<see cref="CacheEventType.Probed"/>). Runs once: the result (or the
    /// failure) is kept, so the generator can probe every file of a batch first and <see cref="ProcessAsync"/> still gets the same answer.
    /// </summary>
    public Task ProbeAsync() => _probeTask ??= ProbeCoreAsync();

    private async Task ProbeCoreAsync()
    {
        string source = _primary.FullPath;

        string? probeFailure = null;
        JsonNode? probe = await FfmpegTools.ProbeAsync(source, _ct, reason => probeFailure = reason);
        if (probe == null)
            throw new CacheJobException(
                "ffprobe could not read this file (corrupt or unsupported format)." + (probeFailure == null ? "" : " Details: " + probeFailure));

        CacheProbe.ProbedMedia info = CacheProbe.Describe(probe, source)
            ?? throw new CacheJobException("No video, audio or image stream found in this file.");
        _format = info.Format;
        _videoStreams = info.VideoStreams;
        _audioStreams = info.AudioStreams;
        _totalDuration = info.DurationSeconds;
        _isImage = info.IsImage;
        _isVideo = info.IsVideo;
        _isAudio = info.IsAudio;
        _mediaType = info.MediaType;

        foreach (CacheTarget t in Targets)
            _emit(new CacheEvent(CacheEventType.Start, t.Name, t.Source, t.Id));

        if (_isVideo)
        {
            _wVideo = 0.60;
            _wAudio = _audioStreams.Count > 0 ? 0.20 : 0.0;
            _wFilm = 0.17;
        }
        else if (_isAudio)
        {
            _wVideo = 0.0;
            _wAudio = 0.90;
            _wFilm = 0.0;
        }

        (_dispW, _dispH, _special) = (info.Width, info.Height, info.Special);
        (_tileW, _tileH) = CacheProbe.CalculateTileDimensions(_dispW, _dispH);
        _aspectRatio = Math.Round(_dispW / (double)Math.Max(1, _dispH), 4);

        // Everything the editor needs to PLACE this file on the timeline is known now. It can use the original until the proxy is made.
        foreach (CacheTarget t in Targets)
        {
            _emit(new CacheEvent(CacheEventType.Probed, t.Name, t.Source, t.Id,
                DurationSeconds: _totalDuration, AudioTracks: _audioStreams.Count, MediaType: _mediaType,
                Width: _isAudio ? 0 : _dispW, Height: _isAudio ? 0 : _dispH));
        }
    }

    /// <summary>Never throws except for cancellation. A failure sends one error event per file and writes no metadata.</summary>
    public async Task RunAsync()
    {
        string message;
        try
        {
            await ProcessAsync();
            return;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CacheJobException ex)
        {
            message = ex.Message;
        }
        catch (Exception ex)
        {
            message = $"Unexpected error: {ex.GetType().Name}: {ex.Message}";
        }

        foreach (CacheTarget t in Targets)
            EmitFor(t, CacheEventType.Error, message: message);
    }

    private async Task ProcessAsync()
    {
        long tTotal = Stopwatch.GetTimestamp();
        string source = _primary.FullPath;
        string metaPath = Path.Combine(_cacheRoot, "Metadata", _primary.Id + ".json");

        // Normally done already: the generator reads every file of a batch before it makes anything (see ProbeAsync).
        await ProbeAsync();
        JsonNode? format = _format;
        List<JsonObject> videoStreams = _videoStreams;
        List<JsonObject> audioStreams = _audioStreams;
        string mediaType = _mediaType;

        try
        {
            if (_isVideo)
                await MakeVideoProxyAsync(videoStreams[0]);

            if (audioStreams.Count > 0)
                await MakeAudioAsync(audioStreams);

            if (_isImage)
                await MakeImageProxyAsync();

            if (_isVideo && _artifacts.VideoProxy != null)
                await MakeFilmstripAsync();

            await MakePostersAsync();

            // Metadata is written last: its existence means everything above exists.
            SetTiming("Total", tTotal);
            JsonObject metadata = CacheMetadata.Create(
                metaPath, _primary.Id, _contentHash, source, mediaType, _totalDuration, format, _artifacts.ToJson(), _timings);
            CacheFiles.WriteJsonAtomic(Path.Combine(_cacheRoot, "Metadata", $"content_{_contentHash}.json"), metadata);
        }
        finally
        {
            CacheFiles.Discard(_scratch.ToArray());
        }

        Progress("Complete", 100, 100);
        EmitFor(_primary, CacheEventType.Complete, meta: metaPath);

        foreach (CacheTarget dup in _duplicates)
        {
            try
            {
                string dupMeta = Path.Combine(_cacheRoot, "Metadata", dup.Id + ".json");
                var dupTimings = (JsonObject)_timings.DeepClone();
                dupTimings["Deduplicated"] = true;
                CacheMetadata.Create(dupMeta, dup.Id, _contentHash, dup.FullPath, mediaType, _totalDuration, format, _artifacts.ToJson(), dupTimings);
                EmitFor(dup, CacheEventType.Complete, meta: dupMeta);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                EmitFor(dup, CacheEventType.Error, message: $"Could not save metadata: {ex.Message}");
            }
        }
    }
}
