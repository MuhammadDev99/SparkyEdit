namespace SparkyEdit.Features;

using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// The interface language of the whole app (<see cref="AppSettings.Language"/>) and the one place that translates UI text.
/// <para>
/// English is the source language: the English text itself is the key. <see cref="T"/> returns the translation of a fixed text,
/// <see cref="F"/> the translation of a format template (<c>"Played on {0}."</c>) with its arguments filled in. A text that has no
/// translation (yet) is shown in English, so a missing entry is never an error: it only shows up as English text in an Arabic UI.
/// </para>
/// <para>
/// Right-to-left: a window that shows translated text sets <c>FlowDirection = Loc.FlowDirection</c> (or calls <see cref="ApplyFlow"/>) on its root.
/// Avalonia then mirrors the whole layout, including docks, margins and corner radii, so layout code keeps writing "left" and "right"
/// in layout terms. Things that are not text and must keep their direction (sliders, the timeline, anything that is a time or number axis)
/// set <see cref="FlowDirection.LeftToRight"/> on themselves. The timeline, viewer and keyframe canvases are GPU surfaces and always stay left to right.
/// </para>
/// Call <see cref="Start"/> once at startup (like <see cref="ThemeService"/>). The saved language is applied when <see cref="AppLauncher"/> loads the settings file.
/// Translations live in <c>Loc.Arabic.cs</c>; to translate a new text add its English text there and wrap the text in the UI with <see cref="T"/> / <see cref="F"/>.
/// </summary>
public static partial class Loc
{
    private static bool _started;
    private static AppLanguage _current = AppLanguage.English;

    /// <summary>The language in use right now.</summary>
    public static AppLanguage Current => _current;

    /// <summary>True when the language is written right to left (Arabic).</summary>
    public static bool IsRtl => _current == AppLanguage.Arabic;

    /// <summary>The flow direction a window or panel that shows translated text should use.</summary>
    public static FlowDirection FlowDirection => IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    /// <summary>Raised on the UI thread after <see cref="Current"/> changed. Windows built once (the settings window) rebuild themselves on it.</summary>
    public static event Action? LanguageChanged;

    /// <summary>
    /// The text in the current language. <paramref name="english"/> is returned as it is for English, and for any text without a translation.
    /// </summary>
    public static string T(string english)
    {
        if (_current == AppLanguage.English || string.IsNullOrEmpty(english))
            return english;
        return Arabic.TryGetValue(english, out string? translated) ? translated : english;
    }

    /// <summary>
    /// A format template in the current language with <paramref name="args"/> filled in (<c>Loc.F("Played on {0}.", name)</c>).
    /// Never throws: a template that does not fit its arguments is returned as it is.
    /// </summary>
    public static string F(string englishTemplate, params object?[] args)
    {
        string template = T(englishTemplate);
        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    /// <summary>Sets <see cref="FlowDirection"/> on <paramref name="root"/> (a window or the root of a panel).</summary>
    public static void ApplyFlow(Control root) => root.FlowDirection = FlowDirection;

    /// <summary>The display name of <paramref name="language"/>, always in that language itself (so a person who cannot read the current one can still find theirs).</summary>
    public static string NativeName(AppLanguage language) => language switch
    {
        AppLanguage.Arabic => "\u0627\u0644\u0639\u0631\u0628\u064A\u0629",
        _ => "English",
    };

    /// <summary>Follows the settings from now on. The settings file is read later by <see cref="AppLauncher"/>, which raises <c>Changed</c>; that applies the saved language.</summary>
    public static void Start()
    {
        if (_started)
            return;
        _started = true;

        SettingsStore.Instance.Changed += settings => Apply(settings.Language);
        Apply(SettingsStore.Instance.Current.Language);
    }

    /// <summary>Switches the app to <paramref name="language"/>. Safe to call from any thread, and when it already is that language.</summary>
    public static void Apply(AppLanguage language)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Apply(language));
            return;
        }

        ApplyNow(language);
    }

    /// <summary>The body of <see cref="Apply"/> without the hop to the UI thread (the caller is on it; the self test calls it directly).</summary>
    internal static void ApplyNow(AppLanguage language)
    {
        if (language == _current)
            return;

        _current = language;
        try
        {
            // Only the UI culture: the number and date formats stay those of the computer (digits are not changed to Arabic-Indic ones).
            CultureInfo ui = CultureInfo.GetCultureInfo(language == AppLanguage.Arabic ? "ar" : "en");
            CultureInfo.DefaultThreadCurrentUICulture = ui;
            CultureInfo.CurrentUICulture = ui;
        }
        catch (CultureNotFoundException)
        {
            // Invariant-globalization builds have no "ar": the strings below do not depend on it.
        }

        LanguageChanged?.Invoke();
    }

    // ---- Words that depend on a number ----

    /// <summary>"30 seconds" / "\u0663\u0660 \u062B\u0627\u0646\u064A\u0629": a number of seconds with the right plural form.</summary>
    public static string Seconds(int n) => IsRtl
        ? ArabicCount(n, "\u062B\u0627\u0646\u064A\u0629 \u0648\u0627\u062D\u062F\u0629", "\u062B\u0627\u0646\u064A\u062A\u0627\u0646", "\u062B\u0648\u0627\u0646\u064D", "\u062B\u0627\u0646\u064A\u0629")
        : n == 1 ? "1 second" : $"{n} seconds";

    /// <summary>A number of minutes with the right plural form.</summary>
    public static string Minutes(int n) => IsRtl
        ? ArabicCount(n, "\u062F\u0642\u064A\u0642\u0629 \u0648\u0627\u062D\u062F\u0629", "\u062F\u0642\u064A\u0642\u062A\u0627\u0646", "\u062F\u0642\u0627\u0626\u0642", "\u062F\u0642\u064A\u0642\u0629")
        : n == 1 ? "1 minute" : $"{n} minutes";

    /// <summary>The Arabic plural rules for a counted noun: 1 and 2 have their own words (no number written), 3 to 10 take the plural, 11 and more the singular after the number.</summary>
    private static string ArabicCount(int n, string one, string two, string few, string many)
    {
        if (n == 1)
            return one;
        if (n == 2)
            return two;
        return n >= 3 && n <= 10 ? $"{n} {few}" : $"{n} {many}";
    }

    /// <summary>Joins two parts of a duration ("1 minute 30 seconds"; in Arabic the second part is joined with the word for "and").</summary>
    public static string JoinParts(string first, string second) => IsRtl ? $"{first} \u0648{second}" : $"{first} {second}";
}
