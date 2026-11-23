namespace SparkyEdit.ViewerPanel;

using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// The Chroma Key BRUSHES (Paint Background / Paint Subject in the effect's section): while one is on, dragging on the picture paints a stroke, and the pixels under it are read from the frame drawn
/// WITHOUT the Effects panel's shader effects (the same picture the eyedropper reads) and handed over when the mouse is let go: one call per stroke, so the key can learn after every stroke.
/// The brush stays on until it is switched off (or replaced by the eyedropper). Ctrl held at the press paints the OTHER kind for that stroke. Ctrl + wheel changes the brush size.
/// The strokes are drawn on the viewer (red = background, green = subject) for the frame they were painted on; the box, handles and hover highlight are hidden meanwhile, like for the eyedropper.
/// </summary>
public sealed partial class CameraViewerWindow
{
    private const int KeyBrushMaxSamples = 60000; // per stroke: a huge brush dragged over the whole picture still stays small

    private sealed class KeyBrushStroke(bool subject, int frame, float radiusFrac)
    {
        public readonly bool Subject = subject;
        public readonly int Frame = frame;
        public readonly float RadiusFrac = radiusFrac; // brush radius as a fraction of the picture width (follows the viewer's zoom)
        public readonly List<Vector2> Points = []; // 0..1 in the picture
    }

    private Action<bool, List<(byte R, byte G, byte B)>>? _kbStroke;
    private Action? _kbEnded;
    private bool _kbSubject;                 // what the brush paints when Ctrl is not held
    private bool _kbDown;
    private KeyBrushStroke? _kbCurrent;
    private List<(byte R, byte G, byte B)>? _kbSamples;
    private HashSet<int>? _kbSeen;
    private Vector2 _kbLast;                 // last stamped canvas pixel
    private float _kbRadiusWinPx = 14f;      // brush radius in window pixels (before the scale of the screen)
    private readonly List<KeyBrushStroke> _kbStrokes = [];

    private bool KeyBrushActive => _kbStroke != null;

    /// <summary>True while strokes are drawn on the viewer.</summary>
    public static bool KeyBrushHasStrokes => Current?._kbStrokes.Count > 0;

    /// <summary>Switches a Chroma Key brush on (<paramref name="subject"/>: false paints the background, true the subject). <paramref name="stroke"/> gets the pixels of each finished stroke (sRGB 0..255);
    /// <paramref name="ended"/> is called once when the brush is over. Calling it again while a brush is on only changes the kind. False when the viewer cannot draw.</summary>
    public static bool BeginKeyBrush(bool subject, Action<bool, List<(byte R, byte G, byte B)>> stroke, Action ended)
    {
        ArgumentNullException.ThrowIfNull(stroke);
        ArgumentNullException.ThrowIfNull(ended);
        return Current?.StartKeyBrush(subject, stroke, ended) ?? false;
    }

    /// <summary>Changes what a brush that is already on paints.</summary>
    public static void SetKeyBrushKind(bool subject)
    {
        if (Current is { KeyBrushActive: true } viewer)
            viewer._kbSubject = subject;
    }

    /// <summary>Switches the brush off (calls its <c>ended</c> callback when it was on).</summary>
    public static void CancelKeyBrush() => Current?.StopKeyBrush();

    /// <summary>Takes the strokes off the picture (the effect's Clear button).</summary>
    public static void ClearKeyBrushStrokes()
    {
        if (Current is not { } viewer)
            return;
        viewer._kbStrokes.Clear();
        viewer.RefreshOverlayForEyedropper();
    }

    private bool StartKeyBrush(bool subject, Action<bool, List<(byte R, byte G, byte B)>> stroke, Action ended)
    {
        if (_surface is not { State: SurfaceState.Ready } surface || _scene == null)
            return false;
        if (KeyBrushActive)
        {
            _kbSubject = subject;
            return true;
        }
        StopEyedropper(); // one picking tool at a time
        if (!CaptureEyedropperFrame())
            return false;
        _kbStroke = stroke;
        _kbEnded = ended;
        _kbSubject = subject;
        _kbDown = false;
        surface.CursorShape = ViewerCursor.Cross;
        RefreshOverlayForEyedropper();
        return true;
    }

    private void StopKeyBrush()
    {
        Action? ended = _kbEnded;
        bool wasOn = KeyBrushActive;
        _kbStroke = null;
        _kbEnded = null;
        _kbDown = false;
        _kbCurrent = null;
        _kbSamples = null;
        _kbSeen = null;
        _kbStrokes.Clear();
        if (!wasOn)
            return;
        if (_eyeSample == null)
        {
            _eyeBgra = null;
            _eyeFrame = int.MinValue;
        }
        if (_surface != null)
            _surface.CursorShape = ViewerCursor.Arrow;
        RefreshOverlayForEyedropper();
        ended?.Invoke();
    }

    /// <summary>Window pixel -> 0..1 in the picture (the same letterbox, zoom and pan as the eyedropper). False outside the picture.</summary>
    private bool TryKeyBrushPoint(SurfacePointer pointer, out double fx, out double fy)
    {
        fx = fy = 0.0;
        if (_eyeBgra == null || _surface == null)
            return false;
        (int winW, int winH) = _surface.PixelSize;
        if (winW <= 0 || winH <= 0)
            return false;
        (double left, double top, double width, double height) = ViewerGizmo.Letterbox(winW, winH, _eyeW, _eyeH);
        if (width < 1.0 || height < 1.0)
            return false;
        fx = (pointer.X - left) / width;
        fy = (pointer.Y - top) / height;
        return fx >= 0.0 && fx < 1.0 && fy >= 0.0 && fy < 1.0;
    }

    /// <summary>Brush radius as a fraction of the picture width, at the picture's current size on screen.</summary>
    private float KeyBrushRadiusFrac()
    {
        if (_surface == null)
            return 0.02f;
        (int winW, int winH) = _surface.PixelSize;
        var (_, _, width, _) = ViewerGizmo.Letterbox(Math.Max(winW, 1), Math.Max(winH, 1), Math.Max(_eyeW, 1), Math.Max(_eyeH, 1));
        float scale = _surface.PixelScale > 0f ? _surface.PixelScale : 1f;
        return width < 1.0 ? 0.02f : (float)(_kbRadiusWinPx * scale / width);
    }

    private bool KeyBrushPress(SurfacePointer pointer)
    {
        if (CurrentEyedropperFrame() != _eyeFrame && !CaptureEyedropperFrame()) // the playhead moved: read the new frame
        {
            StopKeyBrush();
            return false;
        }
        if (!TryKeyBrushPoint(pointer, out double fx, out double fy))
            return false; // pressed outside the picture: nothing painted
        bool subject = _kbSubject != pointer.Ctrl;
        _kbDown = true;
        _kbCurrent = new KeyBrushStroke(subject, _eyeFrame, KeyBrushRadiusFrac());
        _kbSamples = [];
        _kbSeen = [];
        _kbLast = new Vector2(float.NaN, float.NaN);
        KeyBrushAdd(fx, fy);
        return true;
    }

    private void KeyBrushMove(SurfacePointer pointer)
    {
        if (_surface != null)
            _surface.CursorShape = ViewerCursor.Cross;
        if (_kbDown && TryKeyBrushPoint(pointer, out double fx, out double fy))
            KeyBrushAdd(fx, fy);
    }

    private void KeyBrushRelease(SurfacePointer pointer)
    {
        if (!_kbDown)
            return;
        _kbDown = false;
        if (TryKeyBrushPoint(pointer, out double fx, out double fy))
            KeyBrushAdd(fx, fy);
        KeyBrushStroke? stroke = _kbCurrent;
        List<(byte R, byte G, byte B)>? samples = _kbSamples;
        _kbCurrent = null;
        _kbSamples = null;
        _kbSeen = null;
        if (stroke == null || samples == null || samples.Count == 0)
            return;
        _kbStrokes.Add(stroke);
        if (_kbStrokes.Count > 150)
            _kbStrokes.RemoveRange(0, _kbStrokes.Count - 150); // the overlay has a quad budget
        _kbStroke?.Invoke(stroke.Subject, samples);
    }

    /// <summary>Adds a point to the stroke: the pixels of a disc around it (and around the points in between, so a fast drag leaves no gaps) join the samples.</summary>
    private void KeyBrushAdd(double fx, double fy)
    {
        if (_kbCurrent == null || _eyeBgra == null)
            return;
        _kbCurrent.Points.Add(new Vector2((float)fx, (float)fy));

        double radius = Math.Max(1.0, _kbCurrent.RadiusFrac * _eyeW); // canvas pixels
        double cx = fx * _eyeW, cy = fy * _eyeH;
        if (float.IsNaN(_kbLast.X))
        {
            KeyBrushStamp(cx, cy, radius);
        }
        else
        {
            double dx = cx - _kbLast.X, dy = cy - _kbLast.Y;
            double len = Math.Sqrt((dx * dx) + (dy * dy));
            int steps = (int)Math.Ceiling(len / Math.Max(1.0, radius * 0.5));
            for (int i = 1; i <= steps; i++)
                KeyBrushStamp(_kbLast.X + (dx * i / steps), _kbLast.Y + (dy * i / steps), radius);
        }
        _kbLast = new Vector2((float)cx, (float)cy);
    }

    private void KeyBrushStamp(double cx, double cy, double radius)
    {
        if (_eyeBgra == null || _kbSamples == null || _kbSeen == null)
            return;
        int y0 = Math.Max(0, (int)Math.Floor(cy - radius)), y1 = Math.Min(_eyeH - 1, (int)Math.Ceiling(cy + radius));
        int x0 = Math.Max(0, (int)Math.Floor(cx - radius)), x1 = Math.Min(_eyeW - 1, (int)Math.Ceiling(cx + radius));
        double r2 = radius * radius;
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                double ddx = x + 0.5 - cx, ddy = y + 0.5 - cy;
                if ((ddx * ddx) + (ddy * ddy) > r2 || _kbSamples.Count >= KeyBrushMaxSamples)
                    continue;
                if (!_kbSeen.Add((y * _eyeW) + x))
                    continue; // already read by this stroke
                int i = ((y * _eyeW) + x) * 4;
                _kbSamples.Add((_eyeBgra[i + 2], _eyeBgra[i + 1], _eyeBgra[i]));
            }
        }
    }

    /// <summary>Ctrl + wheel while a brush is on: bigger / smaller. True when the wheel was used for that.</summary>
    private bool TryKeyBrushWheel(float notches, SurfacePointer pointer)
    {
        if (!KeyBrushActive || !pointer.Ctrl || notches == 0f)
            return false;
        float next = _kbRadiusWinPx * MathF.Pow(1.12f, notches);
        if (MathF.Abs(next - _kbRadiusWinPx) < 1f)
            next = _kbRadiusWinPx + (notches > 0f ? 1f : -1f);
        _kbRadiusWinPx = Math.Clamp(next, 2f, 200f);
        _overlayFingerprint = 0;
        return true;
    }

    /// <summary>Hash of what the brush overlay shows (for the viewer's change check).</summary>
    private int KeyBrushFingerprint(int frame)
    {
        HashCode h = new();
        h.Add(_kbSubject);
        h.Add((int)MathF.Round(_kbRadiusWinPx));
        h.Add(_kbDown ? _kbCurrent?.Points.Count ?? 0 : 0);
        h.Add(_kbCurrent?.Subject ?? false);
        h.Add(frame);
        int shown = 0;
        foreach (KeyBrushStroke s in _kbStrokes)
        {
            if (s.Frame == frame)
                shown += s.Points.Count + 1;
        }
        h.Add(shown);
        h.Add(HoverKeyBrushSubject());
        if (_surface != null)
        {
            (int winW, int winH) = _surface.PixelSize;
            var (left, top, width, _) = ViewerGizmo.Letterbox(Math.Max(winW, 1), Math.Max(winH, 1), Math.Max(_eyeW, 1), Math.Max(_eyeH, 1));
            h.Add((int)Math.Round(left));
            h.Add((int)Math.Round(top));
            h.Add((int)Math.Round(width));
        }
        return h.ToHashCode();
    }

    private bool HoverKeyBrushSubject() => _kbSubject != CtrlHeld();

    /// <summary>Puts the brush strokes of this frame and the brush circle into the overlay.</summary>
    private void AppendKeyBrushOverlay(List<OverlayQuad> into, float scale)
    {
        if (_surface == null)
            return;
        (int winW, int winH) = _surface.PixelSize;
        if (winW <= 0 || winH <= 0 || _eyeW <= 0 || _eyeH <= 0)
            return;
        (double left, double top, double width, double height) = ViewerGizmo.Letterbox(winW, winH, _eyeW, _eyeH);
        int frame = CurrentEyedropperFrame(); // strokes show on the frame they were painted on

        var drawn = new List<(Vector2[] Points, float Thickness, bool Subject)>(_kbStrokes.Count + 1);
        void Collect(KeyBrushStroke stroke)
        {
            if (stroke.Frame != frame || stroke.Points.Count == 0)
                return;
            var pts = new Vector2[stroke.Points.Count];
            for (int i = 0; i < pts.Length; i++)
                pts[i] = new Vector2((float)(left + (stroke.Points[i].X * width)), (float)(top + (stroke.Points[i].Y * height)));
            drawn.Add((pts, (float)(stroke.RadiusFrac * width * 2.0), stroke.Subject));
        }
        foreach (KeyBrushStroke done in _kbStrokes)
            Collect(done);
        if (_kbCurrent != null)
            Collect(_kbCurrent);

        Vector2? cursor = _pointer is { } p ? new Vector2(p.X, p.Y) : null;
        bool cursorSubject = _kbDown && _kbCurrent != null ? _kbCurrent.Subject : HoverKeyBrushSubject();
        MaskTool.AppendKeyBrushOverlay(into, drawn, cursor, _kbRadiusWinPx * scale, cursorSubject, scale);
    }
}
