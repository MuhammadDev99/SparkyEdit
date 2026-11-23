namespace SparkyEdit.ScriptPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The Script tab: a request box (the AI writes the script), the script editor, the output and the buttons.
/// Prompt -> [Ask AI] -> script appears -> [Run] (or auto-run) -> output. A failed run goes back to the AI for a few retries.
/// One run = one undo step ([Undo Run]). Ctrl+Enter in the editor runs, Ctrl+Enter in the request box asks the AI.
/// </summary>
public sealed class ScriptPanelControl : Grid
{
    private readonly ScriptHost _host = new();
    private readonly AiSettings _settings = AiSettings.Load();
    private readonly AiAssistant _ai;

    private readonly TextBox _request;
    private readonly TextBox _editor;
    private readonly TextBox _output;
    private readonly TextBlock _status;
    private readonly Button _ask;
    private readonly Button _run;
    private readonly Button _stop;
    private readonly Button _undo;
    private readonly Border _settingsBox;

    private CancellationTokenSource? _aiCts;
    private bool _busy; // an AI request or a run is in progress

    public ScriptPanelControl()
    {
        _ai = new AiAssistant(_settings, _host);
        _host.OutputLine += line => AppendOutput(line);
        _host.StateChanged += UpdateButtons;

        RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,4,110");

        // --- row 0: toolbar
        _ask = MakeButton("Ask AI", "Let the AI write a script from your request (Ctrl+Enter in the request box)");
        _run = MakeButton("Run", "Run the script (Ctrl+Enter in the editor)");
        _stop = MakeButton("Stop", "Stop the running script or AI request");
        _undo = MakeButton("Undo Run", "Undo the last script run (only while nothing was edited after it)");
        var copy = MakeButton("Copy AI prompt", "Copies guide + project + your request, to paste into any chat AI by hand");
        var settings = MakeButton("AI settings", "Provider, model and API key");
        _ask.Click += (_, _) => _ = AskAsync();
        _run.Click += (_, _) => _ = RunEditorAsync();
        _stop.Click += (_, _) => StopAll();
        _undo.Click += (_, _) =>
        {
            if (!_host.UndoRun())
                SetStatus("Nothing to undo: something was edited after the last run.");
        };
        copy.Click += async (_, _) => await CopyPromptAsync();
        settings.Click += (_, _) => _settingsBox!.IsVisible = !_settingsBox.IsVisible;

        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 4), Spacing = 4 };
        bar.Children.Add(_ask);
        bar.Children.Add(_run);
        bar.Children.Add(_stop);
        bar.Children.Add(_undo);
        bar.Children.Add(copy);
        bar.Children.Add(settings);
        bar.Children.Add(_status);
        SetRow(bar, 0);
        Children.Add(bar);

        // --- row 1: AI settings (hidden until asked for)
        _settingsBox = BuildSettings();
        SetRow(_settingsBox, 1);
        Children.Add(_settingsBox);

        // --- row 2: request
        _request = MakeBox("Describe the edit, e.g. \"cut the clip on track 1 into 5 s pieces and add a cross-dissolve between them\"", multiline: true);
        _request.MinHeight = 54;
        _request.MaxHeight = 90;
        _request.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                _ = AskAsync();
                e.Handled = true;
            }
        };
        _request.Margin = new Thickness(6, 0, 6, 4);
        SetRow(_request, 2);
        Children.Add(_request);

        // --- row 3: script editor
        _editor = MakeBox("// The script goes here. Write C# yourself or let the AI write it. Start with Log(Sparky.Describe()); to see the project.", multiline: true);
        _editor.FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,monospace");
        _editor.AcceptsTab = true;
        _editor.VerticalContentAlignment = VerticalAlignment.Top;
        _editor.Margin = new Thickness(6, 0, 6, 0);
        _editor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                _ = RunEditorAsync();
                e.Handled = true;
            }
        };
        SetRow(_editor, 3);
        Children.Add(_editor);

        // --- row 5: output (row 4 is a spacer)
        _output = MakeBox(null, multiline: true);
        _output.IsReadOnly = true;
        _output.FontFamily = _editor.FontFamily;
        _output.Margin = new Thickness(6, 0, 6, 6);
        SetRow(_output, 5);
        Children.Add(_output);

        UpdateButtons();
    }

    // ---------------------------------------------------------------- actions

    private async Task RunEditorAsync()
    {
        string code = _editor.Text ?? string.Empty;
        if (_busy || string.IsNullOrWhiteSpace(code))
            return;

        _busy = true;
        UpdateButtons();
        try
        {
            AppendOutput("--- run ---");
            SetStatus("Running...");
            ScriptRunResult result = await _host.RunAsync(code);
            ReportResult(result);
        }
        catch (Exception ex)
        {
            AppendOutput("Error: " + ex.Message);
            SetStatus("Failed");
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async Task AskAsync()
    {
        string request = (_request.Text ?? string.Empty).Trim();
        if (_busy || request.Length == 0)
            return;
        if (!_settings.IsConfigured)
        {
            _settingsBox.IsVisible = true;
            SetStatus("Set up the AI first (provider, model, API key) or use \"Copy AI prompt\".");
            return;
        }

        _busy = true;
        _aiCts = new CancellationTokenSource();
        UpdateButtons();
        try
        {
            AppendOutput("--- AI request ---");
            if (_settings.AutoRun)
            {
                ScriptRunResult result = await _ai.WriteAndRunAsync(request, script => _editor.Text = script, SetStatus, _aiCts.Token);
                ReportResult(result);
            }
            else
            {
                SetStatus("Asking the AI...");
                _editor.Text = await _ai.WriteAsync(request, _aiCts.Token);
                SetStatus("Script written. Read it, then press Run.");
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("Stopped.");
        }
        catch (Exception ex)
        {
            AppendOutput("Error: " + ex.Message);
            SetStatus("Failed");
        }
        finally
        {
            _aiCts?.Dispose();
            _aiCts = null;
            _busy = false;
            UpdateButtons();
        }
    }

    private void ReportResult(ScriptRunResult result)
    {
        if (result.Success)
        {
            SetStatus(result.ChangedProject ? "Done. Ctrl+Z or \"Undo Run\" undoes the whole run." : "Done (nothing changed).");
        }
        else if (result.Cancelled)
        {
            AppendOutput(result.Error ?? "Stopped.");
            SetStatus("Stopped, nothing was changed.");
        }
        else
        {
            AppendOutput(result.Error ?? "The script failed.");
            SetStatus("Failed, nothing was changed.");
        }
    }

    private void StopAll()
    {
        _aiCts?.Cancel();
        if (_host.IsRunning)
            _host.Stop();
    }

    private async Task CopyPromptAsync()
    {
        string request = (_request.Text ?? string.Empty).Trim();
        if (request.Length == 0)
        {
            SetStatus("Write your request first.");
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
            return;
        await clipboard.SetTextAsync(_ai.BuildManualPrompt(request));
        SetStatus("Prompt copied. Paste it into your AI, then paste its script into the editor.");
    }

    // ---------------------------------------------------------------- AI settings

    private Border BuildSettings()
    {
        var provider = new ComboBox { ItemsSource = new[] { "Anthropic", "OpenAI-compatible" }, SelectedIndex = (int)_settings.Provider, FontSize = 11, MinWidth = 150 };
        var model = MakeBox("Model", multiline: false);
        model.Text = _settings.Model;
        var key = MakeBox("API key", multiline: false);
        key.Text = _settings.ApiKey;
        key.PasswordChar = '•';
        var url = MakeBox("Base URL (OpenAI-compatible only)", multiline: false);
        url.Text = _settings.BaseUrl;
        var retries = new NumericUpDown { Minimum = 0, Maximum = 6, Value = _settings.MaxRetries, FontSize = 11, Width = 110, FormatString = "0" };
        var auto = new CheckBox { Content = "Run the script right after the AI wrote it", IsChecked = _settings.AutoRun, FontSize = 11 };

        void Save()
        {
            _settings.Provider = (AiProvider)Math.Max(0, provider.SelectedIndex);
            _settings.Model = model.Text?.Trim() ?? string.Empty;
            _settings.ApiKey = key.Text?.Trim() ?? string.Empty;
            _settings.BaseUrl = url.Text?.Trim() ?? string.Empty;
            _settings.MaxRetries = (int)(retries.Value ?? 0);
            _settings.AutoRun = auto.IsChecked == true;
            _settings.Save();
            url.IsEnabled = _settings.Provider == AiProvider.OpenAiCompatible;
        }

        provider.SelectionChanged += (_, _) => Save();
        model.LostFocus += (_, _) => Save();
        key.LostFocus += (_, _) => Save();
        url.LostFocus += (_, _) => Save();
        retries.ValueChanged += (_, _) => Save();
        auto.IsCheckedChanged += (_, _) => Save();
        url.IsEnabled = _settings.Provider == AiProvider.OpenAiCompatible;

        var retryRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        retryRow.Children.Add(new TextBlock { Text = "Fix attempts after an error", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[10] });
        retryRow.Children.Add(retries);

        var note = new TextBlock
        {
            Text = "The key is saved as plain text in %APPDATA%\\SparkyEdit\\script-ai.json. Your request, the project description and the effect catalog are sent to the provider.",
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeColors.Neutral[9],
        };

        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(provider);
        stack.Children.Add(model);
        stack.Children.Add(key);
        stack.Children.Add(url);
        stack.Children.Add(retryRow);
        stack.Children.Add(auto);
        stack.Children.Add(note);

        return new Border
        {
            IsVisible = false,
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 1),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 4),
            Child = stack,
        };
    }

    // ---------------------------------------------------------------- helpers

    private void UpdateButtons()
    {
        bool running = _host.IsRunning;
        _ask.IsEnabled = !_busy;
        _run.IsEnabled = !_busy;
        _stop.IsEnabled = _busy || running;
        _undo.IsEnabled = _host.CanUndoRun;
    }

    private void SetStatus(string text) => Dispatcher.UIThread.Post(() => _status.Text = text);

    private void AppendOutput(string line)
    {
        _output.Text = (_output.Text ?? string.Empty) + line + "\n";
        _output.CaretIndex = _output.Text.Length;
    }

    private static Button MakeButton(string text, string tip)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(10, 3),
            Background = ThemeColors.Neutral[4],
            Foreground = ThemeColors.Neutral[14],
        };
        ToolTip.SetTip(b, tip);
        return b;
    }

    private static TextBox MakeBox(string? placeholder, bool multiline)
    {
        var box = new TextBox
        {
            PlaceholderText = placeholder,
            FontSize = 11,
            Padding = new Thickness(7, 5),
            CornerRadius = new CornerRadius(4),
            Background = ThemeColors.Neutral[3],
            Foreground = ThemeColors.Neutral[14],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
        };
        // The Fluent template swaps these in on hover / focus; keep them dark (same as the asset panel's text box)
        box.Resources["TextControlBackgroundPointerOver"] = ThemeColors.Neutral[3];
        box.Resources["TextControlBackgroundFocused"] = ThemeColors.Neutral[3];
        box.Resources["TextControlBorderBrushPointerOver"] = ThemeColors.Neutral[7];
        box.Resources["TextControlBorderBrushFocused"] = ThemeColors.Primary[8];
        return box;
    }
}
