namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SparkyEdit.Themes;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

/// <summary>What the user chose in the "unsaved changes" prompt.</summary>
internal enum SaveChoice
{
    Save,
    DontSave,
    Cancel,
}

/// <summary>The few dialogs the save service needs: two file pickers and the "Save changes?" prompt. UI thread only.</summary>
internal static class SparkyDialogs
{
    private static readonly FilePickerFileType ProjectFileType = new("SparkyEdit project") { Patterns = ["*" + SparkyFormat.Extension] };

    private static Window? Owner =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    /// <summary>
    /// Null when the user cancels (or there is no window to attach the picker to).
    /// <paramref name="startFolder"/> is where the picker opens (created if missing); null = the system default.
    /// </summary>
    public static async Task<string?> PickSavePathAsync(string suggestedFileName, string? startFolder = null)
    {
        IStorageProvider? provider = Owner?.StorageProvider;
        if (provider == null)
            return null;

        IStorageFolder? start = await TryGetFolderAsync(provider, startFolder, create: true);

        IStorageFile? file = await provider.SaveFilePickerSafeAsync(new FilePickerSaveOptions
        {
            Title = "Save project",
            SuggestedFileName = suggestedFileName,
            SuggestedStartLocation = start,
            DefaultExtension = SparkyFormat.Extension.TrimStart('.'),
            FileTypeChoices = [ProjectFileType],
            ShowOverwritePrompt = true,
        });

        return file?.TryGetLocalPath();
    }

    /// <summary>
    /// Null when the user cancels (or there is no window to attach the picker to).
    /// <paramref name="startFolder"/> is where the picker opens when it exists; null = the system default.
    /// </summary>
    public static async Task<string?> PickOpenPathAsync(string? startFolder = null)
    {
        IStorageProvider? provider = Owner?.StorageProvider;
        if (provider == null)
            return null;

        IStorageFolder? start = await TryGetFolderAsync(provider, startFolder, create: false);

        var files = await provider.OpenFilePickerSafeAsync(new FilePickerOpenOptions
        {
            Title = "Open project",
            AllowMultiple = false,
            FileTypeFilter = [ProjectFileType],
            SuggestedStartLocation = start,
        });

        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    /// <summary>
    /// A folder picker. Null when the user cancels (or there is no window to attach it to).
    /// <paramref name="startFolder"/> is where it opens when it exists; null = the system default.
    /// </summary>
    public static async Task<string?> PickFolderAsync(string title, string? startFolder = null)
    {
        IStorageProvider? provider = Owner?.StorageProvider;
        if (provider == null)
            return null;

        IStorageFolder? start = await TryGetFolderAsync(provider, startFolder, create: false);

        var folders = await provider.OpenFolderPickerSafeAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = start,
        });

        return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
    }

    /// <summary>A folder as the picker wants it. Null (= let the system choose) when there is none or it cannot be reached; never throws.</summary>
    private static async Task<IStorageFolder?> TryGetFolderAsync(IStorageProvider provider, string? folder, bool create)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return null;

        try
        {
            if (create)
                Directory.CreateDirectory(folder);
            else if (!Directory.Exists(folder))
                return null;

            return await provider.TryGetFolderFromPathAsync(folder);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Save] Could not use '{folder}' as the picker's start folder: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// A confirm / cancel question. True only when the confirm button was pressed; closing the dialog any other way (Esc, the X)
    /// counts as Cancel. Cancel has the focus, so Enter alone never confirms. <paramref name="owner"/> null = the application's main window.
    /// <paramref name="cancelText"/> is the label of the button that backs out (for a question that is itself about cancelling something, "Keep going" reads better than a second "Cancel").
    /// </summary>
    public static async Task<bool> ConfirmAsync(string title, string message, string confirmText, bool danger = true, Window? owner = null, string cancelText = "Cancel")
    {
        owner ??= Owner;
        if (owner == null)
            return false;

        bool confirmed = false;

        var window = new Window
        {
            Title = "SparkyEdit",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[1],
        };

        var confirm = new Button
        {
            Content = confirmText,
            MinWidth = 96,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Foreground = ThemeColors.OnStrong,
            Background = danger ? ThemeColors.Danger[6] : ThemeColors.Primary[8],
        };
        confirm.Click += (_, _) =>
        {
            confirmed = true;
            window.Close();
        };
        var cancel = new Button { Content = cancelText, MinWidth = 96, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => window.Close();

        var icon = StartupIcons.Make(StartupIcons.Choose(danger, StartupIcons.Warning, StartupIcons.Check), danger ? ThemeColors.Danger[9] : ThemeColors.Primary[9], 22);
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 1, 12, 0);

        var text = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = title,
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeColors.Neutral[13],
                },
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = ThemeColors.Neutral[9] },
            },
        };

        var header = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);
        header.Children.Add(text);

        window.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children =
            {
                header,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { confirm, cancel },
                },
            },
        };

        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.Close();
                e.Handled = true;
            }
        };
        window.Opened += (_, _) => cancel.Focus(); // the safe choice has focus

        await window.ShowDialog(owner);
        return confirmed;
    }

    /// <summary>Save / Don't save / Cancel. Closing the dialog any other way (Esc, the X) counts as Cancel.</summary>
    public static async Task<SaveChoice> AskSaveChangesAsync(string projectName)
    {
        Window? owner = Owner;
        if (owner == null)
            return SaveChoice.Cancel;

        SaveChoice choice = SaveChoice.Cancel;

        var window = new Window
        {
            Title = "SparkyEdit",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[1],
        };

        Button MakeButton(string text, SaveChoice result)
        {
            var button = new Button { Content = text, MinWidth = 96, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) =>
            {
                choice = result;
                window.Close();
            };
            return button;
        }

        Button saveButton = MakeButton("Save", SaveChoice.Save);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { saveButton, MakeButton("Don't save", SaveChoice.DontSave), MakeButton("Cancel", SaveChoice.Cancel) },
        };

        window.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = $"Save changes to \"{projectName}\"?",
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeColors.Neutral[13],
                },
                new TextBlock
                {
                    Text = "Your changes will be lost if you don't save them.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeColors.Neutral[9],
                },
                buttons,
            },
        };

        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.Close();
                e.Handled = true;
            }
        };
        window.Opened += (_, _) => saveButton.Focus();

        await window.ShowDialog(owner);
        return choice;
    }
}
