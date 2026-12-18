namespace SparkyEdit.EffectControlsPanel;

using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>N number fields in a row labelled X / Y / Z. It is ONE parameter: one row, one reset. Edits are reported per component.</summary>
public sealed class VectorField : Grid
{
    private static readonly string[] Axes = ["X", "Y", "Z", "W"];

    private readonly ScrubNumberField[] _fields;

    public event Action? ScrubStarted;
    public event Action<int, double>? Scrubbed;

    /// <summary>(component, offset of all clips, spread step, size percent): see <see cref="ScrubNumberField.SpreadDragged"/>.</summary>
    public event Action<int, double, double, double?>? SpreadDragged;

    public Func<bool>? CanSpread
    {
        set
        {
            foreach (ScrubNumberField f in _fields)
                f.CanSpread = value;
        }
    }
    public event Action<bool>? ScrubEnded;
    public event Action<int, double>? Committed;
    public event Action<ScrubNumberField, bool>? TabRequested;

    public IReadOnlyList<ScrubNumberField> Fields => _fields;

    public VectorField(ParamDef def)
    {
        int count = Math.Min(4, ComponentsInfo.CountOf(def.Kind));
        _fields = new ScrubNumberField[count];

        var columns = new ColumnDefinitions();
        for (int i = 0; i < count; i++)
            columns.Add(new ColumnDefinition(1, GridUnitType.Star));
        ColumnDefinitions = columns;
        HorizontalAlignment = HorizontalAlignment.Stretch;

        for (int i = 0; i < count; i++)
        {
            int index = i;
            var field = new ScrubNumberField(def, Axes[i], TintOf(i, count));
            field.Margin = new Avalonia.Thickness(i == 0 ? 0 : 2, 0, 0, 0);
            field.ScrubStarted += () => ScrubStarted?.Invoke();
            field.Scrubbed += v => Scrubbed?.Invoke(index, v);
            field.SpreadDragged += (shared, step, size) => SpreadDragged?.Invoke(index, shared, step, size);
            field.ScrubEnded += commit => ScrubEnded?.Invoke(commit);
            field.Committed += v => Committed?.Invoke(index, v);
            field.TabRequested += backwards => TabRequested?.Invoke(field, backwards);

            SetColumn(field, i);
            Children.Add(field);
            _fields[i] = field;
        }
    }

    private static IBrush TintOf(int index, int count) =>
        count >= 3
            ? index switch
            {
                0 => ThemeColors.Danger[6],
                1 => ThemeColors.Success[6],
                2 => ThemeColors.Primary[6],
                _ => ThemeColors.Neutral[7],
            }
            : ThemeColors.Neutral[7];

    public void SetValue(ParamValue value, Components mixed)
    {
        for (int i = 0; i < _fields.Length; i++)
            _fields[i].SetValue(value[i], (mixed & ComponentsInfo.FromIndex(i)) != 0);
    }

    /// <summary>Shows only the given components (the others take no room and cannot be reached). Their values are untouched.</summary>
    public void SetShown(Components shown)
    {
        bool first = true;
        for (int i = 0; i < _fields.Length; i++)
        {
            bool visible = (shown & ComponentsInfo.FromIndex(i)) != 0;
            _fields[i].IsVisible = visible;
            ColumnDefinitions[i].Width = visible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            if (visible)
            {
                _fields[i].Margin = new Avalonia.Thickness(first ? 0 : 2, 0, 0, 0);
                first = false;
            }
        }
    }

    public bool IsReadOnly
    {
        set
        {
            foreach (ScrubNumberField f in _fields)
                f.IsReadOnly = value;
        }
    }

    public void AbortScrub()
    {
        foreach (ScrubNumberField field in _fields)
            field.AbortScrub();
    }
}
