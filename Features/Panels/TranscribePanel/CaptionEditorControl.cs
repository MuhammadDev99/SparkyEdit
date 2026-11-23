namespace SparkyEdit.TranscribePanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Features;
using SparkyEdit.Helpers;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TtsPanel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

/// <summary>
/// The caption editor: the lines of one transcript's SRT as rows (start, end, text, speaker) that can be changed, inserted and deleted.
/// Saving rewrites the SRT file next to the project and remembers the lines in the transcript's metadata, so the preview and the
/// Text clips use the edited captions from then on. Times are seconds from the start of the audio clip (like the SRT).
/// </summary>
internal sealed class CaptionEditorControl : Border
{
    private sealed class CueRow
    {
        public int Speaker = 1;
        public double Start;
        public double End;
        public string Text = string.Empty;
    }

    private readonly TextBlock _title = new() { FontSize = 12, FontWeight = FontWeight.Bold, Foreground = ThemeColors.Neutral[13], TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _info = new() { FontSize = 10, Foreground = ThemeColors.Neutral[9], TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _rows = new() { Spacing = 6 };
    private readonly ActionButton _closeBtn = new(null, "Close", ButtonKind.Ghost, "Close the editor") { Height = 26 };
    private readonly ActionButton _saveBtn = new(RecordIcons.Load, "Save", ButtonKind.Accent, "Write the captions to the .srt file and keep them with the clip");

    private readonly List<CueRow> _cues = [];
    private StoredTranscript? _t;
    private int _baseStartFrame;
    private double _fps = 30.0;
    private double _maxSec = double.MaxValue;
    private bool _dirty;
    private string _savedSignature = string.Empty;
    private bool _multiSpeaker;

    /// <summary>The transcript was saved (the panel refreshes its preview).</summary>
    public event Action<StoredTranscript>? Saved;

    public event Action? Closed;

    public StoredTranscript? Transcript => _t;

    /// <summary>Shows or hides the Close button (hidden while the panel follows the selected audio clip).</summary>
    public bool CanClose
    {
        get => _closeBtn.IsVisible;
        set => _closeBtn.IsVisible = value;
    }

    /// <summary>Saves the captions when they have unsaved changes. False when saving failed.</summary>
    public bool SaveIfDirty() => !_dirty || Save();

    /// <summary>The captions on screen have changes that were not saved.</summary>
    public bool IsDirty => _dirty;

    public CaptionEditorControl()
    {
        IsVisible = false;
        Background = ThemeColors.Neutral[2];
        BorderBrush = ThemeColors.Neutral[5];
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(12);

        ActionButton close = _closeBtn;
        close.Click += () => _ = CloseAsync();

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        head.Children.Add(_title);
        Grid.SetColumn(close, 1);
        head.Children.Add(close);

        var addBtn = new ActionButton(RecordIcons.Plus, "Add caption", ButtonKind.Normal, "Insert a new caption at the playhead (or after the last one)") { Height = 28 };
        addBtn.Click += AddAtPlayhead;
        var reloadBtn = new ActionButton(RecordIcons.Refresh, "Reload from file", ButtonKind.Normal, "Read the .srt file again (after changing it in another program)") { Height = 28 };
        reloadBtn.Click += ReloadFromFile;
        var openBtn = new ActionButton(null, "Open SRT file", ButtonKind.Normal, "Open the .srt in your default text editor") { Height = 28 };
        openBtn.Click += OpenFile;
        var revertBtn = new ActionButton(null, "Back to AI result", ButtonKind.Normal, "Throw the edits away: the captions are made from the transcribed words again") { Height = 28 };
        revertBtn.Click += () => _ = RevertAsync();

        var tools = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (ActionButton b in new[] { addBtn, reloadBtn, openBtn, revertBtn })
        {
            b.Margin = new Thickness(0, 0, 6, 6);
            tools.Children.Add(b);
        }

        _saveBtn.Height = 32;
        _saveBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _saveBtn.Click += () => Save();
        var list = new ScrollViewer
        {
            Content = _rows,
            MaxHeight = 460,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };

        Child = new StackPanel
        {
            Spacing = 8,
            Children = { head, _info, tools, list, _saveBtn, _status },
        };
    }

    // ------------------------------------------------------------------ open / close

    /// <summary>Starts editing a transcript. <paramref name="baseStartFrame"/> is where its audio clip starts on the timeline (for "go to" and "add at playhead").</summary>
    public void Open(StoredTranscript transcript, int baseStartFrame, double fps)
    {
        _t = transcript;
        _baseStartFrame = baseStartFrame;
        _fps = fps > 0 ? fps : 30.0;

        double clipSec = transcript.Fps > 0 && transcript.DurationFrames > 0 ? transcript.DurationFrames / transcript.Fps : transcript.DurationSec;
        _maxSec = clipSec > 0.1 ? clipSec : double.MaxValue;

        _title.Text = "Caption Editor - " + transcript.ClipName;
        string where = transcript.SrtPath ?? transcript.SrtFile;
        if (transcript.Parent != null)
            _info.Text = where + $"\nThis clip's captions are part of the transcript of its audio file: edits here are saved into that file, so every clip cut from the same stretch shows them. Times are relative to the start of the clip (0 - {_maxSec:0.00} s).";
        else if (transcript.IsSource)
            _info.Text = where + "\nThe transcript of the whole audio file. Times count from the start of the file; every clip cut from it reads its captions from here.";
        else
            _info.Text = where + (_maxSec < double.MaxValue ? $"\nCaptions stay inside the clip (0 - {_maxSec:0.00} s). Times are relative to the start of the clip." : string.Empty);

        LoadRows(TranscriptStore.CuesForEditing(transcript));
        MarkClean();
        SetStatus(TranscriptStore.IsEdited(transcript) ? "Edited captions loaded." : "Captions made from the transcribed words.", false);
        IsVisible = true;
    }

    public void Close()
    {
        _t = null;
        _cues.Clear();
        _rows.Children.Clear();
        IsVisible = false;
        Closed?.Invoke();
    }

    private async System.Threading.Tasks.Task CloseAsync()
    {
        if (_dirty && !await SparkyDialogs.ConfirmAsync("Discard changes?", "The captions have changes that were not saved.", "Discard", danger: true))
            return;
        Close();
    }

    // ------------------------------------------------------------------ rows

    private void LoadRows(IEnumerable<TranscriptCue> cues)
    {
        _cues.Clear();
        foreach (TranscriptCue c in cues.OrderBy(c => c.StartSec).ThenBy(c => c.Speaker))
            _cues.Add(new CueRow { Speaker = c.Speaker, Start = c.StartSec, End = c.EndSec, Text = c.Text });

        _multiSpeaker = _cues.Any(c => c.Speaker != 1) || (_t?.Speakers.Count ?? 0) > 1;
        RebuildRows();
    }

    private void RebuildRows(CueRow? focusRow = null)
    {
        _rows.Children.Clear();
        TextBox? toFocus = null;

        if (_cues.Count == 0)
        {
            _rows.Children.Add(new TextBlock { Text = "No captions yet. Use \"Add caption\".", FontSize = 11, Foreground = ThemeColors.Neutral[9] });
            return;
        }

        for (int i = 0; i < _cues.Count; i++)
        {
            Control row = MakeRow(_cues[i], i, out TextBox textBox);
            _rows.Children.Add(row);
            if (ReferenceEquals(_cues[i], focusRow))
                toFocus = textBox;
        }

        toFocus?.Focus();
    }

    private Control MakeRow(CueRow cue, int index, out TextBox textBox)
    {
        var startBox = TimeBox(cue.Start, v => cue.Start = v, isStart: true, cue);
        var endBox = TimeBox(cue.End, v => cue.End = v, isStart: false, cue);

        var go = new ActionButton(RecordIcons.Play, null, ButtonKind.Ghost, "Move the playhead here") { Height = 26, MinWidth = 26 };
        go.Click += () => TimelineEditor.Timeline.SetPlayhead(Math.Max(0, _baseStartFrame + (int)Math.Round(cue.Start * _fps)));
        var insert = new ActionButton(RecordIcons.Plus, null, ButtonKind.Ghost, "Insert a caption after this one") { Height = 26, MinWidth = 26 };
        insert.Click += () => InsertAfter(cue);
        var delete = new ActionButton(RecordIcons.Trash, null, ButtonKind.Ghost, "Delete this caption") { Height = 26, MinWidth = 26 };
        delete.Click += () =>
        {
            _cues.Remove(cue);
            RefreshDirty();
            RebuildRows();
        };

        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        top.Children.Add(new TextBlock { Text = (index + 1).ToString(CultureInfo.InvariantCulture), FontSize = 10, Width = 22, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[9] });
        top.Children.Add(startBox);
        top.Children.Add(new TextBlock { Text = "→", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[9] });
        top.Children.Add(endBox);

        if (_multiSpeaker)
        {
            var speaker = new ActionButton(null, "S" + cue.Speaker.ToString(CultureInfo.InvariantCulture), ButtonKind.Normal, "Which speaker says this (click to switch)") { Height = 26, MinWidth = 34, Padding = new Thickness(6, 0) };
            speaker.Click += () =>
            {
                cue.Speaker = cue.Speaker == 1 ? 2 : 1;
                speaker.Text = "S" + cue.Speaker.ToString(CultureInfo.InvariantCulture);
                RefreshDirty();
            };
            top.Children.Add(speaker);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(go);
        buttons.Children.Add(insert);
        buttons.Children.Add(delete);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(top);
        Grid.SetColumn(buttons, 1);
        header.Children.Add(buttons);

        var text = RecordStyle.Text(new TextBox
        {
            Text = cue.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 32,
            PlaceholderText = "Caption text",
        });
        text.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty)
                return;
            string now = text.Text ?? string.Empty;
            if (now == cue.Text)
                return;
            cue.Text = now;
            RefreshDirty();
        };
        textBox = text;

        return new Border
        {
            Background = ThemeColors.Neutral[3],
            BorderBrush = ThemeColors.Neutral[5],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 6),
            Child = new StackPanel { Spacing = 5, Children = { header, text } },
        };
    }

    /// <summary>A box with a time ("00:00:01,250"). The value counts while typing; when the box is left it is tidied (clamped to the clip, end after start).</summary>
    private TextBox TimeBox(double value, Action<double> set, bool isStart, CueRow cue)
    {
        var box = RecordStyle.Text(new TextBox { Text = TranscriptStore.FormatTime(value) });
        box.Width = 120; // RecordStyle.Text sets the padding and height, so the compact look is set after it
        box.MinHeight = 26;
        box.Padding = new Thickness(6, 2);
        box.FontSize = 11;

        box.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty || !box.IsFocused)
                return;
            if (TranscriptStore.TryParseTime(box.Text, out double v))
            {
                set(v);
                RefreshDirty();
            }
        };

        void Commit()
        {
            if (TranscriptStore.TryParseTime(box.Text, out double v))
            {
                v = Math.Clamp(v, 0.0, _maxSec);
                set(v);
                Normalize(cue, isStart);
            }
            box.Text = TranscriptStore.FormatTime(isStart ? cue.Start : cue.End);
        }

        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Commit();
                e.Handled = true;
            }
        };
        return box;
    }

    /// <summary>Keeps one caption valid: inside the clip, and with an end after its start.</summary>
    private void Normalize(CueRow cue, bool startWasEdited)
    {
        cue.Start = Math.Clamp(cue.Start, 0.0, _maxSec);
        cue.End = Math.Clamp(cue.End, 0.0, _maxSec);
        if (cue.End <= cue.Start)
        {
            if (startWasEdited)
                cue.End = Math.Min(_maxSec, cue.Start + 1.0);
            else
                cue.Start = Math.Max(0.0, cue.End - 1.0);
        }
    }

    // ------------------------------------------------------------------ insert

    private void AddAtPlayhead()
    {
        double sec = (TimelineEditor.Timeline.GetActive().PlayheadPosition - _baseStartFrame) / _fps;
        if (sec < 0.0 || sec >= _maxSec - 0.1)
            sec = _cues.Count > 0 ? _cues.Max(c => c.End) : 0.0; // the playhead is outside the clip: after the last caption instead
        InsertAt(sec, speaker: 1);
    }

    private void InsertAfter(CueRow cue) => InsertAt(cue.End, cue.Speaker);

    private void InsertAt(double startSec, int speaker)
    {
        double limit = _maxSec;
        double start = Math.Clamp(startSec, 0.0, Math.Max(0.0, limit - 0.2));
        double end = Math.Min(limit, start + 2.0);
        if (end <= start)
            end = start + 0.2;

        var cue = new CueRow { Speaker = speaker, Start = start, End = end, Text = string.Empty };
        int at = _cues.FindIndex(c => c.Start > start);
        _cues.Insert(at < 0 ? _cues.Count : at, cue);
        RefreshDirty();
        RebuildRows(cue);
    }

    // ------------------------------------------------------------------ save / reload / revert

    /// <summary>Writes the SRT + the metadata. False when nothing could be saved.</summary>
    private bool Save()
    {
        if (_t == null)
            return false;

        var result = new List<TranscriptCue>();
        int dropped = 0;
        foreach (CueRow c in _cues.OrderBy(c => c.Start).ThenBy(c => c.Speaker))
        {
            string text = c.Text.Trim();
            if (text.Length == 0)
            {
                dropped++;
                continue;
            }

            double start = Math.Clamp(c.Start, 0.0, _maxSec);
            double end = Math.Clamp(c.End, 0.0, _maxSec);
            if (end <= start)
                end = Math.Min(_maxSec, start + 0.2);
            if (end <= start)
                start = Math.Max(0.0, end - 0.2);
            result.Add(new TranscriptCue(c.Speaker, start, end, text));
        }

        try
        {
            TranscriptStore.SaveEdited(_t, result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("Could not save the SRT: " + ex.Message, true);
            return false;
        }

        LoadRows(result);
        MarkClean();
        SetStatus($"Saved {result.Count} caption{(result.Count == 1 ? string.Empty : "s")} to {Path.GetFileName(_t.SrtPath)}."
            + (dropped > 0 ? $" {dropped} empty one{(dropped == 1 ? " was" : "s were")} left out." : string.Empty), false, success: true);
        Saved?.Invoke(_t);
        return true;
    }

    private void ReloadFromFile()
    {
        if (_t == null)
            return;
        List<TranscriptCue>? fromFile = TranscriptStore.ReadSrtFile(_t);
        if (fromFile == null || fromFile.Count == 0)
        {
            SetStatus("The SRT file could not be read (missing or empty).", true);
            return;
        }

        LoadRows(fromFile);
        RefreshDirty();
        SetStatus($"Read {fromFile.Count} captions from the file. Save to keep them with the clip.", false);
    }

    private void OpenFile()
    {
        string? path = _t?.SrtPath;
        if (path == null || !File.Exists(path))
        {
            SetStatus("The SRT file does not exist yet. Save first.", true);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("Could not open the file: " + ex.Message, true);
        }
    }

    private async System.Threading.Tasks.Task RevertAsync()
    {
        if (_t == null)
            return;
        if (!await SparkyDialogs.ConfirmAsync("Back to the AI result?", "Your edits are dropped and the SRT is written again from the transcribed words.", "Revert", danger: true))
            return;

        try
        {
            TranscriptStore.RevertEdits(_t);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("Could not write the SRT: " + ex.Message, true);
            return;
        }

        LoadRows(TranscriptStore.CuesForEditing(_t));
        MarkClean();
        SetStatus("Captions are made from the transcribed words again.", false, success: true);
        Saved?.Invoke(_t);
    }

    // ------------------------------------------------------------------ status

    /// <summary>What the captions on screen amount to once saved: empty rows are left out by Save, so they do not count.</summary>
    private string Signature() => string.Join("\n", _cues
        .Where(c => c.Text.Trim().Length > 0)
        .OrderBy(c => c.Start).ThenBy(c => c.Speaker)
        .Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Speaker}|{Math.Round(c.Start * 1000)}|{Math.Round(c.End * 1000)}|{c.Text.Trim()}")));

    /// <summary>The captions on screen are what is saved now.</summary>
    private void MarkClean()
    {
        _savedSignature = Signature();
        ApplyDirty(false);
    }

    /// <summary>Something was edited: unsaved only if the captions differ from the saved ones (an edit that was undone counts as saved).</summary>
    private void RefreshDirty() => ApplyDirty(Signature() != _savedSignature);

    private void ApplyDirty(bool dirty)
    {
        _dirty = dirty;
        _saveBtn.IsEnabled = dirty; // grayed while the captions on screen are the saved ones
    }

    private void SetStatus(string text, bool error, bool success = false)
    {
        _status.Foreground = error ? ThemeColors.Danger[8] : success ? ThemeColors.Success[8] : ThemeColors.Neutral[10];
        _status.Text = text;
    }
}
