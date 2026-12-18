namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Finds the projects in the projects folder: <c>&lt;root&gt;/&lt;Name&gt;/&lt;Name&gt;.sparky</c>, one level deep (the folder-per-project
/// convention of <see cref="SparkyPaths"/>). The files are not opened or parsed; only their name, time and size are read.
/// </summary>
public sealed class ProjectScanner : IProjectScanner
{
    public static ProjectScanner Instance { get; } = new();

    /// <summary>Enough for any list a person scrolls through; keeps the window quick with a huge folder.</summary>
    private const int Limit = 100;

    private ProjectScanner() { }

    public Task<IReadOnlyList<DiscoveredProject>> ScanAsync(string root, CancellationToken ct) =>
        Task.Run(() => Scan(root, ct)); // cancellation is checked inside and returns what was found: it never throws

    private static IReadOnlyList<DiscoveredProject> Scan(string root, CancellationToken ct)
    {
        var found = new List<DiscoveredProject>();
        try
        {
            if (string.IsNullOrWhiteSpace(root))
                return found;

            string fullRoot = Path.GetFullPath(root);
            if (!Directory.Exists(fullRoot))
                return found;

            foreach (string dir in Directory.EnumerateDirectories(fullRoot))
            {
                if (ct.IsCancellationRequested)
                    return [];

                try
                {
                    string name = Path.GetFileName(dir);
                    var file = new FileInfo(Path.Combine(dir, name + SparkyFormat.Extension));
                    if (file.Exists)
                        found.Add(new DiscoveredProject(file.FullName, name, file.LastWriteTimeUtc, file.Length));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // One unreadable folder must not hide the others.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The root itself cannot be listed (permissions, unplugged drive): show what was found so far, which is nothing.
        }

        return found.OrderByDescending(p => p.LastWriteUtc).Take(Limit).ToList();
    }
}
