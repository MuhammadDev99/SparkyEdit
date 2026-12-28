namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// The top of the Link effect's section, three steps: [Target Property] (a dropdown of this clip's parameters), [Clip Source] (a handle you drag onto a clip of the timeline, tinted like an effect drop; the clip itself
/// by default) and [Property Source] (a dropdown of the parameters of THAT clip, plus the wobble), then a line that says what the link is doing and a graph of the
/// six-second page around the playhead (dashed = the source over its range, solid = after Delay, Smooth, Curve and Invert). The other settings (Delay, Smooth, Curve, Source / Output range, Invert, Wobble speed) are the section's ordinary rows.
/// Every pick is ONE undo step through the panel's editor; a pick that would make the source depend on the target is refused with a message. See <see cref="LinkResolver"/>.
/// </summary>
internal sealed class LinkRow : StackPanel
{
    /// <summary>One line of a picker: the clip (0 = none / this clip's own), the parameter address (0 = none), and what the list shows.</summary>
    private readonly record struct Entry(int ClipId, int Code, string Label);

    private const int WobbleClipId = -1; // the "Wobble" line of the source list (not a parameter)
    private const int AudioAutoClipId = -2; // audio-reactive mode (auto-picks timeline audio or the dropped audio clip)
    private const int NoiseClipId = -3; // the seeded noise line of the source list
    private const int MarkerClipId = -4; // the timeline markers line of the source list

    private readonly EffectRef _fx;
    private readonly IParamEditor _editor;
    private readonly PickerField _target = new("Choose the parameter this link drives");
    private readonly Button _addTarget;
    private readonly ScrubNumberField _targetScale;
    private readonly Grid _targetScaleRow;
    private readonly StackPanel _extraTargetsPanel = new() { Spacing = 4 };
    private readonly List<(int Slot, PickerField Field, ScrubNumberField Scale, Grid ScaleRow, StackPanel Container)> _extraTargets = [];
    private bool _addingTarget;
    private readonly ClipSourceField _sourceClip = new();
    private readonly PickerField _sourceProp = new("Choose the parameter of the source clip that the target follows");
    private readonly TextBlock _status;
    private readonly LinkGraph _graph;
    private readonly TextBlock _readout;
    private readonly StackPanel _block; // the graph + its text line + the pin: the part that sticks
    private readonly Border _slot; // where the block sits in the row (the block is only DRAWN lower while it sticks, so the layout never changes)
    private readonly PinButton _pin = new();
    private ScrollViewer? _stickScroll;
    private static readonly HashSet<EffectRef> s_sticky = []; // which Links have sticking on: kept across the row rebuilds of a selection change
    private readonly List<Entry> _targets = [];
    private readonly List<Entry> _sources = [];
    private string _signature = string.Empty;
    private int _sourcesFor = int.MinValue; // the id of the clip the Property Source list was made for (0 = none)
    private string _message = string.Empty; // an error the user caused (a loop); shown until the next refresh that changes something

    public LinkRow(EffectRef fx, IParamEditor editor)
    {
        _fx = fx;
        _editor = editor;
        Spacing = 4;
        Margin = new Thickness(0, 2, 0, 6);

        _target.Picked += i => OnTargetPicked(0, i);
        _sourceProp.Picked += i => OnPropertyPicked(i);
        _sourceClip.ResetRequested += OnClipReset;
        _sourceClip.BeginDrag = MakeDragRequest;
        _addTarget = new Button { Content = "+", FontSize = 12, Width = 24, Height = 22, Padding = new Thickness(0), Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(_addTarget, "Add another target property driven by this link");
        _addTarget.Click += (_, _) => OnAddTargetClicked();
        var targetRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        targetRow.Children.Add(_target);
        Grid.SetColumn(_addTarget, 1);
        targetRow.Children.Add(_addTarget);
        Children.Add(Labeled("Target Property", targetRow));

        string primaryScaleKey = LinkResolver.TargetScaleKeys[0];
        ParamDef primaryScaleDef = EffectRegistry.FindParam(ClipEffects.LinkDefId, primaryScaleKey)
            ?? new ParamDef(primaryScaleKey, "Intensity", ParamKind.Number, new ParamValue(100), Min: 1, Max: 200, Step: 1, Unit: "%", Decimals: 0);
        _targetScale = new ScrubNumberField(primaryScaleDef);
        _targetScale.ScrubStarted += () => _editor.BeginScrub(_fx, primaryScaleKey);
        _targetScale.Scrubbed += v => _editor.Scrub(new ParamValue(v), Components.X);
        _targetScale.ScrubEnded += commit => _editor.EndScrub(commit);
        _targetScale.Committed += v => _editor.Commit(_fx, primaryScaleKey, new ParamValue(v), Components.X);
        _targetScaleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("118,*"), Margin = new Thickness(0, 0, 0, 2) };
        var primaryScaleLabel = new TextBlock { Text = "Intensity", FontSize = 11, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(32, 0, 0, 0) };
        Grid.SetColumn(_targetScale, 1);
        _targetScaleRow.Children.Add(primaryScaleLabel);
        _targetScaleRow.Children.Add(_targetScale);
        Children.Add(_targetScaleRow);

        Children.Add(_extraTargetsPanel);
        Children.Add(Labeled("Clip Source", _sourceClip));
        Children.Add(Labeled("Property Source", _sourceProp));

        _status = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(22, 0, 0, 0) };
        Children.Add(_status);

        _graph = new LinkGraph { Margin = new Thickness(6, 2, 6, 0) };
        _graph.Followed = () =>
        {
            // the playhead moved (a scrub in progress included): the text line under the graph follows it too
            TlClip? c = ClipOf();
            EffectInstance? l = c == null ? null : LinkResolver.FindLink(c, _fx);
            if (c != null && l != null)
                _readout.Text = ReadoutOf(c, l);
        };
        _readout = new TextBlock { FontSize = 10, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 0, 0, 0) };
        var graphArea = new Grid();
        graphArea.Children.Add(_graph);
        _pin.HorizontalAlignment = HorizontalAlignment.Right;
        _pin.VerticalAlignment = VerticalAlignment.Top;
        _pin.Margin = new Thickness(0, 4, 8, 0);
        _pin.Clicked += TogglePin;
        graphArea.Children.Add(_pin);
        _block = new StackPanel();
        _block.Children.Add(graphArea);
        _block.Children.Add(_readout);
        _slot = new Border { Child = _block };
        Children.Add(_slot);
        var autoRange = new Button { Content = "Auto range", FontSize = 11, Margin = new Thickness(22, 2, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        ToolTip.SetTip(autoRange, "Set Source min / max to the lowest and highest value the source takes while this clip lasts");
        autoRange.Click += (_, _) => OnAutoRange();
        Children.Add(autoRange);
    }

    // ------------------------------------------------------------------------------------------------------ pin

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _pin.Pinned = s_sticky.Contains(_fx);
        _stickScroll = this.FindAncestorOfType<ScrollViewer>();
        if (_stickScroll != null)
            _stickScroll.ScrollChanged += OnStickScroll;
        LayoutUpdated += OnStickLayout;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_stickScroll != null)
            _stickScroll.ScrollChanged -= OnStickScroll;
        _stickScroll = null;
        LayoutUpdated -= OnStickLayout;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnStickScroll(object? sender, ScrollChangedEventArgs e) => UpdateSticky();

    private void OnStickLayout(object? sender, EventArgs e) => UpdateSticky();

    private void TogglePin()
    {
        if (!s_sticky.Remove(_fx))
            s_sticky.Add(_fx);
        _pin.Pinned = s_sticky.Contains(_fx);
        UpdateSticky();
    }

    /// <summary>
    /// Sticky like a section header: while this Link's section is scrolling past the top, the graph is drawn just under the ruler strip;
    /// the section's end pushes it out again. Outside the section's bounds it sits in its row as usual.
    /// </summary>
    private void UpdateSticky()
    {
        double shift = 0;
        EffectSectionView? section = this.FindAncestorOfType<EffectSectionView>();
        if (_pin.Pinned && _stickScroll != null && section != null && _slot.IsEffectivelyVisible
            && _slot.TranslatePoint(default, _stickScroll) is { } slotTop
            && section.TranslatePoint(new Point(0, section.Bounds.Height), _stickScroll) is { } sectionEnd)
        {
            double room = sectionEnd.Y - (slotTop.Y + _slot.Bounds.Height); // how far down it can go inside its section
            shift = Math.Clamp(KeyframeLaneCanvas.RulerHeight - slotTop.Y, 0, Math.Max(0, room));
        }

        if (Math.Abs(shift - (_block.RenderTransform is TranslateTransform t ? t.Y : 0)) < 0.1)
            return;
        bool stuck = shift > 0;
        _block.RenderTransform = stuck ? new TranslateTransform(0, shift) : null;
        _block.Background = stuck ? ThemeColors.Neutral[2] : null;

        // draw (and hit-test) over the rows that come after it, at every level up to the section
        for (Visual? v = _block; v != null && v != section; v = v.GetVisualParent())
            v.ZIndex = stuck ? 1 : 0;
    }

    private void OnAutoRange()
    {
        TlClip? clip = ClipOf();
        EffectInstance? link = clip == null ? null : LinkResolver.FindLink(clip, _fx);
        if (clip == null || link == null)
            return;
        _message = string.Empty;
        if (!LinkResolver.TryMeasureRange(clip, link, out double lo, out double hi))
        {
            Refuse("Auto range needs an audio or property source that changes while this clip lasts.");
            return;
        }
        _editor.CommitMany(_fx,
        [
            (LinkResolver.InMinKey, new ParamValue(Math.Round(lo, 4)), Components.X),
            (LinkResolver.InMaxKey, new ParamValue(Math.Round(hi, 4)), Components.X),
        ], "Link: auto range");
    }

    private string ReadoutOf(TlClip clip, EffectInstance link)
    {
        const string legend = "Dashed: source    Solid: result    Red line: playhead (6 s page)";
        int local = LinkGraph.PlayheadNow() - clip.Start;
        EffectScrubSession? scrub = SessionManager.Instance.Current as EffectScrubSession;
        if (!LinkResolver.Evaluate(clip, link, local, scrub, out double raw, out double shaped))
            return legend;
        double outMin = SceneBuilder.ParamCore(clip, link.Ref, LinkResolver.OutMinKey, local, scrub).X;
        double outMax = SceneBuilder.ParamCore(clip, link.Ref, LinkResolver.OutMaxKey, local, scrub).X;
        double scale = Math.Clamp(SceneBuilder.ParamCore(clip, link.Ref, LinkResolver.TargetScaleKeys[0], local, scrub).X, 1.0, 200.0) / 100.0;
        return string.Format(CultureInfo.InvariantCulture, "{0}\nNow: source {1:0}%  \u2192  value {2:0.##}", legend, raw * 100.0, outMin + ((outMax - outMin) * shaped * scale));
    }

    private static Grid Labeled(string label, Control field)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("118,*"), Margin = new Thickness(0, 1) };
        var text = new TextBlock { Text = label, FontSize = 12, Foreground = ThemeColors.Neutral[13], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(22, 0, 0, 0) };
        Grid.SetColumn(field, 1);
        grid.Children.Add(text);
        grid.Children.Add(field);
        return grid;
    }

    /// <summary>The selected clip that carries this Link (the first one when several do).</summary>
    private TlClip? ClipOf()
    {
        foreach (TlClip clip in TimelineEditor.Clips.GetSelected())
        {
            if (LinkResolver.FindLink(clip, _fx) != null && clip.Track?.Timeline != null)
                return clip;
        }
        return null;
    }

    /// <summary>Called whenever the panel updates (an edit, the playhead moving): keeps the pickers' lists and texts true and redraws the graph.</summary>
    public void Refresh()
    {
        TlClip? clip = ClipOf();
        EffectInstance? link = clip == null ? null : LinkResolver.FindLink(clip, _fx);
        if (clip == null || link == null)
        {
            _status.Text = string.Empty;
            _graph.Clear();
            return;
        }

        string signature = SignatureOf(clip);
        bool listsStale = signature != _signature;
        if (listsStale)
        {
            _signature = signature;
            _message = string.Empty;
            RebuildTargets(clip);
        }

        ClipEffects? effects = clip.Effects;
        Span<int> targetCodes = stackalloc int[LinkResolver.MaxTargets];
        int validTargetCount = 0;
        int setTargetCount = 0;
        for (int s = 0; s < LinkResolver.MaxTargets; s++)
        {
            targetCodes[s] = LinkResolver.TargetAt(effects, _fx, s);
            if (targetCodes[s] != 0)
            {
                setTargetCount++;
                if (LinkResolver.TryFind(clip, targetCodes[s], out _))
                    validTargetCount++;
            }
        }
        int targetCode = targetCodes[0];
        int kind = IntOf(effects, SourceKindKey);
        int sourceClipId = IntOf(effects, SourceClipKey);
        int sourceCode = IntOf(effects, SourceKey);
        bool wobble = kind is LinkResolver.SourceWobble or LinkResolver.SourceNoise or LinkResolver.SourceMarker; // a generated source: it is not a value of a clip
        bool audio = kind == LinkResolver.SourceAudio;

        // The Property Source list belongs to the Clip Source: it is made again when the clip changes (or when the effects of the clips do)
        TlClip? sourceClip = audio && sourceClipId == 0
            ? LinkResolver.ResolveAudioClip(clip, 0, clip.Start)
            : LinkResolver.ResolveSource(clip, sourceClipId);
        int sourcesFor = sourceClip?.Id ?? 0;
        if (listsStale || sourcesFor != _sourcesFor)
        {
            _sourcesFor = sourcesFor;
            RebuildSources(sourceClip);
        }

        // The pickers' texts
        bool targetOk = targetCode != 0 && LinkResolver.TryFind(clip, targetCode, out _);
        _target.Text = targetCode == 0 ? "Choose a parameter..." : targetOk ? LabelOf(_targets, 0, targetCode) : "(this parameter is gone)";
        _target.Dim = targetCode == 0 || !targetOk;
        _targetScale.SetValue(LinkResolver.TargetScaleAt(effects, _fx, 0), false);
        _targetScaleRow.IsVisible = targetCode != 0;

        SyncExtraTargetRows(clip, targetCodes);
        _addTarget.IsEnabled = !_addingTarget && setTargetCount < LinkResolver.MaxTargets;

        // The Clip Source: the clip the Property Source is read from (nothing for the wobble: it is not a clip's value)
        string clipText = wobble ? kind == LinkResolver.SourceMarker ? "This timeline" : "None (generated)" : audio && sourceClip == null ? "Auto (timeline audio)" : sourceClip == null ? "(this clip is gone)" : ReferenceEquals(sourceClip, clip) ? "This clip" : NameOf(sourceClip);
        _sourceClip.Set(clipText, dim: wobble || (!audio && sourceClip == null), canReset: !wobble && sourceClipId != 0);

        bool sourceOk;
        if (wobble)
        {
            sourceOk = true;
            _sourceProp.Text = kind switch
            {
                LinkResolver.SourceNoise => "Noise (seeded)",
                LinkResolver.SourceMarker => "Timeline markers (pulse)",
                _ => "Wobble (smooth noise)",
            };
        }
        else if (audio)
        {
            sourceOk = sourceCode is >= LinkResolver.AudioPeak and <= LinkResolver.AudioHigh;
            _sourceProp.Text = AudioModeLabel(sourceCode);
        }
        else
        {
            sourceOk = sourceCode != 0 && sourceClip != null && LinkResolver.TryFind(sourceClip, sourceCode, out _);
            _sourceProp.Text = sourceClip == null ? "(drop a clip on Clip Source)" : sourceCode == 0 ? "Choose a property..." : sourceOk ? LabelOf(_sources, sourceClip.Id, sourceCode) : "(that clip has no such property)";
        }
        _sourceProp.Dim = !wobble && !sourceOk;

        // What the link is doing
        if (_message.Length > 0)
        {
            _status.Text = _message;
            _status.Foreground = ThemeColors.Danger[9];
        }
        else
        {
            _status.Foreground = ThemeColors.Neutral[10];
            if (setTargetCount == 0 || (!wobble && sourceCode == 0))
                _status.Text = "Choose a Target Property and a Property Source: the target then follows it, live. To follow another clip, drag the Clip Source handle onto that clip in the timeline.";
            else if (validTargetCount == 0)
                _status.Text = "The target parameter is not on this clip any more (its effect was removed). The link does nothing.";
            else if (!sourceOk)
                _status.Text = "The source is gone (its clip or effect was removed). Drop a clip on Clip Source and choose a property again. The link does nothing until then.";
            else if (!link.Enabled)
                _status.Text = "This Link is switched off.";
            else if (validTargetCount > 1)
                _status.Text = $"Live: driving {validTargetCount} targets (their own values and keys are replaced while this link is on).";
            else
                _status.Text = "Live: the target's own value and keys are replaced while this link is on.";
        }

        _graph.Set(clip, link.Ref);
        _readout.Text = ReadoutOf(clip, link);
    }

    private static string SignatureOf(TlClip clip)
    {
        // What the lists are made from: which clips there are, their names and which effects they carry (not the values: those change all the time)
        var hash = new HashCode();
        hash.Add(clip.Id);
        Timeline? timeline = clip.Track?.Timeline;
        if (timeline != null)
        {
            foreach (TlClip c in timeline.Clips)
            {
                hash.Add(c.Id);
                hash.Add(NameOf(c));
                hash.Add(c.Type);
                if (c.Effects != null)
                {
                    for (int i = 0; i < c.Effects.Items.Count; i++)
                    {
                        hash.Add(c.Effects.Items[i].Ref.DefId, StringComparer.Ordinal);
                        hash.Add(c.Effects.Items[i].Ref.Instance);
                    }
                }
            }
        }
        return hash.ToHashCode().ToString(CultureInfo.InvariantCulture);
    }

    private static string NameOf(TlClip clip) => string.IsNullOrWhiteSpace(clip.Asset?.Name) ? $"{clip.Type} clip {clip.Id}" : clip.Asset!.Name;

    private void RebuildTargets(TlClip clip)
    {
        _targets.Clear();
        _targets.Add(new Entry(0, 0, "(none)"));
        foreach (LinkParam p in LinkResolver.ParamsOf(clip))
            _targets.Add(new Entry(0, p.Code, p.Label));
        List<string> labels = _targets.ConvertAll(e => e.Label);
        _target.SetItems(labels);
        foreach (var extra in _extraTargets)
            extra.Field.SetItems(labels);
    }

    private void SyncExtraTargetRows(TlClip clip, ReadOnlySpan<int> targetCodes)
    {
        var desired = new List<(int Slot, int Code)>();
        int firstFree = -1;
        for (int s = 1; s < LinkResolver.MaxTargets; s++)
        {
            if (targetCodes[s] != 0)
                desired.Add((s, targetCodes[s]));
            else if (firstFree < 0)
                firstFree = s;
        }
        if (_addingTarget && firstFree > 0)
            desired.Add((firstFree, 0));
        else if (_addingTarget && firstFree < 0)
            _addingTarget = false;

        bool structureChanged = desired.Count != _extraTargets.Count;
        if (!structureChanged)
        {
            for (int i = 0; i < desired.Count; i++)
            {
                if (_extraTargets[i].Slot != desired[i].Slot)
                {
                    structureChanged = true;
                    break;
                }
            }
        }

        if (structureChanged)
        {
            _extraTargets.Clear();
            _extraTargetsPanel.Children.Clear();
            List<string> labels = _targets.ConvertAll(e => e.Label);
            for (int i = 0; i < desired.Count; i++)
            {
                int slot = desired[i].Slot;
                var field = new PickerField("Choose another parameter this link drives");
                field.SetItems(labels);
                field.Picked += idx => OnTargetPicked(slot, idx);
                var remove = new Button { Content = "\u00d7", FontSize = 12, Width = 24, Height = 22, Padding = new Thickness(0), Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
                ToolTip.SetTip(remove, "Remove this target");
                remove.Click += (_, _) => OnRemoveExtraTarget(slot);
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                row.Children.Add(field);
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                Grid labeled = Labeled($"Target {slot + 1}", row);

                string scaleKey = LinkResolver.TargetScaleKeys[slot];
                ParamDef scaleDef = EffectRegistry.FindParam(ClipEffects.LinkDefId, scaleKey)
                    ?? new ParamDef(scaleKey, "Intensity", ParamKind.Number, new ParamValue(100), Min: 1, Max: 200, Step: 1, Unit: "%", Decimals: 0);
                var scaleField = new ScrubNumberField(scaleDef);
                scaleField.ScrubStarted += () => _editor.BeginScrub(_fx, scaleKey);
                scaleField.Scrubbed += v => _editor.Scrub(new ParamValue(v), Components.X);
                scaleField.ScrubEnded += commit => _editor.EndScrub(commit);
                scaleField.Committed += v => _editor.Commit(_fx, scaleKey, new ParamValue(v), Components.X);

                var scaleRow = new Grid { ColumnDefinitions = new ColumnDefinitions("118,*"), Margin = new Thickness(0, 0, 0, 2) };
                var scaleLabel = new TextBlock { Text = "Intensity", FontSize = 11, Foreground = ThemeColors.Neutral[10], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(32, 0, 0, 0) };
                Grid.SetColumn(scaleField, 1);
                scaleRow.Children.Add(scaleLabel);
                scaleRow.Children.Add(scaleField);

                var container = new StackPanel { Spacing = 2 };
                container.Children.Add(labeled);
                container.Children.Add(scaleRow);

                _extraTargets.Add((slot, field, scaleField, scaleRow, container));
                _extraTargetsPanel.Children.Add(container);
            }
        }

        for (int i = 0; i < desired.Count; i++)
        {
            int code = desired[i].Code;
            bool ok = code != 0 && LinkResolver.TryFind(clip, code, out _);
            _extraTargets[i].Field.Text = code == 0 ? "Choose a parameter..." : ok ? LabelOf(_targets, 0, code) : "(this parameter is gone)";
            _extraTargets[i].Field.Dim = code == 0 || !ok;
            _extraTargets[i].Scale.SetValue(LinkResolver.TargetScaleAt(clip.Effects, _fx, _extraTargets[i].Slot), false);
            _extraTargets[i].ScaleRow.IsVisible = code != 0;
        }
    }

    private void OnAddTargetClicked()
    {
        if (_addingTarget)
            return;
        _addingTarget = true;
        _message = string.Empty;
        Refresh();
    }

    private void OnRemoveExtraTarget(int slot)
    {
        TlClip? clip = ClipOf();
        if (clip == null)
            return;
        _message = string.Empty;
        if (LinkResolver.TargetAt(clip.Effects, _fx, slot) == 0)
        {
            _addingTarget = false;
            Refresh();
            return;
        }
        RemoveExtraTargetCommitted(clip, slot);
    }

    private void RemoveExtraTargetCommitted(TlClip clip, int removeSlot)
    {
        var kept = new List<(int Code, double Scale)>(LinkResolver.MaxTargets - 1);
        for (int s = 1; s < LinkResolver.MaxTargets; s++)
        {
            if (s == removeSlot)
                continue;
            int code = LinkResolver.TargetAt(clip.Effects, _fx, s);
            if (code != 0)
                kept.Add((code, LinkResolver.TargetScaleAt(clip.Effects, _fx, s)));
        }
        var updates = new List<(string Key, ParamValue Value, Components Mask)>((LinkResolver.MaxTargets - 1) * 2);
        for (int s = 1; s < LinkResolver.MaxTargets; s++)
        {
            int code = s - 1 < kept.Count ? kept[s - 1].Code : 0;
            double scale = s - 1 < kept.Count ? kept[s - 1].Scale : 100.0;
            updates.Add((LinkResolver.TargetKeys[s], new ParamValue(code), Components.X));
            updates.Add((LinkResolver.TargetScaleKeys[s], new ParamValue(scale), Components.X));
        }
        _addingTarget = false;
        _editor.CommitMany(_fx, updates, "Link: remove target");
    }

    /// <summary>The Property Source list: the wobble, then only the parameters of the Clip Source (a short list, not every parameter of the timeline).</summary>
    private static string AudioModeLabel(int mode) => mode switch
    {
        LinkResolver.AudioPeak => "Audio: Peak Envelope",
        LinkResolver.AudioBeatPulse => "Audio: Beat Pulse",
        LinkResolver.AudioEnergy => "Audio: Smooth Energy",
        LinkResolver.AudioGate => "Audio: Transient Gate",
        LinkResolver.AudioBass => "Audio: Bass",
        LinkResolver.AudioMid => "Audio: Mid",
        LinkResolver.AudioHigh => "Audio: High",
        _ => "Audio: Beat Pulse",
    };

    private void RebuildSources(TlClip? sourceClip)
    {
        _sources.Clear();
        _sources.Add(new Entry(WobbleClipId, 0, "Wobble (smooth noise)"));
        _sources.Add(new Entry(NoiseClipId, 0, "Noise (seeded)"));
        _sources.Add(new Entry(MarkerClipId, 0, "Timeline markers (pulse)"));
        _sources.Add(new Entry(AudioAutoClipId, LinkResolver.AudioBeatPulse, "Audio: Beat Pulse"));
        _sources.Add(new Entry(AudioAutoClipId, LinkResolver.AudioPeak, "Audio: Peak Envelope"));
        _sources.Add(new Entry(AudioAutoClipId, LinkResolver.AudioEnergy, "Audio: Smooth Energy"));
        _sources.Add(new Entry(AudioAutoClipId, LinkResolver.AudioGate, "Audio: Transient Gate"));
        _sources.Add(new Entry(AudioAutoClipId, LinkResolver.AudioBass, "Audio: Bass"));
        _sources.Add(new Entry(AudioAutoClipId, LinkResolver.AudioMid, "Audio: Mid"));
        _sources.Add(new Entry(AudioAutoClipId, LinkResolver.AudioHigh, "Audio: High"));
        if (sourceClip != null && sourceClip.Type != ClipType.Audio)
        {
            foreach (LinkParam p in LinkResolver.ParamsOf(sourceClip))
                _sources.Add(new Entry(sourceClip.Id, p.Code, p.Label));
        }
        _sourceProp.SetItems(_sources.ConvertAll(e => e.Label));
    }

    private static string LabelOf(List<Entry> entries, int clipId, int code)
    {
        foreach (Entry e in entries)
        {
            if (e.Code == code && (clipId == 0 || e.ClipId == clipId || e.ClipId == 0))
                return e.Label;
        }
        return "(unknown parameter)";
    }

    private const string TargetKey = LinkResolver.TargetKey;
    private const string SourceKindKey = LinkResolver.SourceKindKey;
    private const string SourceClipKey = LinkResolver.SourceClipKey;
    private const string SourceKey = LinkResolver.SourceKey;

    private int IntOf(ClipEffects? effects, string key) => (int)Math.Round(ClipEffects.Get(effects, _fx, key, 0).X);

    // ------------------------------------------------------------------------------------------------------ picks

    private void OnTargetPicked(int slot, int index)
    {
        TlClip? clip = ClipOf();
        if (clip == null || index < 0 || index >= _targets.Count)
            return;
        int code = _targets[index].Code;
        _message = string.Empty;

        if (code == 0)
        {
            if (slot == 0)
                _editor.CommitMany(_fx, [(LinkResolver.TargetKey, new ParamValue(0), Components.X)], "Link: clear target");
            else if (LinkResolver.TargetAt(clip.Effects, _fx, slot) != 0)
                RemoveExtraTargetCommitted(clip, slot);
            else
            {
                _addingTarget = false;
                Refresh();
            }
            return;
        }

        // Prevent duplicate target on the same Link
        for (int s = 0; s < LinkResolver.MaxTargets; s++)
        {
            if (s != slot && LinkResolver.TargetAt(clip.Effects, _fx, s) == code)
            {
                Refuse("That property is already targeted by this link.");
                return;
            }
        }

        // The source may not depend on the target
        if (SourceOf(clip) is { } src && LinkResolver.WouldLoop(clip, code, src.Clip, src.Code))
        {
            Refuse("That would make a loop: the source already depends on this target.");
            return;
        }

        if (slot > 0)
        {
            _addingTarget = false;
            _editor.CommitMany(_fx, [(LinkResolver.TargetKeys[slot], new ParamValue(code), Components.X)], "Link: add target");
            return;
        }

        // The output range starts as the target's own slider range (the link then sweeps the whole parameter); the sliders below fine-tune it
        var values = new List<(string Key, ParamValue Value, Components Mask)> { (LinkResolver.TargetKey, new ParamValue(code), Components.X) };
        if (LinkResolver.TryFind(clip, code, out LinkParam target))
        {
            bool speed = target.Fx.DefId == SpeedRamp.DefId && target.Def.Key == SpeedRamp.SpeedKey;
            (double lo, double hi) = speed ? (50.0, 200.0) : LinkResolver.RangeOf(target.Def); // the full speed range (1..10000%) is no useful sweep
            if (speed)
                values.Add((LinkResolver.SmoothKey, new ParamValue(0.15), Components.X));
            values.Add((LinkResolver.OutMinKey, new ParamValue(Math.Round(lo, 3)), Components.X));
            values.Add((LinkResolver.OutMaxKey, new ParamValue(Math.Round(hi, 3)), Components.X));
        }
        _editor.CommitMany(_fx, values, "Link: choose target");
    }

    private void OnPropertyPicked(int index)
    {
        TlClip? clip = ClipOf();
        if (clip == null || index < 0 || index >= _sources.Count)
            return;
        Entry pick = _sources[index];
        _message = string.Empty;

        if (pick.ClipId == WobbleClipId)
        {
            _editor.CommitMany(_fx,
            [
                (LinkResolver.SourceKindKey, new ParamValue(LinkResolver.SourceWobble), Components.X),
                (LinkResolver.SourceKey, new ParamValue(0), Components.X),
            ], "Link: wobble source");
            return;
        }
        if (pick.ClipId == NoiseClipId || pick.ClipId == MarkerClipId)
        {
            _editor.CommitMany(_fx,
            [
                (LinkResolver.SourceKindKey, new ParamValue(pick.ClipId == NoiseClipId ? LinkResolver.SourceNoise : LinkResolver.SourceMarker), Components.X),
                (LinkResolver.SourceKey, new ParamValue(0), Components.X),
            ], pick.ClipId == NoiseClipId ? "Link: noise source" : "Link: marker source");
            return;
        }
        if (pick.ClipId == AudioAutoClipId)
        {
            TlClip? curSrc = LinkResolver.ResolveSource(clip, IntOf(clip.Effects, SourceClipKey));
            int keepAudioClip = curSrc is { Type: ClipType.Audio } ? curSrc.Id : 0;
            if (LinkResolver.IsBand(pick.Code))
                PrewarmBands(clip, keepAudioClip);
            _editor.CommitMany(_fx,
            [
                (LinkResolver.SourceKindKey, new ParamValue(LinkResolver.SourceAudio), Components.X),
                (LinkResolver.SourceClipKey, new ParamValue(keepAudioClip), Components.X),
                (LinkResolver.SourceKey, new ParamValue(pick.Code), Components.X),
            ], "Link: audio-reactive source");
            return;
        }

        TlClip? sourceClip = LinkResolver.ResolveSource(clip, IntOf(clip.Effects, SourceClipKey));
        if (sourceClip == null)
        {
            Refuse("Drop a clip on Clip Source first: that clip is gone.");
            return;
        }
        for (int s = 0; s < LinkResolver.MaxTargets; s++)
        {
            int targetCode = LinkResolver.TargetAt(clip.Effects, _fx, s);
            if (targetCode != 0 && LinkResolver.WouldLoop(clip, targetCode, sourceClip, pick.Code))
            {
                Refuse("That would make a loop: that property already depends on one of this link's targets.");
                return;
            }
        }

        _editor.CommitMany(_fx,
        [
            (LinkResolver.SourceKindKey, new ParamValue(LinkResolver.SourceParameter), Components.X),
            (LinkResolver.SourceKey, new ParamValue(pick.Code), Components.X), // the Clip Source stays as it is (0 = this clip, so a copy of the clip follows ITS OWN parameter)
        ], "Link: choose source property");
    }

    /// <summary>The Property Source that stays valid when the Clip Source becomes <paramref name="newSource"/>: the same parameter if that clip has it too (the codes are names, the same on every clip), else none.</summary>
    private int KeptSourceCode(TlClip owner, TlClip newSource)
    {
        if (IntOf(owner.Effects, SourceKindKey) != LinkResolver.SourceParameter)
            return 0;
        int code = IntOf(owner.Effects, SourceKey);
        return code != 0 && LinkResolver.TryFind(newSource, code, out _) ? code : 0;
    }

    /// <summary>Why <paramref name="dropped"/> cannot be the Clip Source (null = it can): the timeline tints the clip red and shows the "not allowed" cursor.</summary>
    private string? CheckSourceClip(TlClip dropped)
    {
        TlClip? owner = ClipOf();
        if (owner == null)
            return "This Link is not on a selected clip.";
        if (dropped.Type == ClipType.Audio)
            return null;
        if (!LinkResolver.ParamsOf(dropped).Any())
            return "That clip has no parameter to follow.";
        int keep = KeptSourceCode(owner, dropped);
        if (keep != 0)
        {
            for (int s = 0; s < LinkResolver.MaxTargets; s++)
            {
                int targetCode = LinkResolver.TargetAt(owner.Effects, _fx, s);
                if (targetCode != 0 && LinkResolver.WouldLoop(owner, targetCode, dropped, keep))
                    return "That would make a loop.";
            }
        }
        return null;
    }

    private LinkSourceRequest? MakeDragRequest()
    {
        TlClip? owner = ClipOf();
        return owner == null ? null : new LinkSourceRequest(owner, CheckSourceClip, OnClipDropped);
    }

    /// <summary>A clip of the timeline was dropped on the Clip Source handle's drag: it becomes the clip the Property Source is read from (the chosen property stays when that clip has it too).</summary>
    private void OnClipDropped(TlClip dropped)
    {
        TlClip? clip = ClipOf();
        if (clip == null)
            return;
        _message = string.Empty;
        if (CheckSourceClip(dropped) is { } why)
        {
            Refuse(why);
            return;
        }

        if (dropped.Type == ClipType.Audio)
        {
            int curMode = IntOf(clip.Effects, SourceKindKey) == LinkResolver.SourceAudio
                ? IntOf(clip.Effects, SourceKey)
                : LinkResolver.AudioBeatPulse;
            if (curMode < LinkResolver.AudioPeak || curMode > LinkResolver.AudioHigh)
                curMode = LinkResolver.AudioBeatPulse;
            if (LinkResolver.IsBand(curMode))
                PrewarmBands(clip, dropped.Id);
            _editor.CommitMany(_fx,
            [
                (LinkResolver.SourceKindKey, new ParamValue(LinkResolver.SourceAudio), Components.X),
                (LinkResolver.SourceClipKey, new ParamValue(dropped.Id), Components.X),
                (LinkResolver.SourceKey, new ParamValue(curMode), Components.X),
            ], "Link: audio source clip");
            return;
        }

        _editor.CommitMany(_fx,
        [
            (LinkResolver.SourceKindKey, new ParamValue(LinkResolver.SourceParameter), Components.X),
            (LinkResolver.SourceClipKey, new ParamValue(dropped.Id == clip.Id ? 0 : dropped.Id), Components.X),
            (LinkResolver.SourceKey, new ParamValue(KeptSourceCode(clip, dropped)), Components.X),
        ], "Link: choose source clip");
    }

    /// <summary>Starts analysing the sound of the audio source in the background (Bass / Mid / High read the sound itself), so the first frame that needs it does not stall.</summary>
    private static void PrewarmBands(TlClip owner, int audioClipId)
    {
        TlClip? audioClip = LinkResolver.ResolveAudioClip(owner, audioClipId, owner.Start);
        if (audioClip?.Asset is SparkyEdit.AssetPanel.AudioAsset audio && PlaybackPipeline.AudioOutput.AudioPlanBuilder.WavPathOf(audio) is { } wav)
            AudioBands.Prewarm(wav);
    }

    private void OnClipReset()
    {
        if (ClipOf() is { } clip)
            OnClipDropped(clip);
    }

    private (TlClip Clip, int Code)? SourceOf(TlClip clip)
    {
        if (IntOf(clip.Effects, SourceKindKey) != LinkResolver.SourceParameter)
            return null;
        int code = IntOf(clip.Effects, SourceKey);
        TlClip? source = LinkResolver.ResolveSource(clip, IntOf(clip.Effects, SourceClipKey));
        return code == 0 || source == null ? null : (source, code);
    }

    private void Refuse(string text)
    {
        _message = text;
        _status.Text = text;
        _status.Foreground = ThemeColors.Danger[9];
        Refresh(); // the pickers show what the effect really holds again
    }
}

/// <summary>
/// The "Clip Source" of a Link: a field that shows the clip the Link reads from, with a handle (the circle) that is dragged onto a clip of the timeline. While it is dragged the clips under the pointer are tinted
/// like for an effect card (green = can be the source, red = cannot) and the drop makes that clip the Clip Source. "Reset" gives it back to the clip the Link sits on.
/// </summary>
internal sealed class ClipSourceField : Grid
{
    private const double DragThreshold = 5;

    private readonly Border _box;
    private readonly TextBlock _text;
    private readonly WhipIcon _icon;
    private readonly Border _reset;
    private Point? _origin;
    private PointerPressedEventArgs? _trigger;

    /// <summary>Makes the request the timeline works with (null = no drag possible right now).</summary>
    public Func<LinkSourceRequest?>? BeginDrag;

    /// <summary>"Reset" was clicked: the Clip Source goes back to the clip the Link sits on.</summary>
    public event Action? ResetRequested;

    public ClipSourceField()
    {
        ColumnDefinitions = new ColumnDefinitions("*,Auto");
        _icon = new WhipIcon { Width = 16, Height = 16, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _text = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(6, 0),
        };
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_icon, Dock.Left);
        row.Children.Add(_icon);
        row.Children.Add(_text);
        _box = new Border
        {
            Height = 22,
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center,
            Child = row,
        };
        ToolTip.SetTip(_box, "Drag this onto a clip in the timeline: the Link then follows a property of that clip. The clip it sits on is the default.");
        _box.PointerPressed += OnPressed;
        _box.PointerMoved += OnMoved;
        _box.PointerReleased += (_, _) => Cancel();
        _box.PointerCaptureLost += (_, _) => Cancel();

        var resetText = new TextBlock { Text = "Reset", FontSize = 11, Foreground = ThemeColors.Neutral[11], VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0) };
        _reset = new Border
        {
            Child = resetText,
            Cursor = new Cursor(StandardCursorType.Hand),
            IsVisible = false,
            Margin = new Thickness(2, 0, 0, 0),
        };
        ToolTip.SetTip(_reset, "Follow a property of the clip this Link sits on again");
        _reset.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_reset).Properties.IsLeftButtonPressed)
                return;
            e.Handled = true;
            ResetRequested?.Invoke();
        };
        _reset.PointerEntered += (_, _) => resetText.Foreground = ThemeColors.Neutral[13];
        _reset.PointerExited += (_, _) => resetText.Foreground = ThemeColors.Neutral[11];

        SetColumn(_reset, 1);
        Children.Add(_box);
        Children.Add(_reset);
    }

    public void Set(string text, bool dim, bool canReset)
    {
        _text.Text = text;
        _text.Opacity = dim ? 0.6 : 1.0;
        _reset.IsVisible = canReset;
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_box.IsEffectivelyEnabled || !e.GetCurrentPoint(_box).Properties.IsLeftButtonPressed)
            return;
        _origin = e.GetPosition(_box);
        _trigger = e;
        e.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_origin is not { } origin)
            return;
        if (!e.GetCurrentPoint(_box).Properties.IsLeftButtonPressed)
        {
            Cancel();
            return;
        }

        Point p = e.GetPosition(_box);
        if (Math.Abs(p.X - origin.X) < DragThreshold && Math.Abs(p.Y - origin.Y) < DragThreshold)
            return;

        PointerPressedEventArgs? trigger = _trigger;
        Cancel();
        if (trigger != null)
            StartDrag(trigger);
    }

    private void Cancel()
    {
        _origin = null;
        _trigger = null;
    }

    private void Highlight(bool on)
    {
        _box.BorderBrush = on ? ThemeColors.Primary[9] : ThemeColors.Neutral[5];
        _icon.Active = on;
    }

    private async void StartDrag(PointerPressedEventArgs trigger)
    {
        LinkSourceRequest? request = BeginDrag?.Invoke();
        if (request == null)
            return;

        LinkSourceDrag.Begin(request);
        Highlight(true);
        try
        {
            await DragDrop.DoDragDropAsync(trigger, LinkSourceDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Link source drag: " + ex.Message);
        }
        finally
        {
            LinkSourceDrag.End();
            Highlight(false);
            // The OS drag swallowed the mouse-up: tell the input dispatcher the button is no longer held
            InputDispatcher.Instance.EndExternalDrag();
        }
    }
}

/// <summary>The little "pick whip" handle: a ring with a dot and four ticks (a target to drag onto a clip).</summary>
internal sealed class WhipIcon : Control
{
    private bool _active;

    public bool Active
    {
        get => _active;
        set
        {
            if (_active == value)
                return;
            _active = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        IBrush brush = _active ? ThemeColors.Primary[9] : ThemeColors.Neutral[11];
        var pen = new Pen(brush, 1.4, lineCap: PenLineCap.Round);
        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        const double r = 4.5;
        context.DrawEllipse(null, pen, c, r, r);
        context.DrawEllipse(brush, null, c, 1.4, 1.4);
        context.DrawLine(pen, new Point(c.X, c.Y - r - 2.5), new Point(c.X, c.Y - r + 0.5));
        context.DrawLine(pen, new Point(c.X, c.Y + r - 0.5), new Point(c.X, c.Y + r + 2.5));
        context.DrawLine(pen, new Point(c.X - r - 2.5, c.Y), new Point(c.X - r + 0.5, c.Y));
        context.DrawLine(pen, new Point(c.X + r - 0.5, c.Y), new Point(c.X + r + 2.5, c.Y));
    }
}

/// <summary>A button-like field that opens a searchable list: the same kind of dropdown the choice parameters use.</summary>
internal sealed class PickerField : Grid
{
    private readonly Border _box;
    private readonly TextBlock _text;
    private readonly Popup _popup;
    private IReadOnlyList<string> _items = [];

    /// <summary>The index in the list that was clicked.</summary>
    public event Action<int>? Picked;

    public PickerField(string tip)
    {
        _text = new TextBlock
        {
            FontSize = 11,
            Foreground = ThemeColors.Neutral[13],
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(6, 0),
        };
        _box = new Border
        {
            Height = 22,
            CornerRadius = new CornerRadius(3),
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _text,
        };
        ToolTip.SetTip(_box, tip);
        _popup = new Popup
        {
            PlacementTarget = _box,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            IsLightDismissEnabled = true,
            WindowManagerAddShadowHint = false,
        };
        _box.PointerPressed += (_, e) =>
        {
            if (!_box.IsEffectivelyEnabled || !e.GetCurrentPoint(_box).Properties.IsLeftButtonPressed)
                return;
            e.Handled = true;
            if (_popup.IsOpen)
                _popup.IsOpen = false;
            else
                Open();
        };
        Children.Add(_box);
        Children.Add(_popup);
    }

    public string Text
    {
        get => _text.Text ?? string.Empty;
        set => _text.Text = value;
    }

    /// <summary>True = drawn dimmed (nothing chosen, or what was chosen is gone).</summary>
    public bool Dim
    {
        set => _text.Opacity = value ? 0.6 : 1.0;
    }

    public void SetItems(IReadOnlyList<string> items) => _items = items;

    private void Open()
    {
        var shown = new List<int>(_items.Count); // the index in the full list of every row shown
        bool filling = false;

        var search = new TextBox { Watermark = "Search", FontSize = 11, MinHeight = 24, Margin = new Thickness(4) };
        var list = new ListBox { MaxHeight = 280, FontSize = 11, Background = Brushes.Transparent };

        void Fill()
        {
            filling = true;
            string filter = search.Text?.Trim() ?? string.Empty;
            shown.Clear();
            var names = new List<string>();
            for (int i = 0; i < _items.Count; i++)
            {
                if (filter.Length > 0 && _items[i].IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                shown.Add(i);
                names.Add(_items[i]);
            }
            list.ItemsSource = names;
            list.SelectedIndex = -1;
            filling = false;
        }

        list.SelectionChanged += (_, _) =>
        {
            if (filling || list.SelectedIndex < 0 || list.SelectedIndex >= shown.Count)
                return;
            int index = shown[list.SelectedIndex];
            _popup.IsOpen = false;
            Picked?.Invoke(index);
        };
        search.TextChanged += (_, _) => Fill();

        var panel = new StackPanel { MinWidth = Math.Max(240, _box.Bounds.Width) };
        panel.Children.Add(search);
        panel.Children.Add(list);
        _popup.Child = new Border
        {
            Background = ThemeColors.Neutral[2],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Child = panel,
        };
        Fill();
        _popup.IsOpen = true;
        search.Focus();
        GuardScrolling(panel);
    }

    /// <summary>
    /// While the list is open the page behind it must not move (it used to scroll away from under the list): the mouse wheel anywhere but over the list closes the list and goes nowhere, and so does any
    /// other scroll of the panel (the scroll bar, a drag). Everything is let go again when the list closes.
    /// </summary>
    private void GuardScrolling(Control listPanel)
    {
        TopLevel? top = TopLevel.GetTopLevel(this);
        ScrollViewer? scroll = this.FindAncestorOfType<ScrollViewer>();

        void OnWheel(object? sender, PointerWheelEventArgs e)
        {
            if (!_popup.IsOpen)
                return;
            // A wheel over the list itself scrolls the list (it arrives in the popup's own window, or here when popups are drawn in the overlay)
            if (e.Source is Visual source && (ReferenceEquals(source, listPanel) || source.GetVisualAncestors().Contains(listPanel)))
                return;
            e.Handled = true;
            _popup.IsOpen = false;
        }

        void OnScrolled(object? sender, ScrollChangedEventArgs e)
        {
            if (_popup.IsOpen && e.OffsetDelta != default)
                _popup.IsOpen = false;
        }

        void OnClosed(object? sender, EventArgs e)
        {
            _popup.Closed -= OnClosed;
            top?.RemoveHandler(InputElement.PointerWheelChangedEvent, (EventHandler<PointerWheelEventArgs>)OnWheel);
            if (scroll != null)
                scroll.ScrollChanged -= OnScrolled;
        }

        top?.AddHandler(InputElement.PointerWheelChangedEvent, (EventHandler<PointerWheelEventArgs>)OnWheel, RoutingStrategies.Tunnel);
        if (scroll != null)
            scroll.ScrollChanged += OnScrolled;
        _popup.Closed += OnClosed;
    }
}


/// <summary>The little push-pin on the graph: tilted and grey when off, upright and in the accent colour when the graph is sticky within its effect.</summary>
internal sealed class PinButton : Control
{
    private static readonly Geometry Outline = StreamGeometry.Parse("M16,12V4H17V2H7V4H8V12L6,14V16H11.2V22H12.8V16H18V14L16,12M8.8,14L10,12.8V4H14V12.8L15.2,14H8.8Z");
    private static readonly Geometry Filled = StreamGeometry.Parse("M16,12V4H17V2H7V4H8V12L6,14V16H11.2V22H12.8V16H18V14L16,12Z");
    private bool _pinned;
    private bool _hover;

    public event Action? Clicked;

    public PinButton()
    {
        Width = 22;
        Height = 22;
        Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(this, "Keep the graph in view while you scroll through this effect");
        PointerEntered += (_, _) => { _hover = true; InvalidateVisual(); };
        PointerExited += (_, _) => { _hover = false; InvalidateVisual(); };
        PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            e.Handled = true;
            Clicked?.Invoke();
        };
    }

    public bool Pinned
    {
        get => _pinned;
        set
        {
            if (_pinned == value)
                return;
            _pinned = value;
            ToolTip.SetTip(this, value ? "Stop the graph following the scroll" : "Keep the graph in view while you scroll through this effect");
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        IBrush background = _hover ? ThemeColors.Neutral[4] : Brushes.Transparent; // transparent still takes the pointer
        context.DrawRectangle(background, null, new Rect(Bounds.Size), 3, 3);
        Matrix m = Matrix.CreateTranslation(-12, -12)
            * (_pinned ? Matrix.Identity : Matrix.CreateRotation(Math.PI / 4))
            * Matrix.CreateScale(0.65, 0.65)
            * Matrix.CreateTranslation(Bounds.Width / 2, Bounds.Height / 2);
        using (context.PushTransform(m))
            context.DrawGeometry(_pinned ? ThemeColors.Primary[9] : ThemeColors.Neutral[11], null, _pinned ? Filled : Outline);
    }
}

/// <summary>
/// The graph of a Link. The Y axis is the REAL output value of the target (speed %, scale ... with the target's unit), the dashed line + faint area is the source (0..100 %), the solid line is the result after
/// Delay, Smooth, Attack / Release, Threshold, Curve and Invert. It asks <see cref="LinkResolver.Evaluate"/> for every sample, so it shows exactly what the renderer uses.
/// The window is a page of about six seconds of the timeline: the playhead (red line + dot + live value) MOVES across it while you scrub or play, and the page only turns when the playhead leaves it.
/// Moving the playhead does not recompute the curve (only one Evaluate for the live value), so scrubbing stays smooth; a change of the effect rebuilds the curve at most about 30 times a second.
/// </summary>
internal sealed class LinkGraph : Control
{
    private const int MaxSamples = 600;
    private const double WindowSeconds = 6.0;
    private const long MinMsBetweenRebuilds = 33;
    private const double GutterLeftGuess = 30, GutterBottom = 15, PadTop = 6, PadRight = 8; // the left gutter itself is measured from the labels in Render; the guess only sizes the sample count

    private static readonly Typeface BoldFace = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private TlClip? _clip;
    private EffectRef _link;
    private long _lastBuild;
    private int _lastKey;
    private (TlClip Clip, EffectRef Link)? _pending; // a change waiting for the rebuild interval
    private bool _trailingQueued;

    // the page (window) the playhead is in, in clip frames
    private bool _hasWindow;
    private int _winStart;
    private int _winSpan;

    // what the arrays hold
    private bool _hasData;
    private int _n;
    private int _dataStart;
    private int _dataSpan;
    private int _clipStart;
    private double _fps = 30.0;
    private readonly double[] _raw = new double[MaxSamples + 1];
    private readonly double[] _out = new double[MaxSamples + 1];
    private double _yLo, _yHi, _refA, _refB;

    // the target parameter
    private double _defMin = double.NegativeInfinity, _defMax = double.PositiveInfinity, _default;
    private bool _hasDefault;
    private string _unit = string.Empty;

    // the live value at the playhead
    private bool _hasNow;
    private int _nowFrame;
    private double _nowRaw, _nowOut;

    public LinkGraph()
    {
        Height = 136;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        IsHitTestVisible = false;
    }

    // The graph follows the playhead by itself: the panel refresh is queued behind the viewer's frames while scrubbing, which made the line lag or stand still. Reading one int each tick is free.
    private DispatcherTimer? _follow;
    private int _lastPlayhead = int.MinValue;

    /// <summary>Called after the graph moved to a new playhead (the row updates its text line from it).</summary>
    public Action? Followed;

    /// <summary>The playhead as the user sees it: while the ruler is being dragged the timeline only moves its preview frame (the model is written once, on release), so the preview is what to follow.</summary>
    internal static int PlayheadNow() =>
        TimelineContext.Instance.ActiveState is { IsScrubbing: true } state ? state.PlayheadFramePreview : TimelineContext.Instance.ActiveTimeline?.PlayheadPosition ?? 0;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _follow = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _follow.Tick += (_, _) =>
        {
            if (_clip != null && IsEffectivelyVisible && PlayheadNow() != _lastPlayhead)
                Set(_clip, _link);
        };
        _follow.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _follow?.Stop();
        _follow = null;
        base.OnDetachedFromVisualTree(e);
    }

    public void Clear()
    {
        _pending = null;
        if (_clip == null && !_hasData)
            return;
        _clip = null;
        _hasData = false;
        _hasNow = false;
        _hasWindow = false;
        InvalidateVisual();
    }

    public void Set(TlClip clip, EffectRef link)
    {
        EffectInstance? inst = LinkResolver.FindLink(clip, link);
        if (inst == null)
        {
            Clear();
            return;
        }

        int playhead = PlayheadNow();
        _lastPlayhead = playhead;
        EffectScrubSession? scrub = SessionManager.Instance.Current as EffectScrubSession;
        double fps = clip.Track?.Timeline is { } tl ? Math.Max(1.0, tl.FrameRate.ToFps()) : 30.0;
        int local = playhead - clip.Start;

        // The page: it only turns when the playhead leaves it (forward: playhead near the left of the new page, backward: near the right)
        int span = Math.Max(2, Math.Min((int)Math.Round(WindowSeconds * fps), clip.Duration - 1));
        int maxStart = Math.Max(0, clip.Duration - 1 - span);
        if (!_hasWindow || !ReferenceEquals(clip, _clip) || link != _link || span != _winSpan)
        {
            _winStart = Math.Clamp(local - (span / 10), 0, maxStart);
            _winSpan = span;
            _hasWindow = true;
        }
        else if (local > _winStart + _winSpan && local < clip.Duration)
        {
            _winStart = Math.Clamp(local - (span / 10), 0, maxStart);
        }
        else if (local < _winStart && local >= 0)
        {
            _winStart = Math.Clamp(local - (span * 9 / 10), 0, maxStart);
        }

        // What the curve is made from (NOT the playhead: moving it only moves the line)
        int key = HashCode.Combine(clip.Id, link, clip.Effects?.ContentHash ?? 0, LinkResolver.SignatureOf(clip),
            HashCode.Combine(scrub?.Preview, scrub?.Mask, scrub?.ParamKey, scrub?.Effect), HashCode.Combine(_winStart, _winSpan, (int)Bounds.Width));
        bool stale = !ReferenceEquals(_clip, clip) || _link != link || key != _lastKey;
        if (stale)
        {
            long now = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
            if (ReferenceEquals(_clip, clip) && now - _lastBuild < MinMsBetweenRebuilds)
            {
                // keep the rate down, but never lose the last change: rebuild when the interval is over
                _pending = (clip, link);
                if (!_trailingQueued)
                {
                    _trailingQueued = true;
                    DispatcherTimer.RunOnce(() =>
                    {
                        _trailingQueued = false;
                        if (_pending is { } p)
                            Set(p.Clip, p.Link);
                    }, TimeSpan.FromMilliseconds(Math.Max(1, MinMsBetweenRebuilds - (now - _lastBuild))));
                }
            }
            else
            {
                _pending = null;
                _clip = clip;
                _link = link;
                _lastKey = key;
                _lastBuild = now;
                Rebuild(clip, inst, scrub, fps);
            }
        }

        // The live value: one exact Evaluate at the playhead
        _nowFrame = local;
        _hasNow = Sample(clip, inst, local, scrub, out _nowRaw, out _nowOut, out _, out _);
        InvalidateVisual();
        Followed?.Invoke();
    }

    private void ReadTarget(TlClip clip, EffectInstance inst)
    {
        _defMin = double.NegativeInfinity;
        _defMax = double.PositiveInfinity;
        _default = 0.0;
        _hasDefault = false;
        _unit = string.Empty;
        for (int s = 0; s < LinkResolver.MaxTargets; s++)
        {
            int code = LinkResolver.TargetAt(clip.Effects, inst.Ref, s);
            if (code != 0 && LinkResolver.TryFind(clip, code, out LinkParam p))
            {
                _defMin = p.Def.Min;
                _defMax = p.Def.Max;
                _unit = p.Def.Unit ?? string.Empty;
                _default = p.Def.Default.X;
                _hasDefault = true;
                break;
            }
        }
    }

    /// <summary>One sample: the source (0..1, after Delay / Smooth), the target's value the renderer will use, and the two ends of the output range (Output min / max).</summary>
    private bool Sample(TlClip clip, EffectInstance inst, int frame, EffectScrubSession? scrub, out double raw, out double value, out double a, out double b)
    {
        value = 0.0;
        a = 0.0;
        b = 0.0;
        if (!LinkResolver.Evaluate(clip, inst, frame, scrub, out raw, out double shaped))
            return false;
        double outMin = SceneBuilder.ParamCore(clip, inst.Ref, LinkResolver.OutMinKey, frame, scrub).X;
        double outMax = SceneBuilder.ParamCore(clip, inst.Ref, LinkResolver.OutMaxKey, frame, scrub).X;
        double scale = Math.Clamp(SceneBuilder.ParamCore(clip, inst.Ref, LinkResolver.TargetScaleKeys[0], frame, scrub).X, 1.0, 200.0) / 100.0;
        a = Math.Clamp(outMin, _defMin, _defMax);
        b = Math.Clamp(outMax, _defMin, _defMax);
        value = Math.Clamp(outMin + ((outMax - outMin) * shaped * scale), _defMin, _defMax); // the same formula and clamp as LinkResolver
        return true;
    }

    private void Rebuild(TlClip clip, EffectInstance inst, EffectScrubSession? scrub, double fps)
    {
        _hasData = false;
        _fps = fps;
        _dataStart = _winStart;
        _dataSpan = _winSpan;
        _clipStart = clip.Start;
        ReadTarget(clip, inst);

        // about one sample per 1.5 px, never more than one per frame (more would only repeat a frame)
        double plotW = Math.Max(60.0, Bounds.Width - GutterLeftGuess - PadRight);
        _n = Math.Clamp(Math.Min(_dataSpan, (int)(plotW / 1.5)), 2, MaxSamples);

        double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
        for (int i = 0; i <= _n; i++)
        {
            int frame = _dataStart + (int)Math.Round((double)_dataSpan * i / _n);
            if (Sample(clip, inst, frame, scrub, out double raw, out double value, out double a, out double b))
            {
                _raw[i] = raw;
                _out[i] = value;
                _refA = a;
                _refB = b;
                lo = Math.Min(lo, Math.Min(value, Math.Min(a, b)));
                hi = Math.Max(hi, Math.Max(value, Math.Max(a, b)));
                _hasData = true;
            }
            else
            {
                _raw[i] = double.NaN;
                _out[i] = double.NaN;
            }
        }
        if (!_hasData)
            return;
        if (hi - lo < 1e-9)
        {
            lo -= 0.5;
            hi += 0.5;
        }
        double pad = (hi - lo) * 0.08;
        _yLo = lo - pad;
        _yHi = hi + pad;
    }

    private static FormattedText Fmt(string text, double size, IBrush brush, bool bold = false) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, bold ? BoldFace : Typeface.Default, size, brush);

    private static string FormatValue(double v)
    {
        double a = Math.Abs(v);
        return v.ToString(a >= 100 ? "0" : a >= 10 ? "0.#" : "0.##", CultureInfo.InvariantCulture);
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 90 || h < 50)
            return;
        context.DrawRectangle(ThemeColors.Neutral[1], new Pen(ThemeColors.Neutral[4], 1), new Rect(0.5, 0.5, w - 1, h - 1), 3, 3);
        if (!_hasData || _dataSpan <= 0)
            return;

        // The marks that get a number (Output min / max and the default) and the left gutter, exactly as wide as the widest number
        var marks = new List<(double V, bool Accent)>();
        if (_hasDefault && _default > _yLo && _default < _yHi)
            marks.Add((_default, false));
        marks.Add((_refA, true));
        if (Math.Abs(_refB - _refA) > 1e-9)
            marks.Add((_refB, true));
        double gutter = 18;
        foreach ((double v, bool accent) in marks)
            gutter = Math.Max(gutter, Fmt(FormatValue(v), 9, ThemeColors.Neutral[9], accent).Width + 8);
        var plot = new Rect(gutter, PadTop, w - gutter - PadRight, h - PadTop - GutterBottom);
        double XOf(double frameRel) => plot.X + (plot.Width * frameRel / _dataSpan);
        double YOut(double v) => plot.Bottom - (plot.Height * Math.Clamp((v - _yLo) / (_yHi - _yLo), 0.0, 1.0));
        double YNorm(double v) => plot.Bottom - (plot.Height * Math.Clamp(v, 0.0, 1.0));

        var gridPen = new Pen(ThemeColors.Neutral[3], 1);
        IBrush dim = ThemeColors.Neutral[9];

        // Time grid and labels (timeline seconds, like the ruler)
        double tStart = (_clipStart + _dataStart) / _fps, tEnd = tStart + (_dataSpan / _fps);
        double step = tEnd - tStart <= 8.0 ? 1.0 : Math.Ceiling((tEnd - tStart) / 6.0);
        for (double t = Math.Ceiling(tStart / step) * step; t <= tEnd + 1e-6; t += step)
        {
            double x = XOf((t * _fps) - _clipStart - _dataStart);
            context.DrawLine(gridPen, new Point(x, plot.Y), new Point(x, plot.Bottom));
            FormattedText label = Fmt(t.ToString("0.#", CultureInfo.InvariantCulture) + "s", 9, dim);
            context.DrawText(label, new Point(Math.Clamp(x - (label.Width / 2), 1, w - label.Width - 1), plot.Bottom + 2));
        }

        // Value grid: three faint lines, and the lines that matter with their numbers: Output min, Output max and the parameter's default (100 % for speed)
        for (int i = 1; i < 4; i++)
        {
            double y = plot.Y + (plot.Height * i / 4.0);
            context.DrawLine(gridPen, new Point(plot.X, y), new Point(plot.Right, y));
        }
        context.DrawRectangle(null, new Pen(ThemeColors.Neutral[4], 1), plot);
        var refPen = new Pen(ThemeColors.Neutral[8], 1, new DashStyle([2, 3], 0));
        double lastLabelY = double.NegativeInfinity;
        foreach ((double v, bool accent) in marks.OrderBy(m => YOut(m.V)))
        {
            double y = YOut(v);
            context.DrawLine(accent ? refPen : gridPen, new Point(plot.X, y), new Point(plot.Right, y));
            if (Math.Abs(y - lastLabelY) < 10)
                continue; // two labels on top of each other: keep the first
            lastLabelY = y;
            FormattedText text = Fmt(FormatValue(v), 9, accent ? ThemeColors.Primary[9] : dim, accent);
            context.DrawText(text, new Point(gutter - 4 - text.Width, Math.Clamp(y - (text.Height / 2), 0, h - text.Height)));
        }

        using (context.PushClip(plot))
        {
            // The source: faint area + dashed line (0..100 % of the plot height)
            using (context.PushOpacity(0.14))
                DrawSeries(context, _raw, YNorm, XOf, plot, ThemeColors.Neutral[11], null, fill: true);
            DrawSeries(context, _raw, YNorm, XOf, plot, null, new Pen(ThemeColors.Neutral[10], 1.2, new DashStyle([4, 3], 0)), fill: false);

            // The result: faint area under it + a smooth, thick line
            using (context.PushOpacity(0.12))
                DrawSeries(context, _out, YOut, XOf, plot, ThemeColors.Primary[9], null, fill: true);
            DrawSeries(context, _out, YOut, XOf, plot, null, new Pen(ThemeColors.Primary[9], 2.2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), fill: false);
        }

        // The playhead: a red line, a dot on the result and on the source, and the live value
        double rel = _nowFrame - _dataStart;
        if (_hasNow && rel >= 0 && rel <= _dataSpan)
        {
            double px = XOf(rel);
            IBrush playhead = ThemeColors.Danger[9];
            context.DrawLine(new Pen(playhead, 1.5), new Point(px, plot.Y), new Point(px, plot.Bottom));
            context.DrawEllipse(ThemeColors.Neutral[11], null, new Point(px, YNorm(_nowRaw)), 2.8, 2.8);
            var dot = new Point(px, YOut(_nowOut));
            context.DrawEllipse(ThemeColors.Neutral[1], new Pen(ThemeColors.Primary[9], 2.2), dot, 4.5, 4.5);

            FormattedText value = Fmt(FormatValue(_nowOut) + _unit, 11, ThemeColors.Neutral[14], bold: true);
            FormattedText source = Fmt("  source " + (_nowRaw * 100.0).ToString("0", CultureInfo.InvariantCulture) + "%", 9, dim);
            double boxW = value.Width + source.Width + 10, boxH = Math.Max(value.Height, source.Height) + 4;
            double bx = px + 8 + boxW > plot.Right ? px - 8 - boxW : px + 8;
            bx = Math.Max(plot.X + 2, bx);
            double by = dot.Y < plot.Y + boxH + 6 ? plot.Bottom - boxH - 3 : plot.Y + 3; // out of the way of the dot
            context.DrawRectangle(ThemeColors.Neutral[2], new Pen(playhead, 1), new Rect(bx, by, boxW, boxH), 3, 3);
            context.DrawText(value, new Point(bx + 5, by + 2));
            context.DrawText(source, new Point(bx + 5 + value.Width, by + 2 + (value.Height - source.Height)));
        }
    }

    /// <summary>A series as smooth curves (one per run of valid samples): a stroke, or (fill) the area under it down to the bottom of the plot.</summary>
    private void DrawSeries(DrawingContext context, double[] values, Func<double, double> yOf, Func<double, double> xOf, Rect plot, IBrush? fillBrush, Pen? pen, bool fill)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            var run = new List<Point>(_n + 1);
            void Flush()
            {
                if (run.Count >= 2)
                {
                    if (fill)
                    {
                        g.BeginFigure(new Point(run[0].X, plot.Bottom), true);
                        g.LineTo(run[0]);
                    }
                    else
                    {
                        g.BeginFigure(run[0], false);
                    }
                    Trace(g, run);
                    if (fill)
                        g.LineTo(new Point(run[^1].X, plot.Bottom));
                    g.EndFigure(fill);
                }
                run.Clear();
            }

            for (int i = 0; i <= _n; i++)
            {
                if (double.IsNaN(values[i]))
                {
                    Flush();
                    continue;
                }
                run.Add(new Point(xOf((double)_dataSpan * i / _n), yOf(values[i])));
            }
            Flush();
        }
        context.DrawGeometry(fill ? fillBrush : null, fill ? null : pen, geometry);
    }

    /// <summary>
    /// Catmull-Rom through the samples as cubic Béziers. The control points are kept between the two end points in Y, so the line is smooth but never overshoots: a beat that peaks at 200 is drawn at 200, not above it.
    /// </summary>
    private static void Trace(StreamGeometryContext g, List<Point> p)
    {
        for (int i = 0; i < p.Count - 1; i++)
        {
            Point p0 = p[Math.Max(0, i - 1)], p1 = p[i], p2 = p[i + 1], p3 = p[Math.Min(p.Count - 1, i + 2)];
            double lo = Math.Min(p1.Y, p2.Y), hi = Math.Max(p1.Y, p2.Y);
            var c1 = new Point(p1.X + ((p2.X - p0.X) / 6.0), Math.Clamp(p1.Y + ((p2.Y - p0.Y) / 6.0), lo, hi));
            var c2 = new Point(p2.X - ((p3.X - p1.X) / 6.0), Math.Clamp(p2.Y - ((p3.Y - p1.Y) / 6.0), lo, hi));
            g.CubicBezierTo(c1, c2, p2);
        }
    }
}
