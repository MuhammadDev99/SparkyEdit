// SafePickers.cs - file / folder pickers that keep working when the xdg desktop portal refuses the app (Linux).
//
// Why: Avalonia's Linux pickers go through the xdg-desktop-portal. The portal identifies the caller by reading
// /proc/<pid>/root, which the kernel only allows when the caller and the app have the same uid AND gid. SparkyEdit is
// often started with another primary group (e.g. one that grants access to a second GPU), so every picker then fails with
// "org.freedesktop.DBus.Error.AccessDenied: Unable to open /proc/<pid>/root". These wrappers try the portal first and,
// only when it throws, run `zenity --file-selection` (a plain GTK dialog, no portal) and map the answer back to storage items.
//
// The class lives in Avalonia's namespace on purpose: every picker call site already has `using Avalonia.Platform.Storage;`.
namespace Avalonia.Platform.Storage;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

public static class SafePickers
{
    public static async Task<IReadOnlyList<IStorageFile>> OpenFilePickerSafeAsync(this IStorageProvider provider, FilePickerOpenOptions options)
    {
        try
        {
            if (SkipPortal()) throw new InvalidOperationException("portal skipped (group mismatch)");
            return await provider.OpenFilePickerAsync(options);
        }
        catch (Exception ex) when (CanUseZenity() && Log(ex))
        {
            var args = new List<string> { "--file-selection", "--title=" + (options.Title ?? "Open") };
            if (options.AllowMultiple)
            {
                args.Add("--multiple");
                args.Add("--separator=\n");
            }
            AddStart(args, options.SuggestedStartLocation, null);
            AddFilters(args, options.FileTypeFilter);

            List<string>? paths = await RunZenityAsync(args);
            var result = new List<IStorageFile>();
            if (paths == null)
                throw new InvalidOperationException("The file dialog could not be opened (portal refused and zenity failed).");
            foreach (string p in paths)
            {
                IStorageFile? f = await provider.TryGetFileFromPathAsync(new Uri(Path.GetFullPath(p)));
                if (f != null)
                    result.Add(f);
            }
            return result;
        }
    }

    public static async Task<IStorageFile?> SaveFilePickerSafeAsync(this IStorageProvider provider, FilePickerSaveOptions options)
    {
        try
        {
            if (SkipPortal()) throw new InvalidOperationException("portal skipped (group mismatch)");
            return await provider.SaveFilePickerAsync(options);
        }
        catch (Exception ex) when (CanUseZenity() && Log(ex))
        {
            var args = new List<string> { "--file-selection", "--save", "--confirm-overwrite", "--title=" + (options.Title ?? "Save") };
            AddStart(args, options.SuggestedStartLocation, options.SuggestedFileName);
            AddFilters(args, options.FileTypeChoices);

            List<string>? paths = await RunZenityAsync(args);
            if (paths == null)
                throw new InvalidOperationException("The file dialog could not be opened (portal refused and zenity failed).");
            if (paths.Count == 0)
                return null;

            string path = Path.GetFullPath(paths[0]);
            string defExt = (options.DefaultExtension ?? "").TrimStart('.');
            if (defExt.Length > 0 && string.IsNullOrEmpty(Path.GetExtension(path)))
                path += "." + defExt;
            // A storage file has to exist to be handed back; the caller overwrites it anyway (zenity already asked about overwriting).
            if (!File.Exists(path))
                File.WriteAllBytes(path, []);
            return await provider.TryGetFileFromPathAsync(new Uri(path));
        }
    }

    public static async Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerSafeAsync(this IStorageProvider provider, FolderPickerOpenOptions options)
    {
        try
        {
            if (SkipPortal()) throw new InvalidOperationException("portal skipped (group mismatch)");
            return await provider.OpenFolderPickerAsync(options);
        }
        catch (Exception ex) when (CanUseZenity() && Log(ex))
        {
            var args = new List<string> { "--file-selection", "--directory", "--title=" + (options.Title ?? "Choose a folder") };
            AddStart(args, options.SuggestedStartLocation, null);

            List<string>? paths = await RunZenityAsync(args);
            if (paths == null)
                throw new InvalidOperationException("The folder dialog could not be opened (portal refused and zenity failed).");
            var result = new List<IStorageFolder>();
            foreach (string p in paths.Take(1))
            {
                IStorageFolder? f = await provider.TryGetFolderFromPathAsync(new Uri(Path.GetFullPath(p)));
                if (f != null)
                    result.Add(f);
            }
            return result;
        }
    }

    // ---------------------------------------------------------------------------------------------

    private static bool? _skipPortal;

    /// <summary>True when the app's effective group differs from the login group: the portal then cannot read /proc/&lt;pid&gt;/root and fails or hangs.</summary>
    private static bool SkipPortal()
    {
        if (_skipPortal is bool cached)
            return cached;
        bool skip = false;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                string? gidLine = File.ReadLines("/proc/self/status").FirstOrDefault(l => l.StartsWith("Gid:"));
                string[]? gids = gidLine?.Split('\t', ' ').Where(x => x.Length > 0).Skip(1).ToArray();
                string? loginGid = File.ReadLines("/etc/passwd").Select(l => l.Split(':')).FirstOrDefault(f => f.Length > 3 && f[0] == Environment.UserName)?[3];
                skip = gids is { Length: > 0 } && loginGid != null && gids.Any(g => g != loginGid);
            }
        }
        catch { }
        _skipPortal = skip;
        Log(new InvalidOperationException("SkipPortal=" + skip));
        return skip;
    }

    private static bool Log(Exception ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "SparkyEdit");
            File.AppendAllText(Path.Combine(dir, "picker.log"), $"{DateTime.Now:HH:mm:ss} {ex.GetType().Name}: {ex.Message.Split('\n')[0]} | DISPLAY={Environment.GetEnvironmentVariable("DISPLAY")} zenity={_zenity}\n");
        }
        catch { }
        return true;
    }

    private static string? _zenity;
    private static bool _zenityLooked;

    private static bool CanUseZenity()
    {
        if (!OperatingSystem.IsLinux())
            return false;
        if (!_zenityLooked)
        {
            _zenityLooked = true;
            string[] dirs = (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(':', StringSplitOptions.RemoveEmptyEntries);
            _zenity = dirs.Select(d => Path.Combine(d, "zenity")).FirstOrDefault(File.Exists);
        }
        return _zenity != null;
    }

    private static void AddStart(List<string> args, IStorageFolder? startFolder, string? fileName)
    {
        string? dir = startFolder?.TryGetLocalPath();
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            if (!string.IsNullOrEmpty(fileName))
                args.Add("--filename=" + fileName);
            return;
        }
        args.Add("--filename=" + Path.Combine(dir, fileName ?? "") + (fileName == null ? Path.DirectorySeparatorChar.ToString() : ""));
    }

    private static void AddFilters(List<string> args, IReadOnlyList<FilePickerFileType>? types)
    {
        if (types == null)
            return;
        foreach (FilePickerFileType t in types)
        {
            if (t.Patterns == null || t.Patterns.Count == 0)
                continue;
            // GTK globs are case sensitive: add the upper-case form too (clip.MP4)
            var pats = t.Patterns.SelectMany(p => new[] { p, p.ToUpperInvariant().Replace("*.", "*.") }).Distinct().ToList();
            args.Add("--file-filter=" + (t.Name ?? "Files") + " | " + string.Join(' ', pats));
        }
    }

    /// <summary>Runs zenity. Returns the chosen paths (empty = cancelled) or null when zenity itself failed.</summary>
    private static int _busy;

    private static async Task<List<string>?> RunZenityAsync(List<string> args)
    {
        // One dialog at a time: repeated clicks must not stack invisible dialogs.
        if (Interlocked.Exchange(ref _busy, 1) == 1)
            return [];
        try
        {
            string? sd = File.Exists("/usr/bin/systemd-run") ? "/usr/bin/systemd-run" : null;
            if (sd != null)
            {
                // Start zenity through the user's systemd manager: it runs with the login group (not this app's
                // odd primary group), so GTK can talk to the desktop portal.
                List<string>? r = await RunZenityOnce(args, sd);
                if (r != null)
                    return r;
            }
            return await RunZenityOnce(args, null);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private static async Task<List<string>?> RunZenityOnce(List<string> args, string? systemdRun)
    {
        try
        {
            var psi = new ProcessStartInfo(systemdRun ?? _zenity!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string a in args)
                psi.ArgumentList.Add(a);
            psi.Environment["GTK_USE_PORTAL"] = "0"; // the portal is what just failed
            // Make sure zenity can reach the X server even if this process lost XAUTHORITY / runtime dir.
            string runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? $"/run/user/{Environment.GetEnvironmentVariable("UID") ?? "1000"}";
            if (!Directory.Exists(runtime)) runtime = "/run/user/1000";
            psi.Environment["XDG_RUNTIME_DIR"] = runtime;
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("XAUTHORITY")) && Directory.Exists(runtime))
            {
                string? xa = Directory.EnumerateFiles(runtime, ".mutter-Xwaylandauth.*").FirstOrDefault();
                if (xa != null) psi.Environment["XAUTHORITY"] = xa;
            }
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
                psi.Environment["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=" + Path.Combine(runtime, "bus");
            if (systemdRun != null)
            {
                // Rebuild the command line: systemd-run --user ... -E VAR=... zenity <args>
                var original = psi.ArgumentList.ToList();
                psi.ArgumentList.Clear();
                foreach (string a in new[] { "--user", "--pipe", "--wait", "--quiet", "--collect" })
                    psi.ArgumentList.Add(a);
                foreach (string v in new[] { "DISPLAY", "XAUTHORITY", "WAYLAND_DISPLAY", "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS", "GTK_USE_PORTAL", "XDG_CURRENT_DESKTOP", "LANG" })
                    if (psi.Environment.TryGetValue(v, out string? ev) && !string.IsNullOrEmpty(ev))
                        psi.ArgumentList.Add("-E" + v + "=" + ev);
                psi.ArgumentList.Add(_zenity!);
                foreach (string a in original)
                    psi.ArgumentList.Add(a);
            }
            using Process? proc = Process.Start(psi);
            if (proc == null)
                return null;
            Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderr = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            string text = await stdout;
            string err = await stderr;
            Log(new InvalidOperationException($"zenity exit={proc.ExitCode} stderr={err.Replace('\n', ' ').Trim()} XAUTH={(psi.Environment.TryGetValue("XAUTHORITY", out string? xv) ? xv : Environment.GetEnvironmentVariable("XAUTHORITY"))}"));
            if (systemdRun != null && proc.ExitCode != 0 && proc.ExitCode != 1)
                return null;
            if (systemdRun != null && proc.ExitCode == 1 && err.Contains("Failed", StringComparison.Ordinal))
                return null;
            if (proc.ExitCode == 1) // cancelled / closed
                return [];
            if (proc.ExitCode != 0)
                return null;
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.TrimEnd('\r')).Where(s => s.Length > 0).ToList();
        }
        catch (Exception ex)
        {
            Log(ex);
            return null;
        }
    }
}
