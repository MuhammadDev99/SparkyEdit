namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

public enum AssetViewMode { Grid, List }

/// <summary>
/// One asset in the grid: poster (or a type glyph), type badge, name and a one-line summary.
/// While the cache generator works on the file it shows the current stage and a progress bar; if it fails the card turns red.
/// </summary>
public sealed class AssetCard : Border
{
    public const double CardWidth = 116;
    public const double ThumbHeight = 65;

    private static readonly HashSet<string> DecodableSources = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp",
    };

    private readonly Image _image;
    private readonly SparkyEdit.TrackPanel.IScrubThumb? _trackThumb; // a track's / roto effect's picture: the real video with the path or outline over it
    private readonly IconView _glyph;
    private readonly Border _dim;
    private readonly TextBlock _stageText;
    private readonly ProgressRing _ring;
    private readonly TextBlock _pctText;
    private readonly IconView _failIcon;
    private readonly Grid _bar;
    private readonly ColumnDefinition _barFill;
    private readonly ColumnDefinition _barRest;
    private readonly TextBlock _info;
    private readonly Grid _thumb;
    private readonly Border _badge;
    private readonly StackPanel _stack;
    private readonly Border _typeCell;
    private readonly TextBlock _durText;
    private readonly TextBlock _detailText;
    private readonly TextBlock _sizeText;
    private Grid? _row;
    private AssetViewMode _mode = AssetViewMode.Grid;
    private readonly TextBlock _name;
    private readonly Border _nameHost;

    private AssetStatus _status = AssetStatus.Queued;
    private ProcessingStage _stage = ProcessingStage.Queued;
    private double _progress;
    private string? _error;
    private bool _usable;
    private bool _hovered;
    private bool _thumbRequested;
    private bool _selected;
    private bool _renameDone;
    private Point? _dragOrigin;
    private PointerPressedEventArgs? _dragTrigger;
    private const double DragThreshold = 5;

    /// <summary>A press on the card (the panel decides what it means: select, toggle, range, menu, place).</summary>
    public event Action<AssetCard, PointerPressedEventArgs>? Pressed;

    /// <summary>The pointer moved away from the press point with the left button held: the panel starts a drag to the timeline.</summary>
    public event Action<AssetCard, PointerPressedEventArgs>? DragStarted;

    /// <summary>The left button was released on the card without the pointer having started a drag (a plain click).</summary>
    public event Action<AssetCard>? Clicked;

    /// <summary>The inline rename was confirmed with a new, different, non-empty name.</summary>
    public event Action<AssetCard, string>? RenameCommitted;

    public Asset Asset { get; }
    public bool IsRenaming { get; private set; }
    public bool IsReady => _status == AssetStatus.Ready;

    /// <summary>
    /// Ready, or still being processed but already read (length and tracks known): it can be placed on the timeline, where it plays from
    /// the original file until its cache is made. A card that failed is never usable.
    /// </summary>
    public bool IsUsable => IsReady || (_status == AssetStatus.Processing && _usable);

    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            Refresh();
        }
    }

    /// <summary>How see-through a cut card is.</summary>
    private const double CutOpacity = 0.45;

    private bool _cut;

    /// <summary>Marked with Ctrl+X and waiting to be pasted into another folder: the card is drawn see-through until it is pasted or the cut is dropped.</summary>
    public bool IsCut
    {
        get => _cut;
        set
        {
            if (_cut == value) return;
            _cut = value;
            Opacity = value ? CutOpacity : 1.0;
        }
    }

    public bool IsFailed => _status == AssetStatus.Failed;
    public bool IsBusy => _status is AssetStatus.Queued or AssetStatus.Processing;

    public AssetCard(Asset asset, AssetStatus initialStatus)
    {
        Asset = asset;
        _status = initialStatus;

        Width = CardWidth;
        Margin = new Thickness(0, 0, 8, 8);
        CornerRadius = new CornerRadius(4);
        BorderThickness = new Thickness(1);
        Background = ThemeColors.Neutral[3];
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Arrow);

        // ClipToBounds alone clips to the plain rectangle: clip to the rounded shape so the thumbnail follows the corners
        PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty)
                UpdateRoundedClip();
        };

        // ---- thumbnail area ----
        _glyph = new IconView(asset is PrimitiveAsset shapeAsset ? AssetIcons.ForPrimitive(shapeAsset.Shape) : AssetIcons.For(asset.Type), 28)
        {
            IconColor = ThemeColors.Neutral[7],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _image = new Image
        {
            Stretch = Stretch.UniformToFill,
            IsHitTestVisible = false,
        };

        _badge = new Border
        {
            Background = AssetFormat.TypeBrush(asset.Type),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(3),
            Margin = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = new IconView(AssetIcons.For(asset.Type), 12) { IconColor = ThemeColors.OnAccent },
        };

        _stageText = new TextBlock
        {
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // Processing overlay: progress ring with the percentage inside, stage name underneath (a warning icon when it failed)
        _ring = new ProgressRing
        {
            Width = 34,
            Height = 34,
            Thickness = 3,
            TrackBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
            FillBrush = ThemeColors.Cyan[8],
        };
        _pctText = new TextBlock
        {
            FontSize = 9,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[14],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _failIcon = new IconView(AssetIcons.Warning, 26)
        {
            IconColor = ThemeColors.Danger[10],
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var ringHost = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
        ringHost.Children.Add(_ring);
        ringHost.Children.Add(_pctText);
        ringHost.Children.Add(_failIcon);

        var overlay = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        overlay.Children.Add(ringHost);
        overlay.Children.Add(_stageText);

        _dim = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)),
            IsVisible = false,
            IsHitTestVisible = false,
            Child = overlay,
        };

        _barFill = new ColumnDefinition(0, GridUnitType.Star);
        _barRest = new ColumnDefinition(1, GridUnitType.Star);
        _bar = new Grid
        {
            Height = 3,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = ThemeColors.Neutral[4],
            IsVisible = false,
            IsHitTestVisible = false,
        };
        _bar.ColumnDefinitions.Add(_barFill);
        _bar.ColumnDefinitions.Add(_barRest);
        _bar.Children.Add(new Border { Background = ThemeColors.Cyan[8] });

        _thumb = new Grid
        {
            Height = ThumbHeight,
            Background = ThemeColors.Neutral[2],
        };
        // Inner shape: the card's corner radius minus its 1 px border. The poster / glyph / dim overlay all stay inside it.
        _thumb.PropertyChanged += (_, e) =>
        {
            if (e.Property != BoundsProperty)
                return;
            var b = _thumb.Bounds;
            if (b.Width <= 0 || b.Height <= 0)
            {
                _thumb.Clip = null;
                return;
            }

            // Grid: only the top corners are rounded (the bottom edge meets the text area), so push the bottom corners out of view
            double extra = _mode == AssetViewMode.Grid ? 8 : 0;
            double r = Math.Max(0, CornerRadius.TopLeft - BorderThickness.Left);
            _thumb.Clip = new RectangleGeometry(new Rect(0, 0, b.Width, b.Height + extra), r, r);
        };
        _thumb.Children.Add(_glyph);
        _thumb.Children.Add(_image);
        if (asset is TrackItemAsset trackItem)
        {
            // The card draws the tracked video itself with the path and the crosshair over it; moving the pointer across it previews the track (see OnPointerMoved)
            var trackThumb = new SparkyEdit.TrackPanel.TrackThumb(trackItem.Track, pad: 0, radius: 0) { IsHitTestVisible = false };
            _trackThumb = trackThumb;
            _glyph.IsVisible = false;
            _thumb.Children.Add(trackThumb);
        }
        else if (asset is RotoItemAsset rotoItem)
        {
            // Same for a roto effect: the rotoscoped video with the cutout outline over it
            var rotoThumb = new SparkyEdit.RotoPanel.RotoThumb(rotoItem.Roto) { IsHitTestVisible = false };
            _trackThumb = rotoThumb;
            _glyph.IsVisible = false;
            _thumb.Children.Add(rotoThumb);
        }
        _thumb.Children.Add(_badge);
        _thumb.Children.Add(_dim);
        _thumb.Children.Add(_bar);

        // ---- text area ----
        _name = new TextBlock
        {
            Text = asset.Name,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[13],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _nameHost = new Border
        {
            Height = 20,
            Margin = new Thickness(6, 3, 6, 0),
            Child = _name,
        };
        _info = new TextBlock
        {
            FontSize = 10,
            Foreground = ThemeColors.Neutral[9],
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(6, 1, 6, 5),
        };

        // ---- list-mode cells (filled by Refresh, laid out by SetViewMode) ----
        _typeCell = new Border
        {
            Background = Brushes.Transparent, // hit-testable, so the tooltip shows
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new IconView(AssetIcons.For(asset.Type), 16) { IconColor = AssetFormat.TypeBrush(asset.Type) },
        };
        ToolTip.SetTip(_typeCell, AssetFormat.TypeName(asset.Type));
        _durText = Cell(string.Empty);
        _detailText = Cell(string.Empty);
        _sizeText = Cell(string.Empty);

        _stack = new StackPanel { Orientation = Orientation.Vertical };
        _stack.Children.Add(_thumb);
        _stack.Children.Add(_nameHost);
        _stack.Children.Add(_info);
        Child = _stack;

        Refresh();
    }

    /// <summary>Shows or hides the tooltip according to <see cref="AssetPanelContext.TooltipsSuppressed"/>.</summary>
    public void ApplyToolTip()
    {
        bool suppressed = AssetPanelContext.Instance.TooltipsSuppressed;
        if (suppressed)
            ToolTip.SetIsOpen(this, false);
        ToolTip.SetTip(this, suppressed ? null : BuildTooltip());
    }

    /// <summary>Forgets the hover (after a drag the pointer is somewhere else, and no pointer-exit arrives).</summary>
    public void ClearHover()
    {
        _hovered = false;
        _trackThumb?.ResetScrub();
        Refresh();
    }

    private void UpdateRoundedClip()
    {
        var b = Bounds;
        Clip = b.Width > 0 && b.Height > 0
            ? new RectangleGeometry(new Rect(0, 0, b.Width, b.Height), CornerRadius.TopLeft, CornerRadius.TopLeft)
            : null;
    }

    /// <summary>Applies a progress snapshot from the core (card must be updated on the UI thread).</summary>
    public void ApplyProgress(AssetProgressUpdate update)
    {
        _status = update.Status;
        _stage = update.CurrentStage;
        _progress = Math.Clamp(update.Progress, 0.0, 1.0);
        _error = update.ErrorMessage;
        _usable = update.Usable;

        // A card that goes back to work (cache rebuild) must look for its thumbnail again when it is Ready again:
        // the first Ready (project open) may have found no file, and that attempt must not be the last one.
        if (update.Status != AssetStatus.Ready)
            _thumbRequested = false;

        Refresh();
    }

    private void Refresh()
    {
        bool busy = IsBusy;
        bool failed = IsFailed;

        _dim.IsVisible = busy || failed;
        _bar.IsVisible = busy;
        _barFill.Width = new GridLength(_progress, GridUnitType.Star);
        _barRest.Width = new GridLength(1.0 - _progress, GridUnitType.Star);

        // The ring is smaller in list rows (36 px high thumbnail) and shows no percentage there: the Details column has it
        bool grid = _mode == AssetViewMode.Grid;
        double ringSize = grid ? 34 : 20;
        _ring.Width = ringSize;
        _ring.Height = ringSize;
        _ring.Thickness = grid ? 3 : 2.5;
        _ring.IsVisible = busy;
        _ring.Value = _progress;
        _pctText.IsVisible = grid && busy && _progress > 0.0;
        _pctText.Text = $"{_progress * 100:0}%";
        _failIcon.IsVisible = failed;
        _failIcon.Width = grid ? 26 : 18;
        _failIcon.Height = grid ? 26 : 18;

        if (failed)
        {
            _stageText.Text = "Failed";
            _stageText.Foreground = ThemeColors.Danger[10];
        }
        else if (busy)
        {
            _stageText.Text = AssetFormat.StageLabel(_stage);
            _stageText.Foreground = ThemeColors.Neutral[13];
        }

        BorderBrush = failed ? ThemeColors.Danger[8]
            : _selected ? ThemeColors.Primary[8]
            : _hovered ? ThemeColors.Neutral[8]
            : ThemeColors.Neutral[5];
        Background = _selected ? ThemeColors.Neutral[5] : ThemeColors.Neutral[3];

        _info.Foreground = failed ? ThemeColors.Danger[10] : ThemeColors.Neutral[9];
        _info.Text = failed
            ? _error ?? "Processing failed"
            : busy
                ? "Processing…"
                : BuildInfo();

        // list-mode columns
        _stageText.IsVisible = _mode == AssetViewMode.Grid;
        _durText.Text = busy || failed ? string.Empty : DurationText();
        _sizeText.Text = FileSizeBytes > 0 ? AssetFormat.Size(FileSizeBytes) : string.Empty;
        _detailText.Foreground = failed ? ThemeColors.Danger[10] : ThemeColors.Neutral[9];
        _detailText.Text = failed
            ? _error ?? "Processing failed"
            : busy
                ? $"{AssetFormat.StageLabel(_stage)}{(_progress > 0.0 ? $"  {_progress * 100:0}%" : string.Empty)}"
                : DetailText();

        ApplyToolTip();

        if (_status == AssetStatus.Ready && !_thumbRequested)
        {
            _thumbRequested = true;
            _ = LoadThumbnailAsync();
        }
    }

    private string BuildInfo()
    {
        if (Asset is TrackItemAsset or RotoItemAsset)
            return DetailText(); // the card is narrow: how much of the video was tracked says more than the length

        var parts = new List<string>();
        var dur = DurationText();
        var detail = DetailText();
        if (dur.Length > 0) parts.Add(dur);
        if (detail.Length > 0) parts.Add(detail);
        if (parts.Count == 0)
            parts.Add(AssetFormat.Size(FileSizeBytes));

        return string.Join("  ·  ", parts);
    }

    /// <summary>Length of the media (zero for images / unknown). Used for the Duration column and sorting.</summary>
    public TimeSpan Duration => Asset switch
    {
        VideoAsset v => v.Metadata?.Duration ?? TimeSpan.Zero,
        AudioAsset a => a.Metadata?.Duration ?? TimeSpan.Zero,
        SequenceAsset s => s.Duration,
        TrackItemAsset t => TimeSpan.FromSeconds(t.Track.Seconds),
        RotoItemAsset r => TimeSpan.FromSeconds(r.Roto.Seconds),
        CaptionItemAsset c => TimeSpan.FromSeconds(c.DurationSec),
        DepthItemAsset d => TimeSpan.FromSeconds(d.DurationSec),
        CustomAsset c => TimeSpan.FromSeconds(c.Manifest?.Duration ?? 0),
        _ => TimeSpan.Zero,
    };

    public long FileSizeBytes => Asset switch
    {
        VideoAsset v => v.Metadata?.FileSizeBytes ?? 0,
        AudioAsset a => a.Metadata?.FileSizeBytes ?? 0,
        ImageAsset i => i.Metadata?.FileSizeBytes ?? 0,
        ModelAsset m => m.FileSizeBytes,
        _ => 0,
    };

    private string DurationText() => Duration > TimeSpan.Zero ? AssetFormat.Duration(Duration) : string.Empty;

    /// <summary>Resolution for video / images, sample rate for audio.</summary>
    /// <summary>"Shared transform" and how many clips have it (counted when the card's text is built).</summary>
    private static string SharedTransformInfo(SharedTransformAsset asset)
    {
        int members = global::SparkyEdit.TimelinePanel.Core.SharedTransforms.MembersOf(asset).Count;
        return members == 0 ? "Shared transform" : $"Shared transform · {members} clip{(members == 1 ? string.Empty : "s")}";
    }

    private string DetailText() => Asset switch
    {
        VideoAsset { Metadata: { Width: > 0, Height: > 0 } m } => $"{m.Width}×{m.Height}",
        ImageAsset { Metadata: { Width: > 0, Height: > 0 } m } => $"{m.Width}×{m.Height}",
        AudioAsset { Metadata: { SampleRateHz: > 0 } m } => $"{m.SampleRateHz / 1000.0:0.#} kHz",
        PrimitiveAsset p when p.Shape.IsLight() => $"Light: {p.Shape}",
        PrimitiveAsset p when p.Shape.IsCamera() => "Camera",
        PrimitiveAsset p when p.Shape.IsSky() => "Sky and weather",
        PrimitiveAsset p => $"3D {p.Shape}",
        ModelAsset { TriangleCount: > 0 } m => m.TriangleCount >= 1000 ? $"{m.TriangleCount / 1000.0:0.#}k tris" : $"{m.TriangleCount} tris",
        ModelAsset => "3D model",
        TextAsset t => $"{t.FontFamily} {t.FontSize:0.#}px",
        AdjustmentAsset => "Adjustment layer",
        TemplateAsset => "Template",
        SharedTransformAsset st => SharedTransformInfo(st),
        MaterialAsset m => $"PBR · M {m.Metallic:0.##} · R {m.Roughness:0.##}",
        TrackItemAsset t => $"{t.Track.GoodFrames} of {t.Track.FrameCount} frames",
        RotoItemAsset r => $"{r.Roto.CoveredFrames} frames",
        CaptionItemAsset c => $"{c.CueCount} caption{(c.CueCount == 1 ? string.Empty : "s")}{(c.IsEdited ? " · edited" : string.Empty)}",
        DepthItemAsset d => d.IsImage ? "Image depth" : $"{d.CoveredFrames} of {d.TotalFrames} frames",
        CustomAsset c when c.Manifest != null => $"{c.Manifest.Width}×{c.Manifest.Height} · Custom",
        CustomAsset => "Custom clip",
        _ => string.Empty,
    };

    private string BuildTooltip()
    {
        if (Asset is TrackItemAsset track)
            return track.Describe();
        if (Asset is RotoItemAsset roto)
            return roto.Describe();
        if (Asset is CaptionItemAsset caption)
            return caption.Describe();
        if (Asset is DepthItemAsset depthItem)
            return depthItem.Describe();

        var text = $"{Asset.Name}  ({AssetFormat.TypeName(Asset.Type)})\n{Asset.SourcePath}\n{AssetFormat.Size(FileSizeBytes)}";
        if (IsFailed && !string.IsNullOrEmpty(_error))
            return $"{text}\n\n{_error}";

        return IsUsable ? $"{text}\n\nDrag to the timeline, or double-click to add at the playhead" : text;
    }

    private string? ThumbnailPath() => ThumbnailPathOf(Asset, 0);

    /// <summary>
    /// The picture file of an asset. An edited clip has none of its own: it shows the picture of what it holds - the poster of the topmost picture clip (a video's first frame, a still),
    /// or the waveform of its sound when it has no picture. A clip with no picture of its own (text, 3D ...) is skipped for the next one; null when nothing has a picture (the icon stays).
    /// </summary>
    private static string? ThumbnailPathOf(Asset asset, int depth)
    {
        switch (asset)
        {
            case VideoAsset v:
                return v.ThumbnailMetadata?.FilePath;
            case AudioAsset a:
                return a.ThumbnailMetadata?.FilePath;
            case ImageAsset i:
                return (i.ThumbnailMetadata ?? i.ProxyMetadata)?.FilePath
                       ?? (DecodableSources.Contains(Path.GetExtension(i.SourcePath)) ? i.SourcePath : null);
            case EditedClipAsset edited when depth < 4:
            {
                // Pictures first (the clip on the highest track is the one seen), then sound
                var parts = edited.Timeline.Clips.Where(static c => c.Asset != null).ToList();
                foreach (var part in parts.Where(static c => c.Type != SparkyEdit.TimelinePanel.Core.ClipType.Audio).OrderByDescending(static c => c.Track.Index).ThenBy(static c => c.Start))
                {
                    string? path = ThumbnailPathOf(part.Asset!, depth + 1);
                    if (path != null)
                        return path;
                }
                foreach (var part in parts.Where(static c => c.Type == SparkyEdit.TimelinePanel.Core.ClipType.Audio).OrderBy(static c => c.Start))
                {
                    string? path = ThumbnailPathOf(part.Asset!, depth + 1);
                    if (path != null)
                        return path;
                }
                return null;
            }
            default:
                return null;
        }
    }

    /// <summary>A small picture of a built-in 3D object, drawn by the same rasterizer the viewer uses. Null when it cannot be made.</summary>
    private static async System.Threading.Tasks.Task<Avalonia.Media.Imaging.Bitmap?> RenderPrimitiveThumbnailAsync(PrimitiveAsset primitive)
    {
        const int side = 128;
        try
        {
            byte[] pixels = await System.Threading.Tasks.Task.Run(() =>
                SparkyEdit.PlaybackPipeline.SceneComposition.PrimitiveRasterizer.Render(primitive.Shape, System.Numerics.Vector3.Zero, side));

            var bitmap = new Avalonia.Media.Imaging.WriteableBitmap(
                new PixelSize(side, side), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Unpremul);
            using (var frame = bitmap.Lock())
            {
                for (int y = 0; y < side; y++)
                    System.Runtime.InteropServices.Marshal.Copy(pixels, y * side * 4, frame.Address + y * frame.RowBytes, side * 4);
            }
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>A small picture of an imported glTF model, drawn by the same rasterizer the viewer uses (turned a little so it does not look flat). Null when it cannot be made.</summary>
    private static async System.Threading.Tasks.Task<Avalonia.Media.Imaging.Bitmap?> RenderModelThumbnailAsync(ModelAsset asset)
    {
        const int side = 128;
        try
        {
            byte[]? pixels = await System.Threading.Tasks.Task.Run(() =>
            {
                SparkyEdit.PlaybackPipeline.SceneComposition.ModelData? data = ModelImporter.TryLoad(asset, out _);
                return data == null
                    ? null
                    : SparkyEdit.PlaybackPipeline.SceneComposition.ModelRasterizer.Render(data, new System.Numerics.Vector3(10, -30, 0), side, false, asset.TextureFilter);
            });
            if (pixels == null)
                return null;

            var bitmap = new Avalonia.Media.Imaging.WriteableBitmap(
                new PixelSize(side, side), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Unpremul);
            using (var frame = bitmap.Lock())
            {
                for (int y = 0; y < side; y++)
                    System.Runtime.InteropServices.Marshal.Copy(pixels, y * side * 4, frame.Address + y * frame.RowBytes, side * 4);
            }
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>What the card is showing as its picture (null while it only shows its icon). The folder cards use it for their preview mosaic.</summary>
    public Avalonia.Media.IImage? PreviewImage => _image.Source;

    /// <summary>How <see cref="PreviewImage"/> fits its frame (a text picture is shown whole, the rest fills it).</summary>
    public Stretch PreviewStretch => _image.Stretch;

    /// <summary>The picture was found or drawn again.</summary>
    public event Action? PreviewChanged;

    /// <summary>The icon the card shows while it has no picture.</summary>
    public IconDrawAction GlyphIcon => Asset is PrimitiveAsset shape ? AssetIcons.ForPrimitive(shape.Shape) : AssetIcons.For(Asset.Type);

    private void SetPreview(Avalonia.Media.IImage picture)
    {
        _image.Source = picture;
        _glyph.IsVisible = false;
        PreviewChanged?.Invoke();
    }

    /// <summary>Draws the thumbnail again (a model whose texture filtering changed).</summary>
    public void RefreshThumbnail() => _ = LoadThumbnailAsync();

    private async System.Threading.Tasks.Task LoadThumbnailAsync()
    {
        if (Asset is TrackItemAsset or RotoItemAsset)
        {
            // (Re)find the video behind the track (the project was just opened, the video's cache was rebuilt, the video was deleted ...)
            _trackThumb?.ReloadFootage();
            return;
        }

        if (Asset is ModelAsset model)
        {
            var picture = await RenderModelThumbnailAsync(model);
            if (picture != null)
            {
                SetPreview(picture);
                _glyph.IsVisible = false;
            }
            return;
        }

        if (Asset is TextAsset textAsset)
        {
            // The text's own picture (made by TextRasterizer, a transparent PNG), shown small on the card
            var textBmp = await System.Threading.Tasks.Task.Run(() => SparkyEdit.PlaybackPipeline.SceneComposition.TextRasterizer.RenderThumbnail(textAsset));


            if (textBmp != null)
            {
                _image.Stretch = Stretch.Uniform;
                SetPreview(textBmp);
                _glyph.IsVisible = false;
            }
            return;
        }

        if (Asset is AdjustmentAsset or TemplateAsset or SharedTransformAsset or CaptionItemAsset or DepthItemAsset)
            return; // no picture: the card keeps its icon

        if (Asset is MaterialAsset mat)
        {
            _image.Stretch = Stretch.Uniform;
            SetPreview(SparkyEdit.Features.PbrSphereThumbnail.Render(mat, 160));
            _glyph.IsVisible = false;
            return;
        }

        if (Asset is PrimitiveAsset { Shape: PrimitiveShape.Sun or PrimitiveShape.Light or PrimitiveShape.Camera or PrimitiveShape.Sky })
            return; // a light / the camera / the sky has no picture: the sun / bulb / camera / sky icon stays

        if (Asset is PrimitiveAsset primitive)
        {
            var picture = await RenderPrimitiveThumbnailAsync(primitive);
            if (picture != null)
            {
                SetPreview(picture);
                _glyph.IsVisible = false;
            }
            return;
        }

        var bmp = await AssetThumbnails.LoadAsync(ThumbnailPath());
        if (bmp == null)
            return;

        SetPreview(bmp);
        _glyph.IsVisible = false;
    }

    // =========================================================================
    // VIEW MODE (grid card / list row)
    // =========================================================================

    private static TextBlock Cell(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = ThemeColors.Neutral[9],
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>Column widths shared by the rows and the list header: thumbnail, name, type, duration, details, size.</summary>
    public const string ListColumns = "72,*,60,64,110,70";

    private static void Detach(Control c)
    {
        if (c.Parent is Panel p)
            p.Children.Remove(c);
    }

    public void SetViewMode(AssetViewMode mode)
    {
        if (_mode == mode && Child != null)
            return;
        _mode = mode;

        Detach(_thumb);
        Detach(_nameHost);
        Detach(_info);
        Detach(_typeCell);
        Detach(_durText);
        Detach(_detailText);
        Detach(_sizeText);

        if (mode == AssetViewMode.Grid)
        {
            Width = CardWidth;
            Margin = new Thickness(0, 0, 8, 8);
            Padding = new Thickness(0);
            _thumb.Width = double.NaN;
            _thumb.Height = ThumbHeight;
            _thumb.Margin = new Thickness(0);
            _badge.IsVisible = true;
            _nameHost.Margin = new Thickness(6, 3, 6, 0);
            _nameHost.VerticalAlignment = VerticalAlignment.Top;

            _stack.Children.Clear();
            _stack.Children.Add(_thumb);
            _stack.Children.Add(_nameHost);
            _stack.Children.Add(_info);
            Child = _stack;
        }
        else
        {
            Margin = new Thickness(0, 0, 8, 2);
            Padding = new Thickness(4);
            _thumb.Width = 64;
            _thumb.Height = 36;
            _thumb.Margin = new Thickness(0, 0, 8, 0);
            _badge.IsVisible = false;
            _nameHost.Margin = new Thickness(0, 0, 8, 0);
            _nameHost.VerticalAlignment = VerticalAlignment.Center;

            _row ??= new Grid { ColumnDefinitions = new ColumnDefinitions(ListColumns) };
            _row.Children.Clear();
            _row.Children.Add(_thumb);
            Place(_nameHost, 1);
            Place(_typeCell, 2);
            Place(_durText, 3);
            Place(_detailText, 4);
            Place(_sizeText, 5);
            Child = _row;
        }

        Refresh();
    }

    private void Place(Control c, int column)
    {
        Grid.SetColumn(c, column);
        _row!.Children.Add(c);
    }

    /// <summary>Grid cards stretch too: the panel works out how many fit per row and hands each card its share of the leftover width, so the row has no gap at the right.</summary>
    public void SetGridWidth(double width)
    {
        if (_mode == AssetViewMode.Grid && width > 0)
            Width = width;
    }

    /// <summary>List rows stretch: the panel tells each row the width to take.</summary>
    public void SetListWidth(double width)
    {
        if (_mode == AssetViewMode.List && width > 0)
            Width = width;
    }

    // =========================================================================
    // INLINE RENAME
    // =========================================================================

    /// <summary>Swaps the name for a text box. Enter / losing focus confirms, Escape cancels.</summary>
    public void BeginRename()
    {
        if (IsRenaming || IsBusy)
            return;

        IsRenaming = true;
        _renameDone = false;

        var box = PanelTextBox.Create(null, 20);
        box.Text = Asset.Name;
        box.Padding = new Thickness(4, 0);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                EndRename(box, commit: true, restoreFocus: true);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                EndRename(box, commit: false, restoreFocus: true);
                e.Handled = true;
            }
        };
        box.LostFocus += (_, _) => EndRename(box, commit: true, restoreFocus: false);

        _nameHost.Child = box;
        box.Focus();
        box.SelectAll();
    }

    private void EndRename(TextBox box, bool commit, bool restoreFocus)
    {
        if (_renameDone)
            return;
        _renameDone = true;
        IsRenaming = false;

        var text = box.Text?.Trim();
        _nameHost.Child = _name;

        // Hand the keyboard back to the panel so Delete / F2 / Enter keep working
        // (not when focus was lost to a click elsewhere: that click owns the focus now)
        if (restoreFocus)
            this.FindAncestorOfType<AssetPanelControl>()?.Focus();

        if (commit && !string.IsNullOrEmpty(text) && text != Asset.Name)
            RenameCommitted?.Invoke(this, text);
    }

    /// <summary>Re-reads the asset's name (after a rename).</summary>
    public void RefreshName()
    {
        _name.Text = Asset.Name;
        ApplyToolTip();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (IsRenaming)
            return;
        ToolTip.SetIsOpen(this, false); // a click / the start of a drag dismisses the tooltip
        Pressed?.Invoke(this, e);
        _dragOrigin = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ? e.GetPosition(this) : null;
        _dragTrigger = _dragOrigin != null ? e : null;
    }

    /// <summary>A track card: the crosshair follows the pointer along the path while it is over the picture, and the video shows that moment.</summary>
    private void ScrubTrackPreview(PointerEventArgs e)
    {
        if (_trackThumb == null || IsRenaming)
            return;

        // anywhere over the card counts (picture, name or details): the left edge is the start of the track, the right edge its end
        double width = Bounds.Width;
        if (width > 0)
            _trackThumb.ScrubTo(e.GetPosition(this).X / width);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        ScrubTrackPreview(e);
        if (_dragOrigin is not { } origin)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragOrigin = null;
            return;
        }

        var p = e.GetPosition(this);
        if (Math.Abs(p.X - origin.X) < DragThreshold && Math.Abs(p.Y - origin.Y) < DragThreshold)
            return;

        _dragOrigin = null;
        var trigger = _dragTrigger;
        _dragTrigger = null;
        if (trigger != null)
            DragStarted?.Invoke(this, trigger);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        bool click = _dragOrigin != null && !IsRenaming && e.InitialPressMouseButton == MouseButton.Left;
        _dragOrigin = null;
        _dragTrigger = null;
        if (click)
            Clicked?.Invoke(this);
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _hovered = true;
        // A real pointer-enter: tooltips may show again (not while our own drag runs)
        if (!AssetPanelContext.Instance.IsDraggingAssets)
            AssetPanelContext.Instance.TooltipsSuppressed = false;
        Refresh();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = false;
        _trackThumb?.ResetScrub();
        Refresh();
    }
}
