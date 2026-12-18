using Avalonia.Media;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using SparkyEdit.Features;
using SparkyEdit.Themes;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace SparkyEdit.TimelinePanel.Core.Dev;

/// <summary>
/// Tests for the pure parts of the startup window (see section 8 of Startup.Blueprint.cs): PeekHeader, ProjectScanner,
/// NewProjectValidator, the command-line argument rule and the light / dark theme (ThemeColors, AppSettings.Theme). Uses a temp folder only; never touches %AppData% or the real projects folder.
/// Not covered here (needs the real recent.json): RecentProjectsStore. Not covered at all: the window and the hand-off (manual checks).
/// </summary>
public class StartupTests : ITest
{
    private static int _passed;
    private static int _failed;

    public static void Test()
    {
        TestLogic();
        TestPerformance();
    }

    public static void TestLogic()
    {
        SparkyLogger.Log("==============================================", group: "Tests");
        SparkyLogger.Log("Running startup window tests", group: "Tests");
        SparkyLogger.Log("==============================================\n", group: "Tests");

        _passed = _failed = 0;
        string temp = Path.Combine(Path.GetTempPath(), "sparky-startup-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            PeekHeaderTests(temp);
            ScannerTests(temp);
            ValidatorTests(temp);
            ArgumentTests();
            ThemeTests();
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }

        SparkyLogger.Log($"\nStartup tests: {_passed} passed, {_failed} failed\n", group: "Tests");
    }

    public static void TestPerformance()
    {
        // The whole point of PeekHeader: a huge file costs a few KB. Prove it with a 20 MB body after the header.
        string temp = Path.Combine(Path.GetTempPath(), "sparky-startup-perf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            string path = Path.Combine(temp, "Big.sparky");
            using (var w = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                w.Write("{\"Format\":\"sparky\",\"FormatVersion\":1,\"WrittenBy\":\"t\",\"SavedAtUtc\":\"2026-01-01T00:00:00Z\",\"Project\":{\"Name\":\"Big\"},\"Assets\":[");
                string filler = new('x', 1000);
                for (int i = 0; i < 20_000; i++)
                    w.Write((i == 0 ? "" : ",") + "\"" + filler + "\"");
                w.Write("],\"Timelines\":[]}");
            }

            var clock = System.Diagnostics.Stopwatch.StartNew();
            ProjectPeek peek = SparkyIo.PeekHeader(path);
            clock.Stop();
            Check("PeekHeader of a ~20 MB file reads the header", peek.Name == "Big" && peek.FormatVersion == 1);
            SparkyLogger.Log($"   PeekHeader on {new FileInfo(path).Length / 1_000_000} MB took {clock.ElapsedMilliseconds} ms (should be a few ms)", group: "Tests");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }
    }

    // ---- PeekHeader ----

    private static string Write(string folder, string name, string text)
    {
        string path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    private static SparkyFileErrorCode? PeekCode(string path)
    {
        try
        {
            SparkyIo.PeekHeader(path);
            return null;
        }
        catch (SparkyFileException ex)
        {
            return ex.Error.Code;
        }
    }

    private static void PeekHeaderTests(string temp)
    {
        string valid = Write(temp, "valid.sparky",
            "{\"Format\":\"sparky\",\"FormatVersion\":1,\"WrittenBy\":\"SparkyEdit 0.1.0\",\"SavedAtUtc\":\"2026-10-13T09:31:00.0000000Z\"," +
            "\"Project\":{\"Name\":\"My Film\",\"ActiveTimelineId\":3},\"Assets\":[],\"Timelines\":[]}");
        ProjectPeek peek = SparkyIo.PeekHeader(valid);
        Check("valid v1: name", peek.Name == "My Film");
        Check("valid v1: version", peek.FormatVersion == 1);
        Check("valid v1: writer", peek.WrittenBy == "SparkyEdit 0.1.0");
        Check("valid v1: savedAt kept as text", peek.SavedAtUtc == "2026-10-13T09:31:00.0000000Z");

        string camel = Write(temp, "camel.sparky", "{\"format\":\"sparky\",\"formatVersion\":1,\"project\":{\"name\":\"Camel\"},\"assets\":[]}");
        Check("property names are matched ignoring case", SparkyIo.PeekHeader(camel).Name == "Camel");

        // Header-only prefix: stops at "Assets", so a file cut off there is still accepted by PeekHeader (the real open finds the damage).
        string prefix = Write(temp, "prefix.sparky", "{\"Format\":\"sparky\",\"FormatVersion\":1,\"Project\":{\"Name\":\"P\"},\"Assets\":[{\"Id\":1,");
        Check("a header-only prefix is enough", SparkyIo.PeekHeader(prefix).Name == "P");

        Check("missing file -> NotFound", PeekCode(Path.Combine(temp, "nope.sparky")) == SparkyFileErrorCode.NotFound);
        Check("wrong magic -> NotASparkyFile", PeekCode(Write(temp, "magic.sparky", "{\"Format\":\"other\",\"FormatVersion\":1}")) == SparkyFileErrorCode.NotASparkyFile);
        Check("not JSON -> NotASparkyFile", PeekCode(Write(temp, "text.sparky", "hello world")) == SparkyFileErrorCode.NotASparkyFile);
        Check("JSON array -> NotASparkyFile", PeekCode(Write(temp, "array.sparky", "[1,2,3]")) == SparkyFileErrorCode.NotASparkyFile);
        Check("version too new -> TooNew", PeekCode(Write(temp, "new.sparky", "{\"Format\":\"sparky\",\"FormatVersion\":999,\"Assets\":[]}")) == SparkyFileErrorCode.TooNew);
        Check("version 0 -> TooOld", PeekCode(Write(temp, "old.sparky", "{\"Format\":\"sparky\",\"FormatVersion\":0,\"Assets\":[]}")) == SparkyFileErrorCode.TooOld);
        Check("no version -> Corrupt", PeekCode(Write(temp, "nover.sparky", "{\"Format\":\"sparky\",\"Assets\":[]}")) == SparkyFileErrorCode.Corrupt);
        Check("cut off inside the header -> Corrupt", PeekCode(Write(temp, "cut.sparky", "{\"Format\":\"sparky\",\"FormatVersion\":1,\"WrittenBy\":\"Spar")) == SparkyFileErrorCode.Corrupt);
    }

    // ---- ProjectScanner ----

    private static void ScannerTests(string temp)
    {
        string root = Path.Combine(temp, "projects");
        Write(root, Path.Combine("A", "A.sparky"), "x");
        Write(root, Path.Combine("A", "B.sparky"), "x");            // wrong name for its folder: ignored
        Write(root, Path.Combine("C", "deep", "C.sparky"), "x");    // two levels down: ignored
        Write(root, Path.Combine("D", "D.sparky"), "x");
        File.SetLastWriteTimeUtc(Path.Combine(root, "A", "A.sparky"), DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(Path.Combine(root, "D", "D.sparky"), DateTime.UtcNow.AddDays(-1));

        var found = ProjectScanner.Instance.ScanAsync(root, CancellationToken.None).GetAwaiter().GetResult();
        Check("scanner finds Root/Name/Name.sparky only", found.Select(f => f.Name).OrderBy(n => n).SequenceEqual(["A", "D"]));
        Check("scanner sorts newest first", found.Count == 2 && found[0].Name == "D");
        Check("missing root = empty", ProjectScanner.Instance.ScanAsync(Path.Combine(temp, "missing"), CancellationToken.None).GetAwaiter().GetResult().Count == 0);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Check("cancelled scan returns nothing", ProjectScanner.Instance.ScanAsync(root, cts.Token).GetAwaiter().GetResult().Count == 0);
    }

    // ---- NewProjectValidator ----

    private static void ValidatorTests(string temp)
    {
        Check("empty name", NewProjectValidator.Check("  ", temp).Problem == NewProjectProblem.NameEmpty);
        Check("empty folder", NewProjectValidator.Check("X", "").Problem == NewProjectProblem.FolderEmpty);
        Check("relative folder", NewProjectValidator.Check("X", "some/relative").Problem == NewProjectProblem.FolderInvalid);

        NewProjectCheck ok = NewProjectValidator.Check("My Film", temp);
        Check("plain name is fine", ok.Problem == NewProjectProblem.None && !ok.WillRename);
        Check("final path is Folder/Name/Name.sparky", ok.FinalPath == Path.Combine(temp, "My Film", "My Film.sparky"));

        Check("illegal characters are sanitized, not rejected", NewProjectValidator.Check("a/b:c", temp).Problem == NewProjectProblem.None);
        Check("reserved name gets a prefix", NewProjectValidator.Check("CON", temp).FinalPath == Path.Combine(temp, "_CON", "_CON.sparky"));

        Write(temp, Path.Combine("Taken", "Taken.sparky"), "x");
        NewProjectCheck second = NewProjectValidator.Check("Taken", temp);
        Check("taken name -> (2) and WillRename", second.WillRename && second.FinalPath == Path.Combine(temp, "Taken (2)", "Taken (2).sparky"));

        Write(temp, Path.Combine("Taken (2)", "Taken (2).sparky"), "x");
        Check("taken (2) -> (3)", NewProjectValidator.Check("Taken", temp).FinalPath == Path.Combine(temp, "Taken (3)", "Taken (3).sparky"));

        string longFolder = Path.Combine(temp, new string('f', 200));
        Check("too long path is rejected", NewProjectValidator.Check(new string('n', 80), longFolder).Problem == NewProjectProblem.FolderInvalid);

        Check("writable folder passes the probe", NewProjectValidator.CheckWritable(Path.Combine(temp, "new-parent")) == null);
    }

    // ---- launcher arguments ----

    private static void ArgumentTests()
    {
        Check("no args", AppLauncher.FindProjectArgument(null) == null && AppLauncher.FindProjectArgument([]) == null);
        Check("first .sparky wins", AppLauncher.FindProjectArgument(["--x", "a.SPARKY", "b.sparky"]) == "a.SPARKY");
        Check("other arguments are ignored", AppLauncher.FindProjectArgument(["--x", "movie.mp4"]) == null);
    }

    // ---- light / dark theme ----

    private static double Luminance(Color c)
    {
        static double F(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return (0.2126 * F(c.R)) + (0.7152 * F(c.G)) + (0.0722 * F(c.B));
    }

    private static double Contrast(Color a, Color b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static void ThemeTests()
    {
        bool wasLight = ThemeColors.IsLight;
        int changes = 0;
        void count() => changes++;
        try
        {
            ThemeColors.Apply(false);
            Color darkSurface = ThemeColors.Neutral[1].Color;
            Color darkText = ThemeColors.Neutral[13].Color;
            Color darkFill = ThemeColors.Cyan[8].Color;
            Color darkTint = ThemeColors.Danger[1].Color;
            var sameBrush = ThemeColors.Neutral[1];

            ThemeColors.Changed += count;
            ThemeColors.Apply(false);
            Check("theme: applying the current theme again raises nothing", changes == 0);

            ThemeColors.Apply(true);
            Check("theme: switching raises Changed once", changes == 1 && ThemeColors.IsLight);
            Check("theme: the brush objects survive (controls keep repainting from the same brush)", ReferenceEquals(sameBrush, ThemeColors.Neutral[1]));
            Check("theme: light surface is lighter than the dark one", Luminance(ThemeColors.Neutral[1].Color) > Luminance(darkSurface));
            Check("theme: light primary text has >= 7:1 contrast on the surface", Contrast(ThemeColors.Neutral[13].Color, ThemeColors.Neutral[1].Color) >= 7.0);
            Check("theme: light secondary text has >= 4.5:1 contrast on the surface", Contrast(ThemeColors.Neutral[10].Color, ThemeColors.Neutral[1].Color) >= 4.5);
            Check("theme: dark primary text has >= 7:1 contrast on the surface", Contrast(darkText, darkSurface) >= 7.0);
            Check("theme: accent fills stay the same", ThemeColors.Cyan[8].Color == darkFill);
            Check("theme: accent tints become pale, so their text can be dark", Luminance(ThemeColors.Danger[1].Color) > Luminance(darkTint) && Luminance(ThemeColors.Danger[10].Color) < Luminance(ThemeColors.Danger[1].Color));
            Check("theme: text on an accent fill reads in both themes", Contrast(ThemeColors.OnAccent.Color, ThemeColors.Cyan[8].Color) >= 7.0 && Contrast(ThemeColors.OnAccent.Color, ThemeColors.Primary[8].Color) >= 6.0);

            ThemeColors.Apply(false);
            Check("theme: back to dark restores the exact original colours", ThemeColors.Neutral[1].Color == darkSurface && ThemeColors.Neutral[13].Color == darkText && ThemeColors.Danger[1].Color == darkTint && changes == 2);

            Check("settings: the default theme is System", new AppSettings().Theme == AppThemeMode.System);
            var json = new JsonSerializerSettings { Converters = { new StringEnumConverter() } };
            string text = JsonConvert.SerializeObject(new AppSettings { Theme = AppThemeMode.Light }, json);
            Check("settings: the theme is saved by name", text.Contains("\"Theme\": \"Light\"") || text.Contains("\"Theme\":\"Light\""));
            Check("settings: it reads back", JsonConvert.DeserializeObject<AppSettings>(text, json)?.Theme == AppThemeMode.Light);
            string sysText = JsonConvert.SerializeObject(new AppSettings { Theme = AppThemeMode.System }, json);
            Check("settings: System theme is saved by name", sysText.Contains("\"Theme\": \"System\"") || sysText.Contains("\"Theme\":\"System\""));
            Check("settings: System theme reads back", JsonConvert.DeserializeObject<AppSettings>(sysText, json)?.Theme == AppThemeMode.System);
            Check("settings: an older file without a theme reads as System", JsonConvert.DeserializeObject<AppSettings>("{\"ShowStartupWindow\":false}", json)?.Theme == AppThemeMode.System);
        }
        finally
        {
            ThemeColors.Changed -= count;
            ThemeColors.Apply(wasLight);
        }
    }

    private static void Check(string name, bool condition)
    {
        if (condition)
        {
            _passed++;
            SparkyLogger.Log($"   ok   {name}", group: "Tests");
        }
        else
        {
            _failed++;
            SparkyLogger.Log($"   FAIL {name}", group: "Tests");
        }
    }
}
