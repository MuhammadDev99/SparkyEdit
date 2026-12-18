namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Styling;
using SparkyEdit.Helpers;
using SparkyEdit.Themes;
using System.Threading.Tasks;

/// <summary>What the dialog returns: the typed name and whether several sequences get a numbered suffix.</summary>
public sealed record RenameSequenceResult(string Name, bool Increment);

/// <summary>
/// Small modal dialog that asks for a sequence name. Resolves to the entered name, or null when cancelled / left empty.
/// With several sequences and the increment toggle on, the name is the base name and the others get " 2", " 3" ... appended.
/// </summary>
public sealed class RenameSequenceWindow : ISingleton<RenameSequenceWindow>
{
    public static RenameSequenceWindow Instance { get; } = new();

    private Window? _window;
    private bool _increment = true; // remembered between uses

    private RenameSequenceWindow() { }

    public Task<RenameSequenceResult?> Prompt(int count, string currentName)
    {
        Close(); // an earlier call resolves to null

        var tcs = new TaskCompletionSource<RenameSequenceResult?>();
        RenameSequenceResult? result = null;

        var nameBox = new TextBox
        {
            Text = currentName,
            Foreground = ThemeColors.Neutral[14],
            PlaceholderText = "Sequence name",
            MaxLength = 256,
        };

        // With a single sequence there is nothing to number: the toggle stays visible but greyed out (and Off)
        bool canIncrement = count > 1;
        var incrementToggle = new SparkyToggle(canIncrement && _increment ? ToggleState.On : ToggleState.Off) { IsEnabled = canIncrement };
        var incrementLabel = new TextBlock
        {
            Text = "Increment the name for each unique sequence",
            Foreground = canIncrement ? ThemeColors.Neutral[14] : ThemeColors.Neutral[8],
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Avalonia.Input.Cursor(canIncrement ? Avalonia.Input.StandardCursorType.Hand : Avalonia.Input.StandardCursorType.Arrow),
        };
        incrementLabel.PointerReleased += (_, _) => incrementToggle.Flip(); // the label toggles too
        var incrementRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(0, 4, 0, 0),
            Children = { incrementToggle, incrementLabel },
        };

        var window = new Window
        {
            Title = count == 1 ? "Change Sequence Name" : $"Change Sequence Names ({count} sequences)",
            Width = 400,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[2],
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
        };

        void Confirm()
        {
            string text = (nameBox.Text ?? string.Empty).Trim();
            if (canIncrement)
                _increment = incrementToggle.IsOn; // a greyed-out toggle must not overwrite the remembered choice
            result = text.Length == 0 ? null : new RenameSequenceResult(text, _increment);
            window.Close();
        }

        var ok = new Button { Content = "OK", Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsDefault = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Click += (_, _) => Confirm();

        var cancel = new Button { Content = "Cancel", Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => window.Close();

        var content = new StackPanel { Margin = new Thickness(16), Spacing = 6 };
        content.Children.Add(new TextBlock { Text = "Name", FontSize = 11, Foreground = ThemeColors.Neutral[10] });
        content.Children.Add(nameBox);
        content.Children.Add(incrementRow);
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
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
                _window = null;
            tcs.TrySetResult(result);
        };

        _window = window;

        Window? owner = (InputDispatcher.Instance.ActiveTopLevel as Window) ?? (TimelineContext.Instance.ActiveCanvas is Visual v ? TopLevel.GetTopLevel(v) as Window : null);
        if (owner != null)
            _ = window.ShowDialog(owner);
        else
            window.Show();

        return tcs.Task;
    }

    public void Close()
    {
        Window? window = _window;
        _window = null;
        window?.Close();
    }
}
