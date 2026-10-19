namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Helpers;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;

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
    private readonly StackPanel _rows;
    private readonly Border _headerStrip;
    private readonly List<ParamRowView> _rowViews = [];
    private bool _updating;

    public IReadOnlyList<ParamRowView> Rows => _rowViews;

    public EffectSectionView(EffectDef def, IParamEditor editor)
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
        titleBox.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(titleBox).Properties.IsLeftButtonPressed)
                return;
            bool collapsed = EffectControlsContext.Instance.CollapsedSections.Contains(_def.Id);
            EffectControlsContext.Instance.SetCollapsed(_def.Id, !collapsed);
            e.Handled = true;
        };

        _toggle = new PowerStateButton(ToggleState.On) { Margin = new Thickness(0, 0, 2, 0) };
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

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(8, 0, 6, 0) };
        Grid.SetColumn(titleBox, 0);
        Grid.SetColumn(_toggle, 1);
        Grid.SetColumn(_reset, 2);
        headerGrid.Children.Add(titleBox);
        headerGrid.Children.Add(_toggle);
        headerGrid.Children.Add(_reset);

        _headerStrip = new Border
        {
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[4],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Height = HeaderHeight,
            Child = headerGrid,
        };

        _rows = new StackPanel { Margin = new Thickness(6, 6, 6, 6) };
        foreach (ParamDef param in def.Params)
        {
            var row = new ParamRowView(_fx, param, editor);
            _rowViews.Add(row);
            _rows.Children.Add(row);
        }

        var stack = new StackPanel();
        stack.Children.Add(_headerStrip);
        stack.Children.Add(_rows);
        Child = stack;

        ApplyCollapsed();
    }

    public void ApplyCollapsed()
    {
        bool collapsed = EffectControlsContext.Instance.CollapsedSections.Contains(_def.Id);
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
        foreach (ParamRowView row in _rowViews)
            row.IsActiveParam = mine && row.Def.Key == key;
    }

    public void AbortScrub()
    {
        foreach (ParamRowView row in _rowViews)
            row.AbortScrub();
    }

    public void Update(SectionModel section, bool readOnly)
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
