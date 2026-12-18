namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Styling;
using SparkyEdit.Themes;
using System;

/// <summary>
/// The "Edit Text" window of a <see cref="TextAsset"/> (Add Text in the asset panel, or asset card -> right click -> Edit Text...): the same controls as the Text card of the
/// Effect Controls panel (<see cref="TextPropertiesPanel"/>) in a window of their own. Changes apply at once, so the viewers behind the window show the result while typing;
/// there is nothing to confirm. One window at a time: opening it again replaces the open one.
/// Every clip that plays this asset changes with it (the text, the font and the colours belong to the asset; where it sits, how big and how opaque it is belong to the
/// clip and are keyframed in the Effect Controls panel as for any picture).
/// </summary>
public static class TextEditWindow
{
    private static Window? s_window;

    /// <param name="clip">When the window was opened for a clip (timeline -> Edit Text...), a text shared with other clips is copied for this clip first, so only it changes.</param>
    public static void Show(Window? owner, TextAsset asset, Action? changed = null, global::SparkyEdit.TimelinePanel.Core.Clip? clip = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        s_window?.Close();
        TextEditSession.End(); // two ways of typing into the same text at once would fight over the caret

        // An owned window keeps the timeline's single-key shortcuts (M, T, Space ...) out of the text box, so there is always an owner
        owner ??= (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;

        var window = new Window
        {
            Title = $"Edit Text - {asset.Name}",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[2],
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
        };

        var form = new TextPropertiesPanel(asset, changed, name => window.Title = $"Edit Text - {name}", clip) { Margin = new Thickness(16) };
        var done = new Button { Content = "Done", Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        done.Click += (_, _) => window.Close();
        form.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0),
            Children = { done },
        });

        window.Content = form;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(s_window, window))
                s_window = null;
        };

        // Not modal: the viewer stays usable, so the text can be judged while it is typed
        window.Opened += (_, _) =>
        {
            // Activate once the window is really on screen (before that the request is lost), and again after the layout pass
            window.Activate();
            Avalonia.Threading.Dispatcher.UIThread.Post(() => window.Activate(), Avalonia.Threading.DispatcherPriority.Input);
        };

        s_window = window;
        if (owner != null)
            window.Show(owner);
        else
            window.Show();
    }
}
