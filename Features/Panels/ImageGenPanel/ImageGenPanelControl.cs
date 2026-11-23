namespace SparkyEdit.ImageGenPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SparkyEdit.AiModels;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Features;
using SparkyEdit.TimelinePanel.Helpers;
using SparkyEdit.TtsPanel;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;

/// <summary>
/// The Image Generation panel (a tab of <c>LeftPanelHost</c>): generates images locally via
/// Krea-2-Turbo (W4A4 Nunchaku), previews the result, and imports/places it onto the timeline.
/// </summary>
public sealed class ImageGenPanelControl : Grid
{
    private sealed record SizePreset(string Label, int Width, int Height);

    private static readonly SizePreset[] SizePresets =
    [
        new("Square 768 × 768 (Fast)", 768, 768),
        new("Square 1024 × 1024 (HD)", 1024, 1024),
        new("Landscape 1344 × 768 (16:9)", 1344, 768),
        new("Portrait 768 × 1344 (9:16)", 768, 1344),
        new("Landscape 1024 × 768 (4:3)", 1024, 768),
        new("Portrait 768 × 1024 (3:4)", 768, 1024),
    ];

    private readonly AiModelBar _modelBar = new(Krea2Client.Model, "Krea-2-Turbo");

    private readonly TextBox _promptBox = RecordStyle.Text(new TextBox
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 84,
        MaxHeight = 160,
        PlaceholderText = "Describe the image to generate...",
    });

    private readonly ComboBox _sizeBox = RecordStyle.Combo(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
    private BoundSlider _stepsSlider = null!;
    private readonly TextBox _seedBox = RecordStyle.Text(new TextBox { Text = "-1", PlaceholderText = "-1 for random" });

    private readonly ActionButton _generateBtn = new(RecordIcons.Plus, "Generate Image", ButtonKind.Accent, "Generate image locally with Krea-2-Turbo (W4A4 Nunchaku)");
    private readonly ProgressBar _busyBar = new() { IsIndeterminate = true, Height = 4, IsVisible = false };
    private readonly TextBlock _busyClock = new() { FontSize = 11, Foreground = ThemeColors.Neutral[9], IsVisible = false };
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };

    private readonly StackPanel _reviewCardBody = new() { Spacing = 10 };
    private readonly Border _reviewCard;
    private readonly Image _previewImage = new() { Stretch = Stretch.Uniform, MaxHeight = 320 };
    private readonly TextBlock _reviewMeta = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _nameBox = RecordStyle.Text(new TextBox { PlaceholderText = "Image asset name" });
    private readonly ActionButton _addTimelineBtn = new(RecordIcons.Plus, "Add to Timeline", ButtonKind.Accent, "Import PNG into assets and place at playhead");
    private readonly ActionButton _addAssetsBtn = new(null, "Add to Assets", ButtonKind.Normal, "Import PNG into project assets without placing on timeline");
    private readonly ActionButton _discardBtn = new(RecordIcons.Trash, "Discard", ButtonKind.Ghost);

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _generating;
    private Stopwatch? _genWatch;
    private string? _generatedPngPath;
    private Bitmap? _previewBitmap;

    public ImageGenPanelControl()
    {
        Background = ThemeColors.Neutral[1];
        Focusable = true;
        _promptBox.VerticalContentAlignment = VerticalAlignment.Top;

        AddHandler(PointerPressedEvent, (_, _) =>
        {
            SparkyContext.FocusedPanel = AppPanel.ImageGen;
            object? focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            if (focused is not (TextBox or ComboBox or ComboBoxItem))
                Focus();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        var content = new StackPanel { Spacing = 12, Margin = new Thickness(14) };

        // ---- Card 0: Load / Eject the AI model ----
        content.Children.Add(_modelBar);

        // ---- Card 1: Prompt & Settings ----
        var promptCard = new StackPanel { Spacing = 8 };
        promptCard.Children.Add(AiPanelUi.Heading("Image Generation (Krea-2-Turbo)"));
        promptCard.Children.Add(AiPanelUi.SubLabel("Prompt"));
        promptCard.Children.Add(_promptBox);

        promptCard.Children.Add(AiPanelUi.SubLabel("Resolution / Aspect"));
        foreach (SizePreset p in SizePresets)
            _sizeBox.Items.Add(new ComboBoxItem { Content = p.Label });
        _sizeBox.SelectedIndex = 0;
        promptCard.Children.Add(_sizeBox);

        _stepsSlider = AiPanelUi.AddSliderRow(promptCard, "Steps", 2, 8, 1, 4, v => $"{(int)Math.Round(v)}");

        promptCard.Children.Add(AiPanelUi.SubLabel("Seed (-1 = Random)"));
        promptCard.Children.Add(_seedBox);

        content.Children.Add(AiPanelUi.Card(promptCard));

        // ---- Generate Button & Status ----
        _generateBtn.Height = 36;
        _generateBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        content.Children.Add(_generateBtn);
        content.Children.Add(_busyBar);
        content.Children.Add(_busyClock);
        content.Children.Add(_status);

        // ---- Card 2: Preview & Import ----
        _reviewCardBody.Children.Add(AiPanelUi.Heading("Generated Image"));

        var previewBorder = new Border
        {
            Background = ThemeColors.Neutral[0],
            CornerRadius = new CornerRadius(6),
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            ClipToBounds = true,
            Child = _previewImage,
        };
        _reviewCardBody.Children.Add(previewBorder);
        _reviewCardBody.Children.Add(_reviewMeta);
        _reviewCardBody.Children.Add(AiPanelUi.SubLabel("Clip / Asset Name"));
        _reviewCardBody.Children.Add(_nameBox);

        var placeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        _addTimelineBtn.Height = 34;
        _addTimelineBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _addAssetsBtn.Height = 34;
        _discardBtn.Height = 34;
        SetColumn(_addTimelineBtn, 0);
        SetColumn(_addAssetsBtn, 1);
        SetColumn(_discardBtn, 2);
        placeRow.Children.Add(_addTimelineBtn);
        placeRow.Children.Add(_addAssetsBtn);
        placeRow.Children.Add(_discardBtn);
        _reviewCardBody.Children.Add(placeRow);

        _reviewCard = AiPanelUi.Card(_reviewCardBody);
        _reviewCard.IsVisible = false;
        content.Children.Add(_reviewCard);

        Children.Add(new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });

        _generateBtn.Click += () => _ = GenerateAsync();
        _addTimelineBtn.Click += () => _ = ImportGeneratedAsync(placeOnTimeline: true);
        _addAssetsBtn.Click += () => _ = ImportGeneratedAsync(placeOnTimeline: false);
        _discardBtn.Click += DiscardGenerated;
        _timer.Tick += (_, _) =>
        {
            if (_generating && _genWatch != null)
                _busyClock.Text = $"Elapsed: {_genWatch.Elapsed.TotalSeconds:0.0} s";
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteTempFile();

        UpdateRuntimeHint();
    }

    private void UpdateRuntimeHint()
    {
        if (Krea2Client.FindVenvDir() == null)
        {
            SetStatus("Krea-2-Turbo is not available yet. Click Download above to install it.", isError: true);
            return;
        }
        SetStatus("Ready (768×768 · 4 steps ≈ 10s after first load).", isError: false);
    }

    private async Task GenerateAsync()
    {
        if (_generating)
            return;

        string prompt = (_promptBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(prompt))
        {
            SetStatus("Enter a prompt first.", isError: true);
            return;
        }

        int idx = Math.Clamp(_sizeBox.SelectedIndex, 0, SizePresets.Length - 1);
        SizePreset preset = SizePresets[idx];
        int steps = Math.Clamp((int)Math.Round(_stepsSlider.Value), 2, 8);
        long seed = long.TryParse((_seedBox.Text ?? string.Empty).Trim(), out long parsedSeed) ? parsedSeed : -1;

        string tempPng = Path.Combine(AiPanelUi.WorkTempFolder(), $"krea2_{Guid.NewGuid():N}.png");
        bool coldStart = !Krea2Client.IsRunning;

        SetBusyUi(true, coldStart
            ? "Loading Krea-2-Turbo W4A4 into GPU (~10-60s first run)..."
            : $"Generating {preset.Width}×{preset.Height} ({steps} steps)...");

        try
        {
            ImageGenResponse resp = await Krea2Client.GenerateAsync(new ImageGenRequest
            {
                Prompt = prompt,
                OutputPath = tempPng,
                Width = preset.Width,
                Height = preset.Height,
                Steps = steps,
                Seed = seed,
            });

            if (!resp.Ok || !File.Exists(resp.OutputPath))
            {
                SafeDelete(tempPng);
                SetStatus(resp.Error ?? "Image generation failed.", isError: true);
                return;
            }

            SetGeneratedImage(resp.OutputPath, prompt, resp);
            SetStatus($"Generated {resp.Width}×{resp.Height} in {resp.ElapsedSec:0.00}s.", isError: false, isSuccess: true);
        }
        catch (Exception ex)
        {
            SafeDelete(tempPng);
            SetStatus("Image generation failed: " + ex.Message, isError: true);
        }
        finally
        {
            SetBusyUi(false);
        }
    }

    private void SetGeneratedImage(string pngPath, string prompt, ImageGenResponse resp)
    {
        DeleteTempFile();
        _generatedPngPath = pngPath;

        _previewBitmap?.Dispose();
        using (FileStream fs = File.OpenRead(pngPath))
            _previewBitmap = new Bitmap(fs);
        _previewImage.Source = _previewBitmap;

        string snippet = prompt.Length > 36 ? prompt[..36].Trim() : prompt;
        string clean = SparkyPaths.SanitizeName(snippet);
        _nameBox.Text = string.IsNullOrWhiteSpace(clean) ? "Generated Image" : clean;
        _reviewMeta.Text = $"{resp.Width}×{resp.Height} · {resp.Steps} steps · seed {resp.Seed} · {resp.ElapsedSec:0.00}s";
        _reviewCard.IsVisible = true;
    }

    private async Task ImportGeneratedAsync(bool placeOnTimeline)
    {
        if (_generatedPngPath == null || !File.Exists(_generatedPngPath))
            return;

        SetBusyUi(true, placeOnTimeline ? "Adding image to timeline..." : "Importing image to assets...");

        try
        {
            string destFolder = AiPanelUi.ProjectSubfolder("Images");
            Directory.CreateDirectory(destFolder);
            string destPng = UniquePngPath(destFolder, _nameBox.Text ?? "Generated Image");
            File.Copy(_generatedPngPath, destPng, overwrite: false);

            AssetsResult result = await AssetCore.Instance.LoadMediaAsync([destPng]);
            ImageAsset? imported = result.Images.FirstOrDefault();
            if (imported == null)
            {
                SetStatus("Image PNG was saved, but import failed.", isError: true);
                return;
            }

            if (placeOnTimeline)
                AssetPlacement.PlaceAtPlayhead([imported]);

            DiscardGenerated();
            SetStatus(
                placeOnTimeline
                    ? $"Added \"{imported.Name}\" to assets and placed at playhead."
                    : $"Added \"{imported.Name}\" to project assets.",
                isError: false,
                isSuccess: true);
        }
        catch (Exception ex)
        {
            SetStatus("Import failed: " + ex.Message, isError: true);
        }
        finally
        {
            SetBusyUi(false);
        }
    }

    private void DiscardGenerated()
    {
        _previewImage.Source = null;
        _previewBitmap?.Dispose();
        _previewBitmap = null;
        _reviewCard.IsVisible = false;
        DeleteTempFile();
    }

    private void DeleteTempFile()
    {
        if (_generatedPngPath != null)
        {
            SafeDelete(_generatedPngPath);
            _generatedPngPath = null;
        }
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static string UniquePngPath(string folder, string rawName)
    {
        string safe = SparkyPaths.SanitizeName(rawName);
        if (string.IsNullOrWhiteSpace(safe))
            safe = "Image";
        string path = Path.Combine(folder, safe + ".png");
        for (int n = 2; File.Exists(path) && n < 10_000; n++)
            path = Path.Combine(folder, $"{safe} ({n}).png");
        return path;
    }

    private void SetBusyUi(bool busy, string? status = null)
    {
        _generating = busy;
        _generateBtn.IsEnabled = !busy;
        _addTimelineBtn.IsEnabled = !busy;
        _addAssetsBtn.IsEnabled = !busy;
        _discardBtn.IsEnabled = !busy;
        _busyBar.IsVisible = busy;
        _busyClock.IsVisible = busy;
        if (busy)
        {
            _genWatch = Stopwatch.StartNew();
            _busyClock.Text = "Elapsed: 0.0 s";
            _timer.Start();
            if (!string.IsNullOrEmpty(status))
                SetStatus(status, isError: false);
        }
        else
        {
            _timer.Stop();
            _genWatch = null;
        }
    }

    private void SetStatus(string text, bool isError, bool isSuccess = false)
    {
        _status.Text = text;
        _status.Foreground = isError
            ? ThemeColors.Danger[9]
            : isSuccess
                ? ThemeColors.Success[9]
                : ThemeColors.Neutral[10];
    }
}
