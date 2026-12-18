namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.Features;
using System;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// <c>SparkyEdit --loc-test</c> checks the interface languages without a window or GPU: every Arabic text has the same
/// <c>{n}</c> placeholders as its English text (a mismatch would throw or drop an argument at run time), the lookup falls back to
/// English for a missing text, the plural forms of the auto save interval, and the right-to-left flow.
/// </summary>
public static class LocalizationSelfTest
{
    public const string Flag = "--loc-test";

    public static int Run(string[] args)
    {
        try
        {
            TestTable();
            TestLookup();
            TestDurations();
            Console.WriteLine("LocalizationSelfTest: all passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"LocalizationSelfTest FAILED: {ex.Message}\n{ex}");
            return 1;
        }
        finally
        {
            Loc.ApplyNow(AppLanguage.English);
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            throw new InvalidOperationException($"Check failed: {name}");
    }

    private static string[] Placeholders(string text) =>
        Regex.Matches(text, @"\{(\d+)").Select(m => m.Groups[1].Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private static void TestTable()
    {
        Check("the Arabic table is not empty", Loc.Arabic.Count >= 80);
        foreach ((string english, string arabic) in Loc.Arabic)
        {
            Check($"Arabic text of \"{english}\" is not empty", !string.IsNullOrWhiteSpace(arabic));
            Check($"placeholders of \"{english}\" match", Placeholders(english).SequenceEqual(Placeholders(arabic)));
            // an entry is either really Arabic or a name that stays as it is ("Sketchfab")
            Check($"\"{english}\" is translated", arabic == english || arabic.Any(c => c >= '\u0600' && c <= '\u06FF'));
        }
    }

    private static void TestLookup()
    {
        Loc.ApplyNow(AppLanguage.English);
        Check("English is left to right", !Loc.IsRtl && Loc.FlowDirection == Avalonia.Media.FlowDirection.LeftToRight);
        Check("English text is returned as it is", Loc.T("General") == "General");
        Check("English format", Loc.F("Played on {0}.", "X") == "Played on X.");

        Loc.ApplyNow(AppLanguage.Arabic);
        Check("Arabic is right to left", Loc.IsRtl && Loc.FlowDirection == Avalonia.Media.FlowDirection.RightToLeft);
        Check("Arabic text differs from English", Loc.T("General") != "General");
        Check("a text without a translation falls back to English", Loc.T("no such text in the table") == "no such text in the table");
        string played = Loc.F("Played on {0}.", "X");
        Check("Arabic format keeps its argument", played.Contains('X') && played != "Played on X.");
        Check("a template that does not fit its arguments does not throw", Loc.F("Played on {0} {1}.", "X").Length > 0);
        Check("the language names are in their own language", Loc.NativeName(AppLanguage.English) == "English" && Loc.NativeName(AppLanguage.Arabic) != "Arabic");
    }

    private static void TestDurations()
    {
        Loc.ApplyNow(AppLanguage.English);
        Check("English 30 s", AutoSaveLimits.Describe(30) == "30 seconds");
        Check("English 1 min", AutoSaveLimits.Describe(60) == "1 minute");
        Check("English 1 min 30 s", AutoSaveLimits.Describe(90) == "1 minute 30 seconds");
        Check("English 2 min 30 s", AutoSaveLimits.Describe(150) == "2 minutes 30 seconds");
        Check("English 5 min", AutoSaveLimits.Describe(300) == "5 minutes");

        Loc.ApplyNow(AppLanguage.Arabic);
        Check("Arabic 30 s (11 and more: singular after the number)", AutoSaveLimits.Describe(30) == "30 \u062B\u0627\u0646\u064A\u0629");
        Check("Arabic 1 min (one: no number)", AutoSaveLimits.Describe(60) == "\u062F\u0642\u064A\u0642\u0629 \u0648\u0627\u062D\u062F\u0629");
        Check("Arabic 2 min (dual: no number)", AutoSaveLimits.Describe(120) == "\u062F\u0642\u064A\u0642\u062A\u0627\u0646");
        Check("Arabic 3 min (3 to 10: plural)", AutoSaveLimits.Describe(180) == "3 \u062F\u0642\u0627\u0626\u0642");
        Check("Arabic 1 min 30 s (joined with the word for and)", AutoSaveLimits.Describe(90) == "\u062F\u0642\u064A\u0642\u0629 \u0648\u0627\u062D\u062F\u0629 \u0648" + "30 \u062B\u0627\u0646\u064A\u0629");
    }
}
