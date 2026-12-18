namespace SparkyEdit.Features;

using SparkyEdit.Mcp;
using SparkyEdit.TimelinePanel;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The picture the startup window shows for a project: the frame under the playhead at the moment of the last save, stored as
/// <c>Name.sparky.thumb.png</c> next to the project file (same idea as the .bak / .autosave sidecars; see Startup.Blueprint.cs, F).
/// It is only a picture: a missing, old or broken thumbnail never affects the project, the list falls back to the letter tile.
/// </summary>
internal static class ProjectThumbnail
{
    public const string Suffix = ".thumb.png";

    /// <summary>Wide enough for a crisp 144 px tile on a 200 % display.</summary>
    private const int MaxWidth = 320;

    /// <summary>Autosave can fire often; a new picture costs a render, so a thumbnail younger than this is kept.</summary>
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(20);

    private static int _busy;

    public static string PathFor(string projectPath) => projectPath + Suffix;

    /// <summary>
    /// Renders the playhead frame and writes the thumbnail next to <paramref name="projectPath"/>. Never throws, never waits for the caller:
    /// call it without await after a successful save. Does nothing while playing or exporting (the frame would fight the viewer for the GPU).
    /// </summary>
    public static async Task<bool> CaptureAsync(string projectPath, bool force = false)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return false;

        try
        {
            string target = PathFor(projectPath);
            if (!force && File.Exists(target) && DateTime.UtcNow - File.GetLastWriteTimeUtc(target) < MinInterval)
                return false;

            bool skip = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => PlaybackManager.Instance.IsPlaying || ExportJob.IsRunning);
            if (skip)
                return false;

            RawShot shot = await FrameCapture.CaptureRawAsync(null, MaxWidth, useProxy: false); // null = where the playhead is
            if (shot.Rgb == null)
                return false; // no viewer, not ready ...: keep the previous thumbnail

            byte[] rgb = shot.Rgb;
            int width = shot.Width, height = shot.Height;
            byte[] png = await Task.Run(() => Png.EncodeRgb(rgb, width, height));

            string temp = target + ".tmp";
            await File.WriteAllBytesAsync(temp, png);
            File.Move(temp, target, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Thumbnail] {ex.Message}");
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>
    /// A project was just opened: its thumbnail is made from the frame under the playhead as soon as the viewer can render (the viewer and the
    /// media may still be starting, so it tries again a few times). This is what gives projects saved before thumbnails existed a picture.
    /// Stops when another project has been opened meanwhile. Never throws; call without await.
    /// </summary>
    public static async Task CaptureWhenReadyAsync(string projectPath)
    {
        try
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(attempt == 0 ? 1500 : 2000);

                string? current = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => SaveService.Instance.CurrentPath);
                if (!string.Equals(current, projectPath, StringComparison.OrdinalIgnoreCase))
                    return; // closed or replaced

                if (await CaptureAsync(projectPath, force: true))
                    return;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Thumbnail] {ex.Message}");
        }
    }

    /// <summary>
    /// The user is leaving the project (closing the window, opening another one, starting a new one): takes the last picture of the playhead
    /// frame. Waits for it, but never longer than <paramref name="timeout"/>: leaving must not hang because of a picture.
    /// </summary>
    public static async Task CaptureOnLeaveAsync(string? projectPath, int timeoutMs = 4000)
    {
        if (string.IsNullOrEmpty(projectPath) || !File.Exists(projectPath))
            return;
        try
        {
            await CaptureAsync(projectPath, force: true).WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Thumbnail] {ex.Message}");
        }
    }

    /// <summary>Removes the thumbnail (and a half written one). Never throws.</summary>
    public static void Delete(string projectPath)
    {
        foreach (string file in new[] { PathFor(projectPath), PathFor(projectPath) + ".tmp" })
        {
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A picture that cannot be removed must not fail a delete / rename.
            }
        }
    }
}
