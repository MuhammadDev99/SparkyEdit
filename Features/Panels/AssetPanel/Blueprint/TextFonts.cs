namespace SparkyEdit.AssetPanel;

using SkiaSharp;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The installed font families, as the list the Font parameter of a text clip chooses from. A key of that parameter holds the INDEX in this list (sorted by name, so it is the
/// same on every run of this machine; a project moved to a machine with other fonts shows other fonts at the same indices). Made on first use.
/// </summary>
public static class TextFonts
{
    private const string DefaultFamily = "Segoe UI";

    private static readonly Lazy<string[]> s_names = new(Load);

    public static IReadOnlyList<string> Names { get; } = new LazyList();

    /// <summary>The index of the family every text starts with (Segoe UI, or the first one when it is not installed).</summary>
    public static int DefaultIndex => Math.Max(0, IndexOf(DefaultFamily));

    /// <summary>The index of a family, -1 when it is not installed.</summary>
    public static int IndexOf(string? family)
    {
        string[] names = s_names.Value;
        for (int i = 0; i < names.Length; i++)
        {
            if (string.Equals(names[i], family, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>The family at this index (kept inside the list), or <paramref name="fallback"/> when no font is installed at all.</summary>
    public static string NameAt(int index, string fallback)
    {
        string[] names = s_names.Value;
        return names.Length == 0 ? fallback : names[Math.Clamp(index, 0, names.Length - 1)];
    }

    private static string[] Load()
    {
        try
        {
            string[] families = SKFontManager.Default.GetFontFamilies();
            string[] sorted = families.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
            return sorted.Length > 0 ? sorted : [DefaultFamily];
        }
        catch
        {
            return [DefaultFamily];
        }
    }

    private sealed class LazyList : IReadOnlyList<string>
    {
        public int Count => s_names.Value.Length;

        public string this[int index] => s_names.Value[index];

        public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)s_names.Value).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
