namespace SparkyEdit.PlaybackPipeline.FrameScheduling;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;

/// <summary>
/// Background pre-warmer for paused / scrubbing / seeking timeline navigation:
/// 1. Prefetches nearby still images via <see cref="ImageTextureService.Prefetch"/>.
/// 2. Parses 3D models on a background thread (ordered by distance from the playhead, nearest first).
/// 3. Uploads parsed models to the GPU in small 2 ms slices (<see cref="VideoSurface.PostWarmModelStep"/>), at most one job in flight at a time,
///    so moving between scenes never stalls the render thread or drops FPS.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TimelinePrewarmer : IDisposable
{
    private readonly VideoSurface _surface;
    private readonly object _gate = new();
    private readonly HashSet<ModelData> _warmed = new();
    private readonly HashSet<string> _failedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ModelAsset> _parseTargets = new();
    private readonly ConcurrentQueue<ModelData> _uploadQueue = new();

    private int _tick;
    private int _lastPlanVersion = int.MinValue;
    private int _lastFrame = int.MinValue;
    private int _parseRunning;
    private int _uploadInFlight;
    private bool _disposed;

    public TimelinePrewarmer(VideoSurface surface) => _surface = surface;

    /// <summary>
    /// UI thread: called from the viewer tick when the playback engine is not running.
    /// Cheap: throttled to every 10 ticks unless the playhead jumped or the timeline changed.
    /// </summary>
    public void Update(Timeline timeline, int curFrame, bool preferProxy)
    {
        if (_disposed || _surface.State != SurfaceState.Ready)
            return;

        int planVersion = PlaybackManager.Instance.PlanVersion;
        bool jumped = Math.Abs(curFrame - _lastFrame) > 15;
        bool changed = planVersion != _lastPlanVersion;
        if (!changed && !jumped && ++_tick % 10 != 0)
            return;

        _lastPlanVersion = planVersion;
        _lastFrame = curFrame;

        double fps = Math.Max(1.0, PlaybackManager.Instance.ClockFps);
        int imageRadiusFrames = (int)Math.Round(5.0 * fps);

        List<(int Distance, ModelAsset Model)> models = [];
        HashSet<ModelAsset> seenModels = [];
        List<SparkyEdit.AssetPanel.TextAsset> texts = [];
        CollectAssets(timeline, curFrame, imageRadiusFrames, preferProxy, models, seenModels, texts, depth: 0);

        // 3D texts: their solids (one part per letter) are built and uploaded here too, otherwise the first frame that draws one pays ~3 ms per letter
        if (texts.Count > 0)
            WarmTextSolids(texts);

        if (models.Count > 0)
        {
            models.Sort((a, b) => a.Distance.CompareTo(b.Distance));

            lock (_gate)
            {
                _parseTargets.Clear();
                foreach ((_, ModelAsset model) in models)
                {
                    string knownPath = model.ModelPath;
                    if (!string.IsNullOrEmpty(knownPath) && ModelImporter.TryGetParsed(knownPath) is { } parsed)
                    {
                        if (!_warmed.Contains(parsed))
                            _uploadQueue.Enqueue(parsed);
                    }
                    else
                    {
                        _parseTargets.Add(model);
                    }
                }
            }

            StartParseWorker();
            PumpNextUpload();
        }
    }

    private static void CollectAssets(
        Timeline timeline,
        int frame,
        int imageRadiusFrames,
        bool preferProxy,
        List<(int Distance, ModelAsset Model)> models,
        HashSet<ModelAsset> seenModels,
        List<SparkyEdit.AssetPanel.TextAsset> texts,
        int depth)
    {
        if (depth > 4)
            return;

        foreach (Track track in timeline.Tracks)
        {
            if (!track.IsEnabled)
                continue;

            foreach (Clip clip in track.Clips)
            {
                if (!clip.IsEnabled || clip.Asset == null)
                    continue;

                int dist = DistanceToClip(clip, frame);

                if (clip.Asset is ModelAsset model)
                {
                    if (seenModels.Add(model))
                        models.Add((dist, model));
                }
                else if (clip.Asset is SparkyEdit.AssetPanel.TextAsset text)
                {
                    if (text.ExtrudeDepth > 0.0 && !texts.Contains(text))
                        texts.Add(text);
                }
                else if (clip.Asset is ImageAsset image && dist <= imageRadiusFrames && image.ParticleJson == null)
                {
                    string? proxy = preferProxy ? LayerSource.ProxyPathOf(image) : null;
                    string? path = !string.IsNullOrEmpty(proxy) && File.Exists(proxy)
                        ? proxy
                        : LayerSource.OriginalPathOf(image);
                    if (!string.IsNullOrEmpty(path))
                        ImageTextureService.Instance.Prefetch(path);
                }
                else if (clip.Asset is SequenceAsset seq && seq.Timeline != null && !ReferenceEquals(seq.Timeline, timeline))
                {
                    int innerFrame = clip.SourceIn + (int)Math.Round(Math.Max(0, frame - clip.Start) * clip.Speed);
                    CollectAssets(seq.Timeline, innerFrame, imageRadiusFrames, preferProxy, models, seenModels, texts, depth + 1);
                }
            }
        }
    }

    private int _textRunning;

    /// <summary>Builds the 3D solid of each text on the thread pool (cached by TextRasterizer) and queues its parts for the sliced GPU upload. Called again every few ticks, which also picks up the fused solid once its background job has finished.</summary>
    private void WarmTextSolids(List<SparkyEdit.AssetPanel.TextAsset> texts)
    {
        if (Interlocked.CompareExchange(ref _textRunning, 1, 0) != 0)
            return;
        SparkyEdit.AssetPanel.TextAsset[] snapshot = [.. texts];
        Task.Run(() =>
        {
            try
            {
                foreach (SparkyEdit.AssetPanel.TextAsset text in snapshot)
                {
                    if (_disposed)
                        break;
                    TextSolid? solid;
                    try { solid = TextRasterizer.GetSolid(text); }
                    catch (Exception) { continue; }
                    if (solid == null)
                        continue;
                    foreach (ModelData part in new[] { solid.Fused, solid.Glyphs, solid.Caps })
                    {
                        if (part == null)
                            continue;
                        bool warmed;
                        lock (_gate)
                            warmed = _warmed.Contains(part);
                        if (!warmed)
                            _uploadQueue.Enqueue(part);
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _textRunning, 0);
            }
            PumpNextUpload();
        });
    }

    private static int DistanceToClip(Clip clip, int frame)
    {
        if (frame < clip.Start)
            return clip.Start - frame;
        if (frame >= clip.End)
            return frame - clip.End + 1;
        return 0;
    }

    private void StartParseWorker()
    {
        if (Interlocked.CompareExchange(ref _parseRunning, 1, 0) != 0)
            return;

        Task.Run(() =>
        {
            try
            {
                while (!_disposed)
                {
                    ModelAsset? next = null;
                    lock (_gate)
                    {
                        if (_parseTargets.Count > 0)
                        {
                            next = _parseTargets[0];
                            _parseTargets.RemoveAt(0);
                        }
                    }

                    if (next == null)
                        break;

                    string path = ModelImporter.ResolvePath(next);
                    if (string.IsNullOrEmpty(path))
                        continue;

                    lock (_gate)
                    {
                        if (_failedPaths.Contains(path))
                            continue;
                    }

                    ModelData? parsed = ModelImporter.TryGetParsed(path);
                    if (parsed == null)
                    {
                        parsed = ModelImporter.TryLoad(path, out _);
                        if (parsed == null)
                        {
                            lock (_gate)
                                _failedPaths.Add(path);
                            continue;
                        }
                    }

                    bool alreadyWarmed;
                    lock (_gate)
                        alreadyWarmed = _warmed.Contains(parsed);

                    if (!alreadyWarmed)
                    {
                        _uploadQueue.Enqueue(parsed);
                        PumpNextUpload();
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _parseRunning, 0);
                // Re-check in case new targets arrived right before exiting
                bool more;
                lock (_gate)
                    more = !_disposed && _parseTargets.Count > 0;
                if (more)
                    StartParseWorker();
            }
        });
    }

    private void PumpNextUpload()
    {
        if (_disposed || _surface.State != SurfaceState.Ready)
            return;
        if (Interlocked.CompareExchange(ref _uploadInFlight, 1, 0) != 0)
            return;

        ModelData? target = null;
        while (_uploadQueue.TryPeek(out ModelData? candidate))
        {
            bool skip;
            lock (_gate)
                skip = _warmed.Contains(candidate);
            if (!skip)
            {
                target = candidate;
                break;
            }
            _uploadQueue.TryDequeue(out _);
        }

        if (target == null)
        {
            Interlocked.Exchange(ref _uploadInFlight, 0);
            return;
        }

        _surface.PostWarmModelStep(target, budgetMs: 2.0, done =>
        {
            if (done)
            {
                lock (_gate)
                    _warmed.Add(target);
                _uploadQueue.TryDequeue(out _);
            }

            Interlocked.Exchange(ref _uploadInFlight, 0);
            if (!_disposed && !_uploadQueue.IsEmpty)
                PumpNextUpload();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_gate)
        {
            _parseTargets.Clear();
            _warmed.Clear();
        }
        while (_uploadQueue.TryDequeue(out _)) { }
    }
}
