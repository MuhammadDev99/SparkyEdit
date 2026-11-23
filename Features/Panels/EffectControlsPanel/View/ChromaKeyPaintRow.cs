namespace SparkyEdit.EffectControlsPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.EffectsPanel;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The painted mode of the Chroma Key effect: [Paint Background] [Paint Subject] [Clear]. A brush stays on until its button is clicked again; each stroke on the viewer adds its pixels, and the key
/// learns from everything painted so far (<see cref="PaintedKeyTrainer"/>): Key Color, Similarity, Smoothness and the two hidden ranges are written as ONE undo step per stroke.
/// Ctrl held while painting paints the other kind. Ctrl + wheel changes the brush size. The painted pixels are kept per clip while the app runs (the learned numbers are saved with the project).
/// </summary>
internal sealed class ChromaKeyPaintRow : StackPanel
{
    private const int MaxKept = 120000; // pixels the learning uses per kind (the newest ones)

    /// <summary>The painted pixels of one clip, as an append-only history that follows undo / redo: every stroke (and Clear) adds a Snapshot holding the numbers it wrote and which part of the pixel lists the learning used.</summary>
    private sealed class PaintStore
    {
        public readonly List<(byte R, byte G, byte B)> Background = [];
        public readonly List<(byte R, byte G, byte B)> Subject = [];
        public readonly List<Snapshot> Snaps = [new Snapshot(0, 0, 0, 0, 0, 0)]; // [0] = nothing painted yet
    }

    private readonly record struct Snapshot(double Luma, double Chroma, int BgFrom, int BgTo, int FgFrom, int FgTo);

    private static readonly Dictionary<int, PaintStore> Painted = [];
    private static ChromaKeyPaintRow? _owner; // the row whose brush is on in the viewer

    private readonly EffectRef _fx;
    private readonly IParamEditor _editor;
    private readonly Button _bg;
    private readonly Button _fg;
    private readonly TextBlock _status;
    private int _mode; // 0 = off, 1 = background brush, 2 = subject brush
    private readonly Action _historyChanged;

    public ChromaKeyPaintRow(EffectRef fx, IParamEditor editor)
    {
        _fx = fx;
        _editor = editor;
        Spacing = 4;
        Margin = new Thickness(0, 2, 0, 6);

        _bg = MakeButton("Paint Background", "Click, then draw over the screen (the colours to remove). Draw over all the different shades of it: shadows, folds, the corners.");
        _fg = MakeButton("Paint Subject", "Click, then draw over what must stay (skin, hair, clothes, anything close to the screen's colour). Hold Ctrl while drawing to paint the other kind.");
        var clear = MakeButton("Clear", "Forget everything painted and go back to the plain Key Color key.");
        _bg.Click += (_, _) => Toggle(1);
        _fg.Click += (_, _) => Toggle(2);
        clear.Click += (_, _) => Clear();

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,Auto"), Margin = new Thickness(22, 0, 0, 0) };
        Grid.SetColumn(_bg, 0);
        Grid.SetColumn(_fg, 1);
        Grid.SetColumn(clear, 2);
        _bg.Margin = new Thickness(0, 0, 4, 0);
        _fg.Margin = new Thickness(0, 0, 4, 0);
        grid.Children.Add(_bg);
        grid.Children.Add(_fg);
        grid.Children.Add(clear);
        Children.Add(grid);

        _status = new TextBlock { FontSize = 11, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(22, 0, 0, 0), IsVisible = false };
        Children.Add(_status);

        _historyChanged = OnHistoryChanged;
        AttachedToVisualTree += (_, _) => TimelineEditor.History.Changed += _historyChanged;
        DetachedFromVisualTree += (_, _) =>
        {
            TimelineEditor.History.Changed -= _historyChanged;
            if (ReferenceEquals(_owner, this))
                CameraViewerWindow.CancelKeyBrush(); // the effect list was rebuilt: the viewer must not keep a brush for a row that is gone
        };
    }

    private static Button MakeButton(string text, string tip)
    {
        var button = new Button { Content = text, FontSize = 11, Foreground = ThemeColors.Neutral[14], HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(6, 3) };
        ToolTip.SetTip(button, tip);
        return button;
    }

    private void Refresh()
    {
        _bg.Background = _mode == 1 ? new SolidColorBrush(Color.FromRgb(150, 48, 48)) : null;
        _fg.Background = _mode == 2 ? new SolidColorBrush(Color.FromRgb(40, 130, 70)) : null;
        _bg.Content = _mode == 1 ? "Painting background..." : "Paint Background";
        _fg.Content = _mode == 2 ? "Painting subject..." : "Paint Subject";
    }

    private void Say(string text)
    {
        _status.Text = text;
        _status.IsVisible = text.Length > 0;
    }

    private void Toggle(int mode)
    {
        if (_mode == mode)
        {
            CameraViewerWindow.CancelKeyBrush(); // its ended callback resets the buttons
            return;
        }

        bool subject = mode == 2;
        if (CameraViewerWindow.BeginKeyBrush(subject, OnStroke, OnEnded))
        {
            if (_owner != null && !ReferenceEquals(_owner, this))
                _owner.SetOff(); // another effect's brush was replaced by this one
            _owner = this;
            _mode = mode;
            CameraViewerWindow.SetKeyBrushKind(subject);
            Say(subject ? "Draw over what must stay. Ctrl = paint the background instead." : "Draw over the screen. Ctrl = paint the subject instead.");
        }
        else
        {
            Say("The viewer is not ready (nothing is loaded at the playhead).");
        }
        Refresh();
    }

    private void SetOff()
    {
        _mode = 0;
        Refresh();
    }

    private void OnEnded()
    {
        if (ReferenceEquals(_owner, this))
            _owner = null;
        SetOff();
    }

    private static PaintStore StoreFor()
    {
        var selected = TimelineEditor.Clips.GetSelected();
        int clipId = selected.Count > 0 ? selected[0].Id : -1;
        if (!Painted.TryGetValue(clipId, out PaintStore? store))
        {
            store = new PaintStore();
            Painted[clipId] = store;
        }
        return store;
    }

    /// <summary>The learned ranges the effect holds right now (what undo / redo left), or null when no clip is selected.</summary>
    private (double Luma, double Chroma)? CurrentRanges()
    {
        var selected = TimelineEditor.Clips.GetSelected();
        if (selected.Count == 0)
            return null;
        Clip clip = selected[0];
        return (ClipEffects.Get(clip.Effects, _fx, "paintluma", 0).X, ClipEffects.Get(clip.Effects, _fx, "paintchroma", 0).X);
    }

    private static bool Same((double Luma, double Chroma) now, Snapshot snap) => Math.Abs(now.Luma - snap.Luma) < 6e-5 && Math.Abs(now.Chroma - snap.Chroma) < 6e-5;

    /// <summary>Index of the snapshot that matches what the effect holds now (the newest one that does; 0 when none does, e.g. after a reset).</summary>
    private int MatchingSnapshot(PaintStore store)
    {
        if (CurrentRanges() is not { } now)
            return store.Snaps.Count - 1;
        for (int i = store.Snaps.Count - 1; i > 0; i--)
        {
            if (Same(now, store.Snaps[i]))
                return i;
        }
        return 0;
    }

    /// <summary>Undo / redo (or any other change) happened: strokes drawn on the viewer that the effect no longer holds go away.</summary>
    private void OnHistoryChanged()
    {
        if (_mode == 0 && CameraViewerWindow.KeyBrushHasStrokes == false)
            return;
        PaintStore store = StoreFor();
        if (MatchingSnapshot(store) != store.Snaps.Count - 1)
            CameraViewerWindow.ClearKeyBrushStrokes();
    }

    /// <summary>One stroke is finished: keep its pixels, learn from everything painted so far, write the numbers.</summary>
    private void OnStroke(bool subject, List<(byte R, byte G, byte B)> samples)
    {
        PaintStore store = StoreFor();

        // Undo / redo moved the effect back: drop what was painted after that point (a new stroke ends the redo anyway) and go on from there
        int at = MatchingSnapshot(store);
        if (at != store.Snaps.Count - 1)
        {
            Snapshot keep = store.Snaps[at];
            store.Snaps.RemoveRange(at + 1, store.Snaps.Count - at - 1);
            if (store.Background.Count > keep.BgTo)
                store.Background.RemoveRange(keep.BgTo, store.Background.Count - keep.BgTo);
            if (store.Subject.Count > keep.FgTo)
                store.Subject.RemoveRange(keep.FgTo, store.Subject.Count - keep.FgTo);
        }
        Snapshot last = store.Snaps[^1];
        int bgFrom = last.BgFrom, fgFrom = last.FgFrom;

        if (subject)
            store.Subject.AddRange(samples);
        else
            store.Background.AddRange(samples);
        if (store.Background.Count - bgFrom > MaxKept)
            bgFrom = store.Background.Count - MaxKept; // the oldest pixels fall out of the window
        if (store.Subject.Count - fgFrom > MaxKept)
            fgFrom = store.Subject.Count - MaxKept;

        var bgWindow = store.Background.GetRange(bgFrom, store.Background.Count - bgFrom);
        var fgWindow = store.Subject.GetRange(fgFrom, store.Subject.Count - fgFrom);
        PaintedKeyModel? model = PaintedKeyTrainer.Train(bgWindow, fgWindow);
        if (model is not { } m)
        {
            store.Snaps.Add(last with { BgFrom = bgFrom, BgTo = store.Background.Count, FgFrom = fgFrom, FgTo = store.Subject.Count });
            Say(bgWindow.Count == 0 ? "Now paint the background (Paint Background, or hold Ctrl)." : "Paint a bit more of the background: there is not enough of it yet.");
            return;
        }

        // The snapshot goes in BEFORE the values are written: writing them raises the history event, which compares the effect with the newest snapshot
        store.Snaps.Add(new Snapshot(m.LumaRange, m.ChromaRange, bgFrom, store.Background.Count, fgFrom, store.Subject.Count));

        const Components rgb = Components.X | Components.Y | Components.Z;
        _editor.CommitMany(_fx,
        [
            ("keycolor", new ParamValue(ColorField.ToLinear(m.KeyR * 255.0), ColorField.ToLinear(m.KeyG * 255.0), ColorField.ToLinear(m.KeyB * 255.0)), rgb),
            ("similarity", new ParamValue(m.Similarity), Components.X),
            ("smoothness", new ParamValue(m.Smoothness), Components.X),
            ("paintluma", new ParamValue(m.LumaRange), Components.X),
            ("paintchroma", new ParamValue(m.ChromaRange), Components.X),
        ], subject ? "Chroma Key: paint subject" : "Chroma Key: paint background");

        string text = $"Learned from {bgWindow.Count:N0} background and {fgWindow.Count:N0} subject pixels.";
        if (fgWindow.Count < PaintedKeyTrainer.MinSubject)
            text += " Paint some of the subject too, so the key knows what to keep.";
        else if (m.SubjectLost > 0.1)
            text += $" About {m.SubjectLost:P0} of the painted subject has the same colour as the background and may get holes: paint the screen's darkest and brightest parts and the subject's edges more closely, or add light to the shot.";
        Say(text);
    }

    private void Clear()
    {
        PaintStore store = StoreFor();
        // Nothing is thrown away (undo of the Clear must bring the painting back): the window of pixels the learning uses starts after everything painted so far
        store.Snaps.Add(new Snapshot(0, 0, store.Background.Count, store.Background.Count, store.Subject.Count, store.Subject.Count));
        CameraViewerWindow.ClearKeyBrushStrokes();
        _editor.CommitMany(_fx,
        [
            ("paintluma", new ParamValue(0), Components.X),
            ("paintchroma", new ParamValue(0), Components.X),
        ], "Chroma Key: clear painting");
        Say("Cleared: the key uses the Key Color again.");
    }
}
