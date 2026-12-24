namespace SparkyEdit.WebImagesPanel;

using Avalonia.Media.Imaging;
using System.Collections.Generic;

/// <summary>The search engine tab used to query images.</summary>
public enum WebImageProvider
{
    Bing,
    DuckDuckGo,
    Gifs,
}

/// <summary>Type / transparency filter applied to search queries.</summary>
public enum WebImageFilter
{
    All,
    TransparentPng,
    Photo,
    Clipart,
}

/// <summary>One image returned by Bing or DuckDuckGo image search.</summary>
public sealed record WebImageResult(
    string Id,
    WebImageProvider Provider,
    string Title,
    string ImageUrl,
    string ThumbnailUrl,
    string? SourcePageUrl,
    int Width,
    int Height,
    bool IsAnimated = false,
    string? AnimatedPreviewUrl = null);

/// <summary>Decoded frames and per-frame delays (in ms) for an animated GIF preview.</summary>
internal sealed record AnimatedGifData(
    IReadOnlyList<Bitmap> Frames,
    IReadOnlyList<int> DelaysMs);

/// <summary>A single page of image search results and its pagination token.</summary>
public sealed record WebImagePage(
    IReadOnlyList<WebImageResult> Items,
    string? NextToken,
    bool HasMore);
