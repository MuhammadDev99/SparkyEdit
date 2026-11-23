namespace SparkyEdit.TrackPanel;

using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Tracking;
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// The real video behind a saved track, for the cards that show it (the Assets panel and the Track panel): the picture of the tracked video at the moment of a sample,
/// taken from the video's filmstrip (one small frame every second or two, already made when the video was imported) or, until that is there, its poster.
/// Nothing is decoded here: the filmstrip sheets are plain JPEG files that are loaded once and shared by every card. When the video is gone (deleted, file missing) <see cref="Draw"/> draws nothing and the card keeps its plain frame.
/// UI thread only.
/// </summary>
internal sealed class TrackFootage
{
    private const int MaxSheets = 24;

    private static readonly ConcurrentDictionary<string, Bitmap> Sheets = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> Loading = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> Failed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A picture arrived (UI thread): the cards that show footage draw again.</summary>
    public static event Action? PictureLoaded;

    // The dense preview strip: StripFrames pictures of the tracked range in ONE jpg (made once by ffmpeg from the video, kept in the temp folder), so scrubbing is smooth
    private const int StripColumns = 12;
    private const int StripRows = 8;
    private const int StripFrames = StripColumns * StripRows;
    private const int StripCellWidth = 128;
    private static readonly SemaphoreSlim StripJobs = new(2);
    private static readonly ConcurrentDictionary<string, byte> StripFailed = new(StringComparer.OrdinalIgnoreCase);

    private readonly TrackAsset _track;
    private string? _stripPath;
    private double _stripStart, _stripEnd; // seconds of the video the first / last strip picture shows
    private int _stripCellHeight;
    private VideoAsset? _video;
    private TrackFootageInfo? _info;
    private Bitmap? _poster;
    private bool _posterRequested;

    public TrackFootage(TrackAsset track)
    {
        _track = track;
        Resolve();
    }

    /// <summary>True when the video of the track is in the project.</summary>
    public bool HasVideo => _video != null;

    /// <summary>Looks for the video again (project opened, the video was re-imported or its cache rebuilt).</summary>
    public void Resolve()
    {
        Failed.Clear(); // a file that was missing a moment ago may have been rebuilt since
        _poster = null;
        _posterRequested = false;
        _info = _track.Footage;
        _video = _info is { } info ? FindVideo(info.AssetId) : null;

        if (_video == null && _track.SourceClipId > 0)
        {
            // A track kept before the video was remembered (or whose video was imported again): the clip it was made on may still be on the timeline
            var timeline = SparkyEdit.TimelinePanel.TimelineContext.Instance.ActiveTimeline;
            TlClip? clip = timeline == null ? null : TrackLinks.FindSource(timeline, _track.SourceClipId);
            if (clip?.Asset is VideoAsset video)
            {
                _video = video;
                _info ??= TrackFootageInfo.FromClip(clip);
            }
        }

        PrepareStrip();
    }

    private string? SourceFile()
    {
        string? proxy = _video?.VideoProxyMetadata?.FilePath;
        if (!string.IsNullOrEmpty(proxy) && File.Exists(proxy))
            return proxy;
        string? original = _video?.Metadata?.FilePath;
        return !string.IsNullOrEmpty(original) && File.Exists(original) ? original : null;
    }

    /// <summary>Works out which part of the video the strip covers and starts making it in the background when it is not there yet.</summary>
    private void PrepareStrip()
    {
        _stripPath = null;
        if (_video == null || _info == null || _track.FirstGood < 0 || SourceFile() is not { } source)
            return;

        double a = SecondsOf(_track.FirstGood), b = SecondsOf(_track.LastGood);
        _stripStart = Math.Min(a, b);
        _stripEnd = Math.Max(a, b);
        _stripCellHeight = Math.Max(2, (int)Math.Round(StripCellWidth * (double)_track.SourceHeight / _track.SourceWidth / 2.0) * 2);

        string key = string.Create(CultureInfo.InvariantCulture, $"{_video.Id}_{source.GetHashCode():x}_{_stripStart:0.###}_{_stripEnd:0.###}_{StripCellWidth}x{_stripCellHeight}");
        string path = Path.Combine(Path.GetTempPath(), "SparkyEdit", "TrackPreview", key + ".jpg");
        _stripPath = path;

        if (Sheets.ContainsKey(path) || StripFailed.ContainsKey(path) || Loading.ContainsKey(path))
            return;
        if (File.Exists(path))
        {
            GetSheet(path);
            return;
        }

        if (!Loading.TryAdd(path, 0))
            return;
        double duration = Math.Max(0.04, _stripEnd - _stripStart);
        int width = StripCellWidth, height = _stripCellHeight;
        _ = Task.Run(async () =>
        {
            bool ok = false;
            await StripJobs.WaitAsync();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string tmp = path + ".part.jpg";
                if (File.Exists(tmp))
                    File.Delete(tmp);
                // StripFrames pictures spread evenly over the tracked range, first one at its start, last one at its end
                string filter = string.Create(CultureInfo.InvariantCulture, $"fps={(StripFrames - 1) / duration:0.#####},scale={width}:{height},tile={StripColumns}x{StripRows}");
                var result = await FfmpegTools.RunQuickAsync(new[]
                {
                    "-y", "-ss", _stripStart.ToString("0.###", CultureInfo.InvariantCulture), "-t", (duration + 0.05).ToString("0.###", CultureInfo.InvariantCulture),
                    "-i", source, "-an", "-vf", filter, "-frames:v", "1", "-q:v", "4", tmp,
                }, CancellationToken.None);
                if (result.Ok && File.Exists(tmp))
                {
                    File.Move(tmp, path, true);
                    ok = true;
                }
            }
            catch
            {
                ok = false;
            }
            finally
            {
                StripJobs.Release();
            }

            Dispatcher.UIThread.Post(() =>
            {
                Loading.TryRemove(path, out _);
                if (ok)
                    GetSheet(path); // load it; PictureLoaded makes the cards draw again
                else
                    StripFailed[path] = 0;
            });
        });
    }

    /// <summary>The strip picture (0 .. StripFrames-1) that shows the moment of <paramref name="sample"/>, when the strip is loaded.</summary>
    private int? StripIndex(int sample)
    {
        if (_stripPath == null || !Sheets.ContainsKey(_stripPath) || _stripEnd <= _stripStart)
            return null;
        double f = (SecondsOf(sample) - _stripStart) / (_stripEnd - _stripStart);
        return Math.Clamp((int)Math.Round(f * (StripFrames - 1)), 0, StripFrames - 1);
    }

    private static VideoAsset? FindVideo(int assetId)
    {
        foreach (VideoAsset video in global::SparkyEdit.AssetPanel.Core.Instance.GetProjectItems().Videos)
        {
            if (video.Id == assetId)
                return video;
        }
        return null;
    }

    private double SecondsOf(int sample) => _info is { } info ? info.SecondsOf(sample) : Math.Max(0, sample) / 30.0;

    /// <summary>The filmstrip frame that shows the moment of <paramref name="sample"/>: the sheet, and the tile inside it. Same rule as the timeline's clip pictures.</summary>
    private (FilmstripInfo Film, int Sheet, int Tile, int Index)? TileOf(int sample)
    {
        FilmstripInfo? film = _video?.FilmstripInfo;
        if (film == null || film.IntervalSeconds <= 0.0 || film.Sheets.Count == 0 || film.FramesPerSheet <= 0 || film.Columns <= 0 || film.TileWidth <= 0 || film.TileHeight <= 0)
            return null;

        int index = (int)Math.Floor(SecondsOf(sample) / film.IntervalSeconds);
        index = Math.Clamp(index, 0, Math.Max(0, film.TotalFrames - 1));
        int sheet = Math.Clamp(index / film.FramesPerSheet, 0, film.Sheets.Count - 1);
        return (film, sheet, index % film.FramesPerSheet, index);
    }

    /// <summary>
    /// The filmstrip only has a frame every second or two. To keep the picture and the crosshair together while the pointer scrubs, the sample is moved to the one that
    /// belongs to the frame shown (the moment of the tile). Unchanged when there is no filmstrip.
    /// </summary>
    public int Snap(int sample, int frameCount)
    {
        if (StripIndex(sample) is { } strip && _info is { } stripInfo && Math.Abs(stripInfo.SecondsPerFrame) > 1e-9)
        {
            double seconds = _stripStart + strip * (_stripEnd - _stripStart) / (StripFrames - 1);
            return Math.Clamp((int)Math.Round((seconds - stripInfo.StartSeconds) / stripInfo.SecondsPerFrame), 0, Math.Max(0, frameCount - 1));
        }

        if (TileOf(sample) is not { } tile || _info is not { } info || Math.Abs(info.SecondsPerFrame) < 1e-9)
            return sample;

        double tileSeconds = tile.Index * tile.Film.IntervalSeconds;
        int snapped = (int)Math.Round((tileSeconds - info.StartSeconds) / info.SecondsPerFrame);
        return Math.Clamp(snapped, 0, Math.Max(0, frameCount - 1));
    }

    /// <summary>Draws the video at the moment of <paramref name="sample"/> into <paramref name="target"/>. False when there is no picture (yet).</summary>
    public bool Draw(DrawingContext context, Rect target, int sample)
    {
        if (_video == null || target.Width <= 0 || target.Height <= 0)
            return false;

        if (_stripPath != null && !Sheets.ContainsKey(_stripPath) && !Loading.ContainsKey(_stripPath) && !StripFailed.ContainsKey(_stripPath) && File.Exists(_stripPath))
            GetSheet(_stripPath); // the strip was dropped from the cache: load it again

        if (StripIndex(sample) is { } stripIndex && Sheets.TryGetValue(_stripPath!, out Bitmap? strip))
        {
            double scale = strip.Size.Width / (double)(StripColumns * StripCellWidth);
            var src = new Rect(stripIndex % StripColumns * StripCellWidth * scale, stripIndex / StripColumns * _stripCellHeight * scale, StripCellWidth * scale, _stripCellHeight * scale);
            context.DrawImage(strip, src, target);
            return true;
        }

        if (TileOf(sample) is { } tile)
        {
            Bitmap? sheet = GetSheet(tile.Film.Sheets[tile.Sheet]);
            if (sheet != null)
            {
                // the sheet is columns x rows tiles; scale by the picture's real width in case it was not decoded at its nominal size
                double scale = sheet.Size.Width / Math.Max(1.0, tile.Film.Columns * tile.Film.TileWidth);
                int column = tile.Tile % tile.Film.Columns;
                int row = tile.Tile / tile.Film.Columns;
                var source = new Rect(column * tile.Film.TileWidth * scale, row * tile.Film.TileHeight * scale, tile.Film.TileWidth * scale, tile.Film.TileHeight * scale);
                context.DrawImage(sheet, source, target);
                return true;
            }
        }

        Bitmap? poster = GetPoster();
        if (poster != null)
        {
            context.DrawImage(poster, new Rect(0, 0, poster.Size.Width, poster.Size.Height), target);
            return true;
        }
        return false;
    }

    private static Bitmap? GetSheet(string path)
    {
        if (Sheets.TryGetValue(path, out Bitmap? hit))
            return hit;
        if (Failed.ContainsKey(path) || !Loading.TryAdd(path, 0))
            return null;

        _ = Task.Run(() =>
        {
            Bitmap? bitmap = null;
            try
            {
                if (File.Exists(path))
                {
                    using FileStream stream = File.OpenRead(path);
                    bitmap = new Bitmap(stream);
                }
            }
            catch
            {
                bitmap = null;
            }

            Dispatcher.UIThread.Post(() =>
            {
                Loading.TryRemove(path, out _);
                if (bitmap == null)
                {
                    Failed[path] = 0; // no picture: stop asking until the video is looked up again (see Resolve)
                    return;
                }

                if (Sheets.Count >= MaxSheets)
                {
                    foreach (string old in Sheets.Keys)
                    {
                        Sheets.TryRemove(old, out _);
                        break;
                    }
                }
                Sheets[path] = bitmap;
                PictureLoaded?.Invoke();
            });
        });
        return null;
    }

    private Bitmap? GetPoster()
    {
        if (_poster != null)
            return _poster;

        string? path = _video?.ThumbnailMetadata?.FilePath;
        if (_posterRequested || string.IsNullOrEmpty(path))
            return null;

        _posterRequested = true;
        _ = LoadPosterAsync(path);
        return null;
    }

    private async Task LoadPosterAsync(string path)
    {
        Bitmap? bitmap = await AssetThumbnails.LoadAsync(path);
        if (bitmap == null)
            return;
        _poster = bitmap;
        PictureLoaded?.Invoke();
    }
}
