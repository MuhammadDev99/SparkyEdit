namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.IO;

/// <summary>One family of the font list. Comes from Fontsource's catalog (Google Fonts families only); <see cref="Id"/> is the Fontsource id, e.g. "open-sans".</summary>
public sealed record FontEntry(string Id, string Family, string Category, bool IsVariable, string License);

/// <summary>One installable file of a family, as listed in the Google Fonts repository on GitHub.</summary>
public sealed record FontFileInfo(string Name, string Url, long SizeBytes);

/// <summary>A problem getting or installing a font, with a message fit for the user.</summary>
public sealed class FontsException : Exception
{
    public FontsException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Where the Fonts window keeps its downloads: Documents/SparkyEdit/Fonts/&lt;id&gt;/*.ttf (a cache, so a font is never downloaded twice).</summary>
public static class FontsLibrary
{
    public static string Root => Path.Combine(SparkyPaths.DefaultProjectsRoot, "Fonts");

    public static string CacheDir(string id) => Path.Combine(Root, SparkyPaths.SanitizeName(id));
}
