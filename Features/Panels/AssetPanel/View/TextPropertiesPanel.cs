namespace SparkyEdit.AssetPanel;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Helpers;
using System;
using System.Collections.Generic;

/// <summary>
/// The text box of a <see cref="TextAsset"/>: only the words. How the text looks (font, size, colours ...) is the Text effect of the clip, with the rest of the effects, where it can be keyframed.
/// One form for every place that edits a text (the Text card of the Effect Controls panel and the "Edit Text" window). Changes apply at once (the viewers redraw by themselves);
/// <see cref="Sync"/> reads the asset back into the box, e.g. after the text was typed on the picture.
/// </summary>
public sealed class TextPropertiesPanel : StackPanel
{
    private TextAsset _asset;
    private readonly global::SparkyEdit.TimelinePanel.Core.Clip? _clip;
    private readonly Action<TextAsset>? _assetReplaced;
    private readonly Action? _changed;
    private readonly Action<string>? _renamed;
    private readonly Func<IReadOnlyList<global::SparkyEdit.TimelinePanel.Core.Clip>>? _getTargets;
    private readonly TextBox _textBox;
    private bool _syncing;
    private bool _mixed;

    public TextAsset Asset => _asset;

    /// <summary>True while the clip is being given its own copy of the text: the host must not rebuild this panel then (it would lose the focus while typing).</summary>
    public bool IsReplacingAsset { get; private set; }

    /// <param name="clip">The clip this panel edits the text of, if any: a text that other clips play too (a duplicated text) is first copied for this clip, so typing changes only it.</param>
    /// <param name="assetReplaced">Called with the copy when that happened.</param>
    /// <param name="getTargets">The clips the words are typed into (the selection of the Effect Controls panel): every Text clip in it gets the new text, not just <paramref name="clip"/>.</param>
    public TextPropertiesPanel(TextAsset asset, Action? changed = null, Action<string>? renamed = null, global::SparkyEdit.TimelinePanel.Core.Clip? clip = null, Action<TextAsset>? assetReplaced = null, Func<IReadOnlyList<global::SparkyEdit.TimelinePanel.Core.Clip>>? getTargets = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        _asset = asset;
        _clip = clip;
        _assetReplaced = assetReplaced;
        _changed = changed;
        _renamed = renamed;
        _getTargets = getTargets;
        Spacing = 6;

        // The box has a fixed size: the text scrolls inside it, the card never grows or jumps while typing
        _textBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = Avalonia.Media.TextWrapping.NoWrap,
            Height = 80,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12,
            Foreground = ThemeColors.Neutral[14],
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            IsUndoEnabled = false, // Ctrl+Z / Ctrl+Y undo the project (every edit of the words is one step of its history), not a second private history of the box
        };
        _textBox.UseSlimScrollBars(); // thin bars without arrow buttons instead of the chunky default ones
        _textBox.TextChanged += (_, _) =>
        {
            if (_syncing)
                return;
            string value = _textBox.Text ?? string.Empty;
            // Mixed texts show an empty box: only what is really typed goes into every Text clip
            if (_mixed && value.Length == 0)
                return;
            if (value != _asset.Text || AnyTargetDiffers(value))
                Apply(value);
        };
        // The box owns the keyboard while it has the focus, so the app's undo / redo keys never reach the timeline: take them here
        _textBox.AddHandler(InputElement.KeyDownEvent, OnBoxKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Children.Add(_textBox);

        Sync();

        // The picture can change the text too (typing on the viewer): follow it while this panel is on screen
        AttachedToVisualTree += (_, _) => Core.Instance.PoolChanged += OnPoolChanged;
        DetachedFromVisualTree += (_, _) => Core.Instance.PoolChanged -= OnPoolChanged;
    }

    private void OnPoolChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() => Sync());

    private void OnBoxKeyDown(object? sender, KeyEventArgs e)
    {
        bool ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0 || (e.KeyModifiers & KeyModifiers.Meta) != 0;
        if (!ctrl)
            return;
        bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        bool undo = e.Key == Key.Z && !shift;
        bool redo = (e.Key == Key.Z && shift) || e.Key == Key.Y;
        if (!undo && !redo)
            return;

        e.Handled = true;
        global::SparkyEdit.TimelinePanel.ITimelineCommands commands = global::SparkyEdit.TimelinePanel.Features.TimelineCommands.Instance;
        if (undo)
            commands.Undo();
        else
            commands.Redo();
        Sync(force: true); // the box is focused, so it would not follow the words that were just put back
    }

    /// <summary>Puts the asset's text into the box (while it is being typed in, it is left alone unless <paramref name="force"/>). Shows "Mixed" when the selected Text clips say different things.</summary>
    public void Sync(bool force = false)
    {
        // The clip may have been given another asset (a copy made, or that undone): follow it
        if (_clip?.Asset is TextAsset current && !ReferenceEquals(current, _asset))
            _asset = current;

        _syncing = true;
        try
        {
            _mixed = ComputeMixed(out TextAsset? first);
            string shown = _mixed ? string.Empty : (first ?? _asset).Text;
            _textBox.Watermark = _mixed ? "Mixed" : null;
            if ((force || !_textBox.IsFocused) && (_textBox.Text ?? string.Empty) != shown)
                _textBox.Text = shown;
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>True when more than one Text clip is selected and they do not all say the same.</summary>
    private bool ComputeMixed(out TextAsset? first)
    {
        first = null;
        List<global::SparkyEdit.TimelinePanel.Core.Clip> targets = TargetTextClips();
        if (targets.Count == 0)
            return false;
        first = targets[0].Asset as TextAsset;
        foreach (global::SparkyEdit.TimelinePanel.Core.Clip c in targets)
        {
            if (c.Asset is TextAsset t && first != null && !string.Equals(t.Text, first.Text, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>The Text clips the words go into: the selection (without those on locked tracks, which must not change), or the one clip this panel was made for.</summary>
    private List<global::SparkyEdit.TimelinePanel.Core.Clip> TargetTextClips()
    {
        List<global::SparkyEdit.TimelinePanel.Core.Clip> result = [];
        if (_getTargets != null)
        {
            foreach (global::SparkyEdit.TimelinePanel.Core.Clip c in _getTargets())
            {
                if (c.Asset is TextAsset && c.Track is not { IsLocked: true })
                    result.Add(c);
            }
        }
        if (result.Count == 0 && _clip is { Asset: TextAsset } own)
            result.Add(own);
        return result;
    }

    private bool AnyTargetDiffers(string value)
    {
        foreach (global::SparkyEdit.TimelinePanel.Core.Clip c in TargetTextClips())
        {
            if (c.Asset is TextAsset t && t.Text != value)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Every Text clip of the selection gets the words, as ONE undo step (a text that other clips share is first copied for its clip, so unselected clips keep theirs;
    /// the copy, the words and the automatic name are all in that step).
    /// </summary>
    private void Apply(string value)
    {
        List<global::SparkyEdit.TimelinePanel.Core.Clip> targets = TargetTextClips();
        if (targets.Count == 0)
        {
            SetText(_asset, value); // not a clip of the timeline (nothing to undo)
            _changed?.Invoke();
            return;
        }

        IsReplacingAsset = true;
        try
        {
            using (global::SparkyEdit.TimelinePanel.Core.ChangeTracker.Track(label: "Edit Text"))
            {
                foreach (global::SparkyEdit.TimelinePanel.Core.Clip c in targets)
                {
                    try
                    {
                        global::SparkyEdit.TimelinePanel.Core.TimelineEditor.Clips.MakeTextUnique(c);
                    }
                    catch (Exception ex)
                    {
                        global::SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not make the text unique", ex);
                        continue;
                    }

                    if (c.Asset is TextAsset text && !string.Equals(text.Text, value, StringComparison.Ordinal))
                        SetText(text, value);
                }
            }

            // The box keeps following the first clip: it may have got a copy of its text
            if (targets[0].Asset is TextAsset first && !ReferenceEquals(first, _asset))
            {
                _asset = first;
                _assetReplaced?.Invoke(first);
            }
        }
        finally
        {
            IsReplacingAsset = false;
        }

        _changed?.Invoke();
        Sync(); // the texts are the same now: no more "Mixed"
    }

    private void SetText(TextAsset asset, string value)
    {
        string beforeText = asset.Text;
        string beforeName = asset.Name;
        IReadOnlyList<TextSpan> beforeSpans = asset.Spans;
        bool automatic = asset.NameIsAutomatic(beforeText);
        asset.Text = value;
        if (automatic)
        {
            asset.Name = TextAsset.NameFor(asset.Text);
            _renamed?.Invoke(asset.Name);
        }
        global::SparkyEdit.TimelinePanel.Core.ChangeTracker.RecordTextContent(asset, beforeText, asset.Text, beforeName, asset.Name, beforeSpans, asset.Spans);
        Core.Instance.NotifyTextChanged(asset);
    }
}
