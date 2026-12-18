namespace SparkyEdit.Features;

/// <summary>What the cache generator reports while it works (one stream of these per <see cref="CacheGenerator.RunAsync"/> call).</summary>
internal enum CacheEventType
{
    /// <summary>Informational message (for example "no media files found"). <see cref="CacheEvent.Message"/> is set.</summary>
    Info,
    BatchStart,
    Start,
    /// <summary>
    /// The file was read (ffprobe): its length and streams are known, nothing is made yet. Sent once per file, for every file of a batch
    /// before the first proxy is made, so the editor can already use the original while the cache is still being made. Not sent for
    /// files that are cached already (they go straight to <see cref="Cached"/> / <see cref="Complete"/>).
    /// <see cref="CacheEvent.DurationSeconds"/>, <see cref="CacheEvent.AudioTracks"/>, <see cref="CacheEvent.MediaType"/>, <see cref="CacheEvent.Width"/> and <see cref="CacheEvent.Height"/> are set.
    /// </summary>
    Probed,
    Progress,
    /// <summary>Everything the editor needs for this file was made now. <see cref="CacheEvent.MetadataFile"/> is set.</summary>
    Complete,
    /// <summary>Everything the editor needs for this file was already in the cache. <see cref="CacheEvent.MetadataFile"/> is set.</summary>
    Cached,
    /// <summary>An optional artifact (filmstrip, poster, one broken audio track) could not be made. The file still completes.</summary>
    Warning,
    /// <summary>This file cannot be cached. Exactly one of these per failed file; no metadata is written.</summary>
    Error,
    BatchComplete,
}

/// <param name="File">File name (not the full path) the event is about. Null for batch-level events.</param>
/// <param name="Source">The path exactly as the caller passed it in. Lets the caller match an event to its own item.</param>
/// <param name="Hash">The per-file id (names the metadata file).</param>
/// <param name="Stage">"VideoProxy", "AudioTrack_0", "Peaks_0", "ImageProxy", "Filmstrip", "Poster" or "Complete" (see MediaMetadataParser.ParseStage).</param>
/// <param name="StagePercent">0-100 within <paramref name="Stage"/>.</param>
/// <param name="Percent">0-100 for the whole file.</param>
/// <param name="DurationSeconds"><see cref="CacheEventType.Probed"/> only: length of the media (0 for a still image).</param>
/// <param name="AudioTracks"><see cref="CacheEventType.Probed"/> only: number of audio streams (the conformed audio tracks that will be made).</param>
/// <param name="MediaType"><see cref="CacheEventType.Probed"/> only: "Video", "Audio" or "Image" (the same text the metadata file has).</param>
/// <param name="Width"><see cref="CacheEventType.Probed"/> only: display width of the picture (0 when there is none).</param>
/// <param name="Height"><see cref="CacheEventType.Probed"/> only: display height of the picture (0 when there is none).</param>
internal sealed record CacheEvent(
    CacheEventType Type,
    string? File = null,
    string? Source = null,
    string? Hash = null,
    string? Stage = null,
    int StagePercent = 0,
    int Percent = 0,
    string? MetadataFile = null,
    string? Message = null,
    double DurationSeconds = 0,
    int AudioTracks = 0,
    string? MediaType = null,
    int Width = 0,
    int Height = 0);

internal sealed class CacheOptions
{
    /// <summary>How many files are made at the same time (1 to 10).</summary>
    public int Concurrency { get; init; } = 4;

    /// <summary>Make everything again, even what is already in the cache.</summary>
    public bool Overwrite { get; init; }
}

/// <summary>A file that cannot be cached. The message is shown to the user.</summary>
internal sealed class CacheJobException : System.Exception
{
    public CacheJobException(string message) : base(message) { }
}
