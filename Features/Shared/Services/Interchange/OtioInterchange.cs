namespace SparkyEdit.Features;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;

public sealed record OtioImportedClip(string Name, string MediaPath, double StartSec, double DurationSec, double SourceInSec, double Speed);
public sealed record OtioImportedMarker(string Name, double StartSec);
public sealed record OtioImportedTrack(string Kind, List<OtioImportedClip> Clips, List<OtioImportedMarker> Markers);
public sealed record OtioImportResult(string Name, double Fps, List<OtioImportedTrack> Tracks);

/// <summary>
/// Bidirectional OpenTimelineIO (<c>.otio</c>) JSON interchange for timeline cuts, gaps, speed warps, media references, and markers.
/// </summary>
internal static class OtioInterchange
{
    public static string ExportToOtioJson(Timeline timeline, IReadOnlyDictionary<int, Asset>? assets = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        double fps = timeline.FrameRate.ToFps();

        var otioTracks = new JArray();
        foreach (Track track in timeline.Tracks)
        {
            if (track.Clips.Count == 0)
                continue;

            bool isAudioTrack = track.Clips.All(c => c.Type == ClipType.Audio);
            var children = new JArray();
            int cursor = 0;

            foreach (Clip clip in track.Clips.OrderBy(c => c.Start))
            {
                if (clip.Start > cursor)
                    children.Add(MakeGap(clip.Start - cursor, fps));

                string mediaUrl = string.Empty;
                if (clip.Asset != null)
                {
                    if (assets != null && assets.TryGetValue(clip.Asset.Id, out Asset? a))
                        mediaUrl = a.SourcePath;
                    else
                        mediaUrl = clip.Asset.SourcePath;
                }

                var effects = new JArray();
                if (Math.Abs(clip.Speed - 1.0) > 1e-4)
                {
                    effects.Add(new JObject
                    {
                        ["OTIO_SCHEMA"] = "LinearTimeWarp.1",
                        ["name"] = "Speed",
                        ["time_scalar"] = clip.Speed,
                    });
                }

                children.Add(new JObject
                {
                    ["OTIO_SCHEMA"] = "Clip.2",
                    ["name"] = clip.Asset?.Name ?? clip.Type.ToString(),
                    ["source_range"] = MakeTimeRange(clip.SourceIn, clip.Duration, fps),
                    ["media_reference"] = string.IsNullOrEmpty(mediaUrl)
                        ? new JObject { ["OTIO_SCHEMA"] = "MissingReference.1" }
                        : new JObject { ["OTIO_SCHEMA"] = "ExternalReference.1", ["target_url"] = mediaUrl },
                    ["effects"] = effects,
                });

                cursor = Math.Max(cursor, clip.End);
            }

            var markers = new JArray();
            if (track.Index == 0)
            {
                foreach (Marker m in timeline.Markers.OrderBy(m => m.Start))
                {
                    markers.Add(new JObject
                    {
                        ["OTIO_SCHEMA"] = "Marker.2",
                        ["name"] = m.Name,
                        ["marked_range"] = MakeTimeRange(m.Start, 0, fps),
                    });
                }
            }

            otioTracks.Add(new JObject
            {
                ["OTIO_SCHEMA"] = "Track.1",
                ["name"] = track.Label,
                ["kind"] = isAudioTrack ? "Audio" : "Video",
                ["children"] = children,
                ["markers"] = markers,
            });
        }

        var root = new JObject
        {
            ["OTIO_SCHEMA"] = "Timeline.1",
            ["name"] = timeline.Name,
            ["global_start_time"] = MakeRationalTime(0, fps),
            ["tracks"] = new JObject
            {
                ["OTIO_SCHEMA"] = "Stack.1",
                ["name"] = "tracks",
                ["children"] = otioTracks,
            },
        };

        return root.ToString(Formatting.Indented);
    }

    public static OtioImportResult ImportFromOtioJson(string otioJson)
    {
        if (string.IsNullOrWhiteSpace(otioJson))
            throw new ArgumentException("OTIO JSON is empty.", nameof(otioJson));

        var root = JObject.Parse(otioJson);
        string name = root["name"]?.Value<string>() ?? "Imported";
        double defaultFps = root["global_start_time"]?["rate"]?.Value<double?>() ?? 30.0;
        if (defaultFps <= 0)
            defaultFps = 30.0;

        var tracks = new List<OtioImportedTrack>();
        if (root["tracks"]?["children"] is JArray trackArr)
        {
            foreach (JObject tr in trackArr.OfType<JObject>())
            {
                string kind = tr["kind"]?.Value<string>() ?? "Video";
                var clips = new List<OtioImportedClip>();
                var markers = new List<OtioImportedMarker>();

                double cursorSec = 0.0;
                if (tr["children"] is JArray children)
                {
                    foreach (JObject item in children.OfType<JObject>())
                    {
                        string schema = item["OTIO_SCHEMA"]?.Value<string>() ?? string.Empty;
                        (double srcInSec, double durSec) = ReadTimeRange(item["source_range"] as JObject, defaultFps);

                        if (schema.StartsWith("Gap.", StringComparison.Ordinal))
                        {
                            cursorSec += durSec;
                            continue;
                        }

                        if (!schema.StartsWith("Clip.", StringComparison.Ordinal))
                            continue;

                        string clipName = item["name"]?.Value<string>() ?? "Clip";
                        string mediaPath = item["media_reference"]?["target_url"]?.Value<string>() ?? string.Empty;
                        double speed = 1.0;
                        if (item["effects"] is JArray fxArr)
                        {
                            foreach (JObject fx in fxArr.OfType<JObject>())
                            {
                                if ((fx["OTIO_SCHEMA"]?.Value<string>() ?? string.Empty).StartsWith("LinearTimeWarp.", StringComparison.Ordinal))
                                    speed = fx["time_scalar"]?.Value<double?>() ?? 1.0;
                            }
                        }

                        clips.Add(new OtioImportedClip(clipName, mediaPath, cursorSec, durSec, srcInSec, speed));
                        cursorSec += durSec;
                    }
                }

                if (tr["markers"] is JArray markerArr)
                {
                    foreach (JObject mk in markerArr.OfType<JObject>())
                    {
                        string mName = mk["name"]?.Value<string>() ?? string.Empty;
                        (double mStart, _) = ReadTimeRange(mk["marked_range"] as JObject, defaultFps);
                        markers.Add(new OtioImportedMarker(mName, mStart));
                    }
                }

                tracks.Add(new OtioImportedTrack(kind, clips, markers));
            }
        }

        return new OtioImportResult(name, defaultFps, tracks);
    }

    private static JObject MakeRationalTime(double value, double rate) => new()
    {
        ["OTIO_SCHEMA"] = "RationalTime.1",
        ["value"] = value,
        ["rate"] = rate,
    };

    private static JObject MakeTimeRange(double start, double duration, double rate) => new()
    {
        ["OTIO_SCHEMA"] = "TimeRange.1",
        ["start_time"] = MakeRationalTime(start, rate),
        ["duration"] = MakeRationalTime(duration, rate),
    };

    private static JObject MakeGap(int frames, double rate) => new()
    {
        ["OTIO_SCHEMA"] = "Gap.1",
        ["source_range"] = MakeTimeRange(0, frames, rate),
    };

    private static (double StartSec, double DurationSec) ReadTimeRange(JObject? range, double fallbackRate)
    {
        if (range == null)
            return (0.0, 0.0);
        double s = ReadTimeSec(range["start_time"] as JObject, fallbackRate);
        double d = ReadTimeSec(range["duration"] as JObject, fallbackRate);
        return (s, d);
    }

    private static double ReadTimeSec(JObject? rt, double fallbackRate)
    {
        if (rt == null)
            return 0.0;
        double val = rt["value"]?.Value<double?>() ?? 0.0;
        double rate = rt["rate"]?.Value<double?>() ?? fallbackRate;
        return rate > 0 ? val / rate : 0.0;
    }
}
