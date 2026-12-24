namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SparkyEdit.Helpers;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using SparkyEdit.AssetPanel;

/// <summary>One effect of the selected clips: header (chevron collapses, switch = the effect's own enable, reset = all defaults) and one row per parameter.</summary>
internal sealed class EffectSectionView : Border
{
    /// <summary>Height of the header strip (the keyframe lanes draw the same band).</summary>
    public const double HeaderHeight = 30;

    private readonly EffectDef _def;
    private readonly EffectRef _fx;
    private readonly IParamEditor _editor;

    private readonly ChevronIcon _chevron;
    private readonly TextBlock _title;
    private readonly PowerStateButton _toggle;
    private readonly ResetIconButton _reset;
    private readonly RemoveIconButton? _remove;
    private readonly StackPanel _rows;
    private readonly Border _headerStrip;
    private readonly List<ParamRowView> _rowViews = [];
    private bool _updating;
    private TextBlock? _textureName;
    private Border? _textureClear;
    private LinkRow? _linkRow; // the Link effect's Target / Source pickers and graph
    private readonly MatteSourceRow? _matteRow;
    private readonly MaterialRow? _materialRow;
    private readonly List<IControlRow> _controlRows = []; // the custom controls of the effect (EffectControl): a curve editor per "curve" control, a LUT list per "lut" control
    private bool _isSelected;

    public EffectRef EffectRef => _fx;
    public EffectDef EffectDef => _def;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            BorderBrush = _isSelected ? ThemeColors.Primary[8] : ThemeColors.Neutral[4];
            _headerStrip.Background = _isSelected ? new SolidColorBrush(ThemeColors.Primary[8].Color, 0.22) : ThemeColors.Neutral[3];
        }
    }

    public IReadOnlyList<ParamRowView> Rows => _rowViews;

    public IReadOnlyList<IControlRow> ControlRows => _controlRows;

    /// <param name="onRemove">Set for a section that is not an effect of the Effects panel but can still be taken off (a shared transform): the trash button calls it.</param>
    /// <param name="showPower">false = no on/off switch.</param>
    /// <param name="topRow">An extra control row above the parameter rows (the pivot mode of a shared transform).</param>
    public EffectSectionView(
        EffectDef def,
        IParamEditor editor,
        Action? onRemove = null,
        bool showPower = true,
        Control? topRow = null,
        Action<EffectRef, KeyModifiers>? onHeaderSelect = null,
        Action<EffectRef, Point>? onHeaderContextMenu = null)
    {
        _def = def;
        _fx = def.Ref;
        _editor = editor;

        // A card per effect: header strip + rows
        Background = ThemeColors.Neutral[2];
        BorderBrush = ThemeColors.Neutral[4];
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Margin = new Thickness(8, 8, 8, 0);
        ClipToBounds = true;

        _chevron = new ChevronIcon();
        _title = new TextBlock
        {
            Text = def.Name,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeColors.Neutral[14],
            VerticalAlignment = VerticalAlignment.Center,
        };

        var titleBox = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
        titleBox.Children.Add(_chevron);
        titleBox.Children.Add(_title);
        SparkyEdit.EffectsPanel.ShaderEffectDefinition? lib = def.Library;
        bool needsDepth = lib?.NeedsDepth ?? false, needsMatte = lib?.NeedsMatte ?? false, needsBackdrop = lib?.NeedsBackdrop ?? false, needsTime = lib?.NeedsTime ?? false;
        if (needsDepth || needsMatte)
        {
            // Stage 05: this effect reads depth / a matte of the clip
            string what = needsDepth && needsMatte ? "depth + matte" : needsDepth ? "depth" : "matte";
            var badge = new TextBlock { Text = "uses " + what, FontSize = 10, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            ToolTip.SetTip(badge, needsDepth
                ? "This effect reads the depth of the clip. Generate depth in the Depth panel for this effect to work; without it the effect does nothing special."
                : "This effect reads a subject matte: the alpha of the picture (a Rotoscope cut-out, keyed footage or a PNG cut-out).");
            titleBox.Children.Add(badge);
        }
        if (needsBackdrop)
        {
            // Stage 07: this effect reads what is on the canvas under the layer
            var badge = new TextBlock { Text = "uses backdrop", FontSize = 10, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            ToolTip.SetTip(badge, "This effect reads the picture UNDER the layer (the video, the 3D scene and the layers below it). Put it last in the layer's effect list: it only sees the backdrop in the layer's last pass. " +
                "On an adjustment layer, inside a transition, on a layer with a blend mode and on a 3D object it shows the plain layer.");
            titleBox.Children.Add(badge);
        }
        if (needsTime)
        {
            // Stage 08: this effect reads other frames of the clip (FetchAt): "uses frames -6...0"
            (int tMin, int tMax) = lib?.TimeWindow ?? (0, 0);
            var badge = new TextBlock { Text = $"uses frames {tMin}\u2026{tMax}".Replace("-", "\u2212"), FontSize = 10, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            ToolTip.SetTip(badge, "This effect reads other frames of the clip's own picture (the decoded source, NOT the result of the effects before it): from " + tMin + " to " + tMax + " frames around the current one. " +
                "Put an effect that needs earlier effects at those times FIRST in the list. Every extra frame is decoded and kept on the GPU, so a wide window costs playback speed and memory. A still image or a project clip has no other frames: the effect shows the plain picture.");
            titleBox.Children.Add(badge);
        }
        if (onHeaderSelect != null)
            ToolTip.SetTip(titleBox, "Click to collapse / expand  \u2022  Ctrl+click to select for Copy / Cut");
        titleBox.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(titleBox).Properties.IsLeftButtonPressed)
                return;
            if (onHeaderSelect != null && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
            {
                onHeaderSelect(_fx, e.KeyModifiers);
                e.Handled = true;
                return;
            }
            bool collapsed = EffectControlsContext.Instance.CollapsedSections.Contains(_def.SectionKey);
            EffectControlsContext.Instance.SetCollapsed(_def.SectionKey, !collapsed);
            e.Handled = true;
        };

        _toggle = new PowerStateButton(ToggleState.On) { Margin = new Thickness(0, 0, 2, 0) };
        _toggle.IsVisible = showPower;
        ToolTip.SetTip(_toggle, "Turn " + def.Name + " on or off");
        _toggle.StateChanged += state =>
        {
            if (!_updating)
                _editor.SetSectionEnabled(_fx, state == ToggleState.On);
        };

        _reset = new ResetIconButton(
            "Reset " + def.Name + " (hold Shift to delete all its keyframes)",
            "Delete all keyframes of " + def.Name + " (the current values stay)"
        );
        _reset.Click += () =>
        {
            if (_reset.DeleteMode)
                _editor.ClearKeyframes(_fx, null);
            else
                _editor.ResetEffect(_fx);
        };

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto"), Margin = new Thickness(8, 0, 6, 0) };
        Grid.SetColumn(titleBox, 0);
        Grid.SetColumn(_toggle, 1);
        Grid.SetColumn(_reset, 2);
        headerGrid.Children.Add(titleBox);
        headerGrid.Children.Add(_toggle);
        headerGrid.Children.Add(_reset);

        // An effect of the Effects panel sits only on the clips it was applied to: it can be taken off again (undo brings it back, with its values and keyframes)
        if (def.IsApplied || onRemove != null)
        {
            _remove = new RemoveIconButton(onRemove != null ? "Take the selected clips out of this group (they go back to their own movement)" : "Remove " + def.Name + " from the selected clips");
            _remove.Click += () =>
            {
                if (onRemove != null)
                    onRemove();
                else
                    _editor.RemoveEffect(_fx);
            };
            Grid.SetColumn(_remove, 3);
            headerGrid.Children.Add(_remove);

            // The effects are drawn in the order they are listed in: the arrows move this one up (drawn sooner) or down (drawn later). Audio effects always run in the mixer's fixed order.
            if (SparkyEdit.EffectsPanel.EffectLibrary.Find(def.Id) is { IsAudio: false })
            {
                var up = new MoveIconButton("Move " + def.Name + " up: it is drawn before the effects below it", true);
                var down = new MoveIconButton("Move " + def.Name + " down: it is drawn after the effects above it", false);
                up.Click += () => _editor.MoveEffect(_fx, -1);
                down.Click += () => _editor.MoveEffect(_fx, 1);
                var arrows = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
                arrows.Children.Add(up);
                arrows.Children.Add(down);
                Grid.SetColumn(arrows, 4);
                headerGrid.Children.Add(arrows);
            }
        }

        _headerStrip = new Border
        {
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Height = HeaderHeight,
            Child = headerGrid,
        };
        _headerStrip.PointerPressed += (_, e) =>
        {
            var props = e.GetCurrentPoint(_headerStrip).Properties;
            if (onHeaderContextMenu != null && props.IsRightButtonPressed)
            {
                TopLevel? top = TopLevel.GetTopLevel(this);
                Point windowPos = top != null ? e.GetPosition(top) : e.GetPosition(_headerStrip);
                onHeaderContextMenu(_fx, windowPos);
                e.Handled = true;
                return;
            }
            if (onHeaderSelect != null && props.IsLeftButtonPressed && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
            {
                onHeaderSelect(_fx, e.KeyModifiers);
                e.Handled = true;
            }
        };

        _rows = new StackPanel { Margin = new Thickness(6, 6, 6, 6) };
        foreach (ParamDef param in def.Params)
        {
            if (param.PanelHidden)
                continue; // data, not a control: no row view (a roto outline has 128 points x a key per frame)
            var row = new ParamRowView(_fx, param, editor);
            _rowViews.Add(row);
            _rows.Children.Add(row);
        }

        // The Particles effect starts with its picture: one click on the name picks an image, the cross goes back to the round puff
        if (def.Id == "particles")
            _rows.Children.Insert(0, BuildTextureRow());

        // The Chroma Key can learn the screen from what is painted over it: Paint Background / Paint Subject buttons on top of the rows
        if (def.Id == SparkyEdit.EffectsPanel.ShaderEffectDefinition.IdPrefix + "chromakey")
            _rows.Children.Insert(0, new ChromaKeyPaintRow(_fx, editor));

        // The Link effect picks its Target and Source from lists (parameters of this clip / of every clip), and draws what it does
        if (def.Library is { IsLink: true })
        {
            _linkRow = new LinkRow(_fx, editor);
            _rows.Children.Insert(0, _linkRow);
        }

        if (def.Id == EffectRegistry.Opacity.Id)
        {
            _matteRow = new MatteSourceRow(_fx, editor);
            _rows.Children.Add(_matteRow);
        }

        if (def.Id == EffectRegistry.Material.Id)
        {
            _materialRow = new MaterialRow(_fx, editor);
            _rows.Children.Insert(0, _materialRow);
        }

        // The custom controls the effect declares ("controls" in its .speffect) come first, in the order they are declared
        if (def.Library is { Controls.Count: > 0 } library)
        {
            for (int i = library.Controls.Count - 1; i >= 0; i--)
            {
                Control row = global::SparkyEdit.EffectControlsPanel.ControlRows.Create(_fx, editor, library.Controls[i]);
                _controlRows.Insert(0, (IControlRow)row);
                _rows.Children.Insert(0, row);
            }
        }

        if (topRow != null)
            _rows.Children.Insert(0, topRow);

        var stack = new StackPanel();
        stack.Children.Add(_headerStrip);
        stack.Children.Add(_rows);
        Child = stack;

        ApplyCollapsed();
    }

    // ---- the particle texture row ----

    private Control BuildTextureRow()
    {
        _textureName = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0) };
        var pick = new Border
        {
            Height = 22,
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = _textureName,
        };
        ToolTip.SetTip(pick, "Choose one of the project's images in a window for the particles (a name like smoke_4x4.png is a sprite sheet of 4 x 4)");
        pick.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(pick).Properties.IsLeftButtonPressed)
                ShowAssetMenu(pick);
        };

        _textureClear = new Border
        {
            Width = 22,
            Height = 22,
            Margin = new Thickness(4, 0, 0, 0),
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new TextBlock { Text = "\u2715", FontSize = 10, Foreground = ThemeColors.Neutral[13], HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        ToolTip.SetTip(_textureClear, "Back to the round puffs");
        _textureClear.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(_textureClear).Properties.IsLeftButtonPressed)
            {
                ParticleStyling.SetTexture(TimelineEditor.Clips.GetSelected(), null);
                RefreshTextureRow();
            }
        };

        var grid = new Grid { Margin = new Thickness(0, 2, 0, 4), ColumnDefinitions = new ColumnDefinitions("110,*,Auto") };
        var label = new TextBlock { Text = "Texture", FontSize = 12, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(22, 0, 0, 0) };
        Grid.SetColumn(pick, 1);
        Grid.SetColumn(_textureClear, 2);
        grid.Children.Add(label);
        grid.Children.Add(pick);
        grid.Children.Add(_textureClear);
        RefreshTextureRow();
        return grid;
    }

    /// <summary>Opens the picture window (the project's images as thumbnails to scroll through); the choice becomes the particles' texture.</summary>
    private void ShowAssetMenu(Control anchor)
    {
        string? current = TimelineEditor.Clips.GetSelected().Where(ParticleStyling.IsParticleClip).Select(c => ParticleStyling.TextureOf(c.Asset as ImageAsset)).FirstOrDefault();
        ParticleTexturePickerWindow.Show(TopLevel.GetTopLevel(this) as Window, current, path =>
        {
            ParticleStyling.SetTexture(TimelineEditor.Clips.GetSelected(), path);
            RefreshTextureRow();
        });
    }

    private async System.Threading.Tasks.Task PickTextureAsync()
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } provider)
                return;
            var files = await provider.OpenFilePickerSafeAsync(new FilePickerOpenOptions
            {
                Title = "Particle texture (smoke_4x4.png = a sprite sheet of 4 x 4 pictures)",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Pictures") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif"] }],
            });
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path)
                return;
            ParticleStyling.SetTexture(TimelineEditor.Clips.GetSelected(), path);
            RefreshTextureRow();
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("Could not set the particle texture: " + ex.Message, "Particles");
        }
    }

    private void RefreshTextureRow()
    {
        if (_textureName == null || _textureClear == null)
            return;
        string? path = TimelineEditor.Clips.GetSelected().Where(ParticleStyling.IsParticleClip).Select(c => ParticleStyling.TextureOf(c.Asset as ImageAsset)).FirstOrDefault();
        bool has = !string.IsNullOrWhiteSpace(path);
        _textureName.Text = has ? System.IO.Path.GetFileName(path) : "None (round puffs) - choose an asset";
        _textureName.Opacity = has ? 1.0 : 0.6;
        _textureClear.IsVisible = has;
    }

    public void ApplyCollapsed()
    {
        bool collapsed = EffectControlsContext.Instance.CollapsedSections.Contains(_def.SectionKey);
        _rows.IsVisible = !collapsed;
        _headerStrip.BorderThickness = collapsed ? new Thickness(0) : new Thickness(0, 0, 0, 1);
        _chevron.Collapsed = collapsed;

        // The same notification also carries the value-graph tracks that were opened / closed
        foreach (ParamRowView row in _rowViews)
            row.ApplyGraph();
    }

    public void SetActiveParam(EffectRef fx, string key)
    {
        bool mine = _fx == fx;
        foreach (IControlRow control in _controlRows)
            control.SetActiveParam(fx, key);
        foreach (ParamRowView row in _rowViews)
            row.IsActiveParam = mine && row.Def.Key == key;
    }

    public void AbortScrub()
    {
        foreach (IControlRow control in _controlRows)
            control.AbortScrub();
        foreach (ParamRowView row in _rowViews)
            row.AbortScrub();
    }

    public void Update(SectionModel section, bool readOnly, int localFrame = 0)
    {
        _updating = true;
        try
        {
            _toggle.IsEnabled = !readOnly;
            _toggle.State = section.Enabled;
        }
        finally
        {
            _updating = false;
        }

        if (_remove != null)
            _remove.IsActive = !readOnly;
        RefreshTextureRow();
        _linkRow?.Refresh();
        _matteRow?.Refresh();
        _materialRow?.Refresh();
        foreach (IControlRow control in _controlRows)
            control.Update(section, localFrame, readOnly);
        _reset.CanReset = section.IsModified && !readOnly;
        _reset.CanDelete = section.HasKeys && !readOnly;
        bool effectOn = section.Enabled != ToggleState.Off;
        _title.Foreground = effectOn ? ThemeColors.Neutral[14] : ThemeColors.Neutral[9];
        _rows.Opacity = effectOn ? 1.0 : 0.55;

        // "Uniform Scale" is only a UI lock for the Scale row: it never changes how the scale is stored
        bool uniform = false;
        for (int i = 0; i < section.Rows.Count; i++)
        {
            if (section.Rows[i].Def.Key == "uniformScale")
                uniform = section.Rows[i].Value.AsBool;
        }

        for (int i = 0; i < _rowViews.Count && i < section.Rows.Count; i++)
        {
            _rowViews[i].UniformLock = uniform;
            _rowViews[i].Update(section.Rows[i]);
        }
    }
}

/// <summary>The collapse arrow of a section header: a stroked chevron (points right when collapsed, down when open). Brightens while the pointer is over the header.</summary>
internal sealed class ChevronIcon : Control
{
    private bool _collapsed;

    public ChevronIcon()
    {
        Width = 20;
        Height = 20;
        IsHitTestVisible = false; // the header's title area takes the click
        VerticalAlignment = VerticalAlignment.Center;
    }

    public bool Collapsed
    {
        get => _collapsed;
        set
        {
            if (_collapsed == value)
                return;
            _collapsed = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        double cx = Bounds.Width / 2;
        double cy = Bounds.Height / 2;
        const double arm = 4.6; // half the chevron's width

        var chevron = new StreamGeometry();
        using (StreamGeometryContext g = chevron.Open())
        {
            if (_collapsed)
            {
                // >  (nudged so the visual weight sits in the middle of the box)
                g.BeginFigure(new Point(cx - (arm * 0.55), cy - arm), false);
                g.LineTo(new Point(cx + (arm * 0.55), cy));
                g.LineTo(new Point(cx - (arm * 0.55), cy + arm));
            }
            else
            {
                // v
                g.BeginFigure(new Point(cx - arm, cy - (arm * 0.55)), false);
                g.LineTo(new Point(cx, cy + (arm * 0.55)));
                g.LineTo(new Point(cx + arm, cy - (arm * 0.55)));
            }
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(ThemeColors.Neutral[11], 2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), chevron);
    }
}
