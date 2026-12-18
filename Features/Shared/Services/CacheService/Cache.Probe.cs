namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Reads what the editor needs out of ffprobe's JSON: duration, rotation, display size, filmstrip tile size.</summary>
internal static class CacheProbe
{
    public static string? Str(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue(out string? s))
                return s;
            if (v.TryGetValue(out long l))
                return l.ToString(CultureInfo.InvariantCulture);
            if (v.TryGetValue(out double d))
                return d.ToString("R", CultureInfo.InvariantCulture);
        }
        return null;
    }

    /// <summary>A number from a JSON number or a numeric string (ffprobe writes durations as strings), or null.</summary>
    public static double? Number(JsonNode? node)
    {
        if (node is not JsonValue v)
            return null;
        if (v.TryGetValue(out double d))
            return d;
        if (v.TryGetValue(out long l))
            return l;
        if (v.TryGetValue(out string? s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            return parsed;
        return null;
    }

    public static double PositiveDouble(JsonNode? node)
    {
        double? value = Number(node);
        return value is > 0 && double.IsFinite(value.Value) ? value.Value : 0.0;
    }

    public static double GetDuration(JsonNode? format, JsonArray streams)
    {
        double d = PositiveDouble(format?["duration"]);
        if (d > 0)
            return d;
        return streams.Select(s => PositiveDouble(s?["duration"])).DefaultIfEmpty(0.0).Max();
    }

    /// <summary>Cover art embedded in mp3/m4a/flac shows up as a "video" stream. It is not video.</summary>
    public static bool IsAttachedPic(JsonNode stream) => Number(stream["disposition"]?["attached_pic"]) == 1;

    public static int GetRotation(JsonNode stream)
    {
        if (stream["side_data_list"] is JsonArray sideData)
        {
            foreach (JsonNode? sd in sideData)
            {
                double? rotation = Number(sd?["rotation"]);
                if (rotation is { } r && double.IsFinite(r))
                    return Mod360((int)Math.Round(r));
            }
        }

        double? tag = Number(stream["tags"]?["rotate"]);
        return tag is { } t && double.IsFinite(t) ? Mod360((int)Math.Round(t)) : 0;
    }

    private static int PositiveInt(JsonNode? node, int fallback)
    {
        double? value = Number(node);
        return value is { } x && x > 0 && x < int.MaxValue ? (int)x : fallback;
    }

    private static int Mod360(int value) => ((value % 360) + 360) % 360;

    /// <summary>(width, height, needsCpuFilters) as the picture is actually shown (rotation and pixel aspect applied).</summary>
    public static (int Width, int Height, bool Special) GetDisplaySize(JsonNode? stream)
    {
        if (stream == null)
            return (1920, 1080, false);

        int w = PositiveInt(stream["width"], 1920);
        int h = PositiveInt(stream["height"], 1080);

        bool special = false;
        string[] sar = (Str(stream["sample_aspect_ratio"]) ?? "1:1").Split(':');
        if (sar.Length == 2
            && double.TryParse(sar[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
            && double.TryParse(sar[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den)
            && den != 0)
        {
            double ratio = num / den;
            if (ratio > 0 && Math.Abs(ratio - 1.0) > 0.01)
            {
                w = Math.Max(2, (int)Math.Round(w * ratio));
                special = true;
            }
        }

        int rotation = GetRotation(stream);
        if (rotation is 90 or 270)
        {
            (w, h) = (h, w);
            special = true;
        }
        return (Math.Max(2, w), Math.Max(2, h), special);
    }

    /// <summary>What ffprobe found in a file, classified the way the cache job and the drop preview both need it.</summary>
    /// <param name="MediaType">"Video", "Audio" or "Image" (the same text the metadata file has).</param>
    /// <param name="Width">Display width of the picture (1920 when there is none).</param>
    /// <param name="Height">Display height of the picture (1080 when there is none).</param>
    internal sealed record ProbedMedia(
        string MediaType, double DurationSeconds, int Width, int Height, bool Special, bool IsVideo, bool IsAudio, bool IsImage,
        List<JsonObject> VideoStreams, List<JsonObject> AudioStreams, JsonNode? Format);

    /// <summary>Classifies ffprobe's output for <paramref name="path"/>, or null when the file has no video, audio or image stream.</summary>
    public static ProbedMedia? Describe(JsonNode probe, string path)
    {
        JsonArray streamArray = probe["streams"] as JsonArray ?? new JsonArray();
        JsonNode? format = probe["format"];
        List<JsonObject> streams = streamArray.OfType<JsonObject>().ToList();

        List<JsonObject> videoStreams = streams
            .Where(s => Str(s["codec_type"]) == "video" && !IsAttachedPic(s))
            .ToList();
        List<JsonObject> audioStreams = streams.Where(s => Str(s["codec_type"]) == "audio").ToList();
        double duration = GetDuration(format, streamArray);

        string ext = Path.GetExtension(path).ToLowerInvariant();
        bool isGif = ext == ".gif"; // an animated picture: conformed to a video (see GifMedia), never a still
        bool isImage = !isGif && (CacheGenerator.ImageExtensions.Contains(ext)
                       || (videoStreams.Count == 1 && audioStreams.Count == 0 && videoStreams[0]["duration"] is null));
        bool isVideo = videoStreams.Count > 0 && !isImage;
        bool isAudio = audioStreams.Count > 0 && !isVideo && !isImage;
        if (!(isImage || isVideo || isAudio))
            return null;

        if (isGif && duration <= 0)
            duration = 0.1; // a one-picture GIF reports no length

        (int w, int h, bool special) = GetDisplaySize(videoStreams.Count > 0 ? videoStreams[0] : null);
        return new ProbedMedia(isVideo ? "Video" : isAudio ? "Audio" : "Image", duration, w, h, special, isVideo, isAudio, isImage, videoStreams, audioStreams, format);
    }

    /// <summary>Size of one filmstrip tile: 135 px high for landscape, 240 px for portrait, width even.</summary>
    public static (int Width, int Height) CalculateTileDimensions(int displayW, int displayH)
    {
        double aspect = displayW / (double)Math.Max(1, displayH);
        int tileH = displayW >= displayH ? 135 : 240;
        int tileW = Math.Max(2, (int)Math.Round(tileH * aspect) / 2 * 2);
        return (tileW, tileH);
    }
}
