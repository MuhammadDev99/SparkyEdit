namespace SparkyEdit.Features;

using Avalonia.Controls;
using Avalonia.Layout;
using System;
using System.Collections.Generic;

// The language dropdown of Settings > General. Part of the settings window (see Settings.Window.cs).
public sealed partial class SettingsWindow
{
    /// <summary>
    /// The interface language selector. Each language is listed by its own name (always in that language, see <see cref="Loc.NativeName"/>),
    /// so a person who cannot read the current language can still find theirs. Choosing one writes the setting; <see cref="Loc"/> then switches
    /// the app and the settings window rebuilds itself in the new language and direction.
    /// </summary>
    private static Control MakeLanguageChoice(List<Action> refreshers, ISettingsOperations store)
    {
        AppLanguage[] languages = [AppLanguage.English, AppLanguage.Arabic];
        var combo = new ComboBox
        {
            MinWidth = 260,
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Left,
            ItemsSource = Array.ConvertAll(languages, Loc.NativeName),
        };
        bool updating = false; // setting the box from the store must not write back to the store

        void Refresh()
        {
            updating = true;
            try
            {
                int idx = Array.IndexOf(languages, store.Current.Language);
                combo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            finally
            {
                updating = false;
            }
        }

        combo.SelectionChanged += (_, _) =>
        {
            if (updating || combo.SelectedIndex < 0 || combo.SelectedIndex >= languages.Length)
                return;
            AppLanguage picked = languages[combo.SelectedIndex];
            store.Update(s => s with { Language = picked });
        };

        refreshers.Add(Refresh);
        Refresh();
        return combo;
    }
}
