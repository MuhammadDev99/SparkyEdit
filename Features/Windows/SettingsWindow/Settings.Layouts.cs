namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

// The "Saved layouts" setting (Layout page): panel layouts saved by name, each with Load / Rename / Delete.
public sealed partial class SettingsWindow
{
    // The layout that was loaded last, so its row can say "Current" for as long as the layout on screen is still that one.
    private static string? s_currentLayoutName;
    private static string? s_currentLayoutJson;

    /// <summary>
    /// A plain list of the saved layouts (no fixed slots). "Save Layout" asks for a name and stores the panel layout on screen now (open panels, where they sit,
    /// floating windows). A row has Load, Rename and Delete (Delete asks to be clicked twice); double-clicking a row loads it. Everything writes straight to
    /// the store, like every setting, and <paramref name="refreshers"/> redraws the list whenever the store changes.
    /// </summary>
    private static Control MakeSavedLayouts(List<Action> refreshers, ISettingsOperations store, Action<Action> runChange)
    {
        const int Max = SavedWorkspaceLayouts.MaxCount;

        var root = new StackPanel { Spacing = 10 };
        var saveBtn = new Button { Content = Loc.T("Save Layout"), FontSize = 14, Padding = new Thickness(16, 8), VerticalAlignment = VerticalAlignment.Center };
        var hint = new TextBlock { FontSize = 13, Foreground = ThemeColors.Neutral[9], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), IsVisible = false };
        var status = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var rows = new StackPanel { Spacing = 6 };

        IReadOnlyList<SavedWorkspaceLayout>? shown = null; // the list the rows were last drawn from
        string? shownCurrent = null; // which row said "Current" at that time
        Button? armed = null; // the Delete button waiting for its second click
        DispatcherTimer? armTimer = null;

        void Say(string text)
        {
            status.Text = text;
            status.IsVisible = text.Length > 0;
        }

        void Disarm()
        {
            armTimer?.Stop();
            armTimer = null;
            if (armed != null)
            {
                armed.Content = Loc.T("Delete");
                armed = null;
            }
        }

        // The name of the layout that is still on screen unchanged, if any
        string? CurrentName() =>
            s_currentLayoutName != null && s_currentLayoutJson != null && string.Equals(store.Current.WorkspaceLayoutJson, s_currentLayoutJson, StringComparison.Ordinal)
                ? s_currentLayoutName
                : null;

        bool NameTaken(string name, int exceptIndex)
        {
            IReadOnlyList<SavedWorkspaceLayout> list = store.Current.SavedLayouts;
            for (int i = 0; i < list.Count; i++)
            {
                if (i != exceptIndex && string.Equals(list[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // The layout on screen. From the startup window there is no editor yet: the layout the editor will open with.
        string CurrentLayoutJson()
        {
            if (DockWorkspaceManager.Current is { } workspace)
                return workspace.CaptureLayoutJson();
            AppSettings s = store.Current;
            return s.WorkspaceLayoutJson.Length > 0 ? s.WorkspaceLayoutJson : DockTreeOps.Serialize(DockPresets.Create(s.ActiveWorkspace));
        }

        string NextDefaultName()
        {
            for (int n = 1; n <= Max + 1; n++)
            {
                string candidate = Loc.T("Layout") + " " + n;
                if (!NameTaken(candidate, -1))
                    return candidate;
            }
            return Loc.T("Layout");
        }

        async Task SaveCurrent()
        {
            if (store.Current.SavedLayouts.Count >= Max)
                return;

            string? typed = await LayoutNameWindow.Prompt(TopLevel.GetTopLevel(saveBtn) as Window, "Save Layout", NextDefaultName());
            string name = SavedWorkspaceLayouts.CleanName(typed);
            if (name.Length == 0)
                return;
            if (NameTaken(name, -1))
            {
                Say(Loc.F("A layout called \"{0}\" already exists. Choose another name.", name));
                return;
            }

            string json = CurrentLayoutJson();
            store.Update(s => s.SavedLayouts.Count >= Max ? s : s with { SavedLayouts = [.. s.SavedLayouts, new SavedWorkspaceLayout(name, json)] });

            // What is on screen is exactly what was just saved
            s_currentLayoutName = name;
            s_currentLayoutJson = store.Current.WorkspaceLayoutJson;
            Refresh();
            Say(Loc.F("Saved \"{0}\".", name));
        }

        void Load(SavedWorkspaceLayout item, Control anchor)
        {
            // The page greys out while the layout is being changed (see runChange) and comes back when everything has settled
            runChange(() =>
            {
                if (DockWorkspaceManager.Current is { } workspace)
                {
                    if (!workspace.ApplySavedLayout(item.Json))
                    {
                        Say(Loc.F("\"{0}\" could not be read, so the layout was not changed.", item.Name));
                        return;
                    }
                    s_currentLayoutName = item.Name;
                    s_currentLayoutJson = store.Current.WorkspaceLayoutJson;
                    Say(Loc.F("Loaded \"{0}\".", item.Name));
                }
                else
                {
                    // The startup window: no editor yet. The editor opens with this layout.
                    store.Update(s => s with { WorkspaceLayoutJson = item.Json });
                    s_currentLayoutName = item.Name;
                    s_currentLayoutJson = item.Json;
                    Say(Loc.F("\"{0}\" will be used when the editor opens.", item.Name));
                }
                Refresh();
            });
        }

        async Task Rename(int index, SavedWorkspaceLayout item, Control anchor)
        {
            string? typed = await LayoutNameWindow.Prompt(TopLevel.GetTopLevel(anchor) as Window, "Rename Layout", item.Name);
            string name = SavedWorkspaceLayouts.CleanName(typed);
            if (name.Length == 0 || name == item.Name)
                return;
            if (NameTaken(name, index))
            {
                Say(Loc.F("A layout called \"{0}\" already exists. Choose another name.", name));
                return;
            }

            store.Update(s => index < s.SavedLayouts.Count && s.SavedLayouts[index] == item
                ? s with { SavedLayouts = s.SavedLayouts.Select((l, i) => i == index ? l with { Name = name } : l).ToList() }
                : s);
            if (string.Equals(s_currentLayoutName, item.Name, StringComparison.Ordinal))
                s_currentLayoutName = name;
            Refresh();
            Say(Loc.F("Renamed to \"{0}\".", name));
        }

        void Delete(int index, SavedWorkspaceLayout item, Button button)
        {
            if (!ReferenceEquals(armed, button))
            {
                // First click: ask for a second one, so a slip does not lose a layout
                Disarm();
                armed = button;
                button.Content = Loc.T("Click again to delete");
                armTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                armTimer.Tick += (_, _) => Disarm();
                armTimer.Start();
                return;
            }

            Disarm();
            store.Update(s => index < s.SavedLayouts.Count && s.SavedLayouts[index] == item
                ? s with { SavedLayouts = s.SavedLayouts.Where((_, i) => i != index).ToList() }
                : s);
            if (string.Equals(s_currentLayoutName, item.Name, StringComparison.Ordinal))
            {
                s_currentLayoutName = null;
                s_currentLayoutJson = null;
            }
            Refresh();
            Say(Loc.F("Deleted \"{0}\".", item.Name));
        }

        Button RowButton(string text) => new() { Content = Loc.T(text), FontSize = 13, Padding = new Thickness(12, 6), VerticalAlignment = VerticalAlignment.Center };

        Control Row(int index, SavedWorkspaceLayout item, bool isCurrent)
        {
            var name = new TextBlock
            {
                Text = item.Name,
                FontSize = 14,
                FontWeight = FontWeight.Medium,
                Foreground = ThemeColors.Neutral[14],
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            left.Children.Add(name);
            if (isCurrent)
            {
                left.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(8, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = ThemeColors.Primary[4],
                    Child = new TextBlock { Text = Loc.T("Current"), FontSize = 11, Foreground = ThemeColors.Primary[10] },
                });
            }

            Button load = RowButton("Load");
            Button rename = RowButton("Rename");
            Button delete = RowButton("Delete");
            load.Click += (_, _) => Load(item, load);
            rename.Click += async (_, _) => await Rename(index, item, rename);
            delete.Click += (_, _) => Delete(index, item, delete);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { load, rename, delete } };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(left, 0);
            Grid.SetColumn(buttons, 1);
            grid.Children.Add(left);
            grid.Children.Add(buttons);

            var frame = new Border
            {
                MinHeight = 46,
                Padding = new Thickness(14, 6, 10, 6),
                CornerRadius = new CornerRadius(8),
                Background = ThemeColors.Neutral[3],
                BorderBrush = isCurrent ? ThemeColors.Primary[7] : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Child = grid,
            };
            frame.DoubleTapped += (_, e) =>
            {
                // A double click on the row itself (not on one of its buttons) loads it
                if (e.Source is Visual v && v.FindAncestorOfType<Button>() == null)
                    Load(item, frame);
            };
            return frame;
        }

        void Refresh()
        {
            IReadOnlyList<SavedWorkspaceLayout> list = store.Current.SavedLayouts;
            bool full = list.Count >= Max;
            saveBtn.IsEnabled = !full;
            hint.IsVisible = full;
            hint.Text = full ? Loc.T("Delete a layout to save another one.") : string.Empty;

            string? current = CurrentName();
            if (ReferenceEquals(list, shown) && string.Equals(current, shownCurrent, StringComparison.Ordinal))
                return; // the store changed for another reason (the layout was edited, say)

            shown = list;
            shownCurrent = current;
            Disarm();
            rows.Children.Clear();
            if (list.Count == 0)
            {
                rows.Children.Add(new TextBlock
                {
                    Text = Loc.T("No saved layouts yet."),
                    FontSize = 14,
                    FontStyle = FontStyle.Italic,
                    Foreground = ThemeColors.Neutral[9],
                    Margin = new Thickness(2, 4, 0, 0),
                });
                return;
            }
            for (int i = 0; i < list.Count; i++)
                rows.Children.Add(Row(i, list[i], current != null && string.Equals(list[i].Name, current, StringComparison.Ordinal)));
        }

        saveBtn.Click += async (_, _) => await SaveCurrent();

        var top = new StackPanel { Orientation = Orientation.Horizontal, Children = { saveBtn, hint } };
        root.Children.Add(top);
        root.Children.Add(status);
        root.Children.Add(rows);

        refreshers.Add(Refresh);
        Refresh();
        return root;
    }

    /// <summary>The preset layouts (Editing, Color, Audio, ...) as buttons, so they stay one click away now that the top bar has no Workspaces menu.</summary>
    private static Control MakePresetButtons(Action<string> apply)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (string preset in DockPresets.Names)
        {
            string name = preset;
            var button = new Button { Content = Loc.T(name), FontSize = 14, Padding = new Thickness(16, 8), Margin = new Thickness(0, 0, 8, 8) };
            button.Click += (_, _) => apply(name);
            wrap.Children.Add(button);
        }
        return wrap;
    }
}

/// <summary>Small modal dialog that asks for a layout name. Resolves to the typed name, or null when cancelled.</summary>
internal static class LayoutNameWindow
{
    public static Task<string?> Prompt(Window? owner, string title, string currentName)
    {
        var tcs = new TaskCompletionSource<string?>();
        string? result = null;

        var nameBox = new TextBox
        {
            Text = currentName,
            Foreground = ThemeColors.Neutral[14],
            PlaceholderText = Loc.T("Layout name"),
            MaxLength = SavedWorkspaceLayouts.MaxNameLength,
        };

        var window = new Window
        {
            Title = Loc.T(title),
            Width = 400,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Background = ThemeColors.Neutral[2],
            RequestedThemeVariant = ThemeService.CurrentVariant,
        };

        void Confirm()
        {
            result = (nameBox.Text ?? string.Empty).Trim();
            window.Close();
        }

        var ok = new Button { Content = Loc.T("OK"), Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsDefault = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => Confirm();
        var cancel = new Button { Content = Loc.T("Cancel"), Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => window.Close();

        var content = new StackPanel { Margin = new Thickness(16), Spacing = 6 };
        content.Children.Add(new TextBlock { Text = Loc.T("Name"), FontSize = 11, Foreground = ThemeColors.Neutral[10] });
        content.Children.Add(nameBox);
        content.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
            Children = { ok, cancel },
        });
        window.Content = content;

        window.Opened += (_, _) =>
        {
            nameBox.Focus();
            nameBox.SelectAll();
        };
        window.Closed += (_, _) => tcs.TrySetResult(result);

        if (owner != null)
            _ = window.ShowDialog(owner);
        else
            window.Show();
        return tcs.Task;
    }
}
