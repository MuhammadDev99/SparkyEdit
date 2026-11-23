namespace SparkyEdit.ViewerPanel;

using SparkyEdit.PlaybackPipeline.FrameScheduling;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;

/// <summary>
/// EYEDROPPER for the colour selector window (see <c>ColorPickerWindow</c>): while it is on, a press on the picture picks the colour under the mouse, a drag keeps picking, and letting go confirms it.
/// The colour is read from the frame drawn WITHOUT the Effects panel's shader effects (<see cref="SceneBuilder.SkipShaderEffects"/>), so a key colour is picked from the original footage and not from
/// the keyed result (where the screen is already transparent). The frame is drawn once at the press and the moves of the drag read from that picture. The average of a small square is used, which
/// keeps video noise and compression out of the colour.
/// </summary>
public sealed partial class CameraViewerWindow
{
    private const int EyedropperRadius = 2; // 5 x 5 pixels

    private Action<byte, byte, byte, bool>? _eyeSample;
    private Action? _eyeEnded;
    private Action<byte, byte, byte>? _eyeHover;
    private int _eyeFrame = int.MinValue;
    private bool _eyeDown;
    private byte[]? _eyeBgra;
    private int _eyeW, _eyeH;

    /// <summary>True while the eyedropper waits for a click on the picture.</summary>
    public bool EyedropperActive => _eyeSample != null;

    /// <summary>
    /// Switches the eyedropper on (the cursor becomes a cross). <paramref name="sample"/> gets the colour (sRGB 0..255) while the mouse is down (<c>final</c> false) and when it is let go (true);
    /// <paramref name="ended"/> is called once when the eyedropper is over (picked or cancelled). False when the viewer cannot draw (no Direct3D, nothing loaded).
    /// </summary>
    public static bool BeginEyedropper(Action<byte, byte, byte, bool> sample, Action ended, Action<byte, byte, byte>? hover = null)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(ended);
        return Current?.StartEyedropper(sample, ended, hover) ?? false;
    }

    /// <summary>Switches the eyedropper off without picking anything (calls the <c>ended</c> callback when it was on).</summary>
    public static void CancelEyedropper() => Current?.StopEyedropper();

    private bool StartEyedropper(Action<byte, byte, byte, bool> sample, Action ended, Action<byte, byte, byte>? hover)
    {
        if (_surface is not { State: SurfaceState.Ready } surface || _scene == null)
            return false;
        StopKeyBrush(); // one picking tool at a time
        StopEyedropper(); // a second request replaces the first
        if (!CaptureEyedropperFrame())
            return false;
        _eyeSample = sample;
        _eyeEnded = ended;
        _eyeHover = hover;
        _eyeDown = false;
        surface.CursorShape = ViewerCursor.Cross;
        RefreshOverlayForEyedropper(); // the box, handles and hover highlight go away while picking
        return true;
    }

    /// <summary>Makes the viewer rebuild its on-screen controls now (hidden while the eyedropper is on, back when it is over), without waiting for the next mouse move.</summary>
    private void RefreshOverlayForEyedropper()
    {
        _overlayFingerprint = 0;
        _hasSignature = false;
        PumpDrag();
    }

    private void StopEyedropper()
    {
        Action? ended = _eyeEnded;
        bool wasOn = _eyeSample != null;
        _eyeSample = null;
        _eyeEnded = null;
        _eyeHover = null;
        _eyeDown = false;
        _eyeBgra = null;
        _eyeFrame = int.MinValue;
        if (wasOn && _surface != null)
            _surface.CursorShape = ViewerCursor.Arrow;
        if (wasOn)
        {
            RefreshOverlayForEyedropper();
            ended?.Invoke();
        }
    }

    /// <summary>Mouse press while the eyedropper is on: draws the frame without effects, picks. True = keep the mouse for the drag.</summary>
    private bool EyedropperPress(SurfacePointer pointer)
    {
        if (CurrentEyedropperFrame() != _eyeFrame && !CaptureEyedropperFrame()) // the playhead moved since the eyedropper was switched on
        {
            StopEyedropper();
            return false;
        }
        _eyeDown = true;
        EyedropperPick(pointer, final: false);
        return true;
    }

    private void EyedropperMove(SurfacePointer pointer)
    {
        if (_surface != null)
            _surface.CursorShape = ViewerCursor.Cross;
        if (_eyeDown)
            EyedropperPick(pointer, final: false);
        else if (_eyeHover != null && TryReadEyedropperColor(pointer, out byte r, out byte g, out byte b))
            _eyeHover(r, g, b); // what a click here would pick, shown in the colour selector
    }

    private int CurrentEyedropperFrame()
    {
        TimelineContext context = TimelineContext.Instance;
        return context.ActiveState is { IsScrubbing: true } state ? state.PlayheadFramePreview : context.ActiveTimeline?.PlayheadPosition ?? 0;
    }

    private void EyedropperRelease(SurfacePointer pointer)
    {
        if (!_eyeDown)
            return;
        _eyeDown = false;
        EyedropperPick(pointer, final: true);
        StopEyedropper(); // one colour per activation, like every eyedropper
    }

    /// <summary>Draws the picture at the playhead with the shader effects off and keeps it (BGRA, top row first).</summary>
    private bool CaptureEyedropperFrame()
    {
        if (_surface is not { State: SurfaceState.Ready } surface || _scene is not { } shown || TimelineContext.Instance.ActiveTimeline is not { } timeline)
            return false;

        int frame = CurrentEyedropperFrame();

        RenderScene scene;
        SceneBuilder.SkipShaderEffects = true;
        try
        {
            scene = SceneBuilder.Build(timeline, frame, shown.CanvasWidth, shown.CanvasHeight, null);
        }
        finally
        {
            SceneBuilder.SkipShaderEffects = false;
        }

        var sources = new List<LayerSource>(scene.Layers.Count);
        foreach (RenderLayer layer in scene.Layers)
            sources.Add(LayerSource.From(layer.Source, preferProxy: false));

        byte[]? buf = null;
        var items = new List<RenderItem>(sources.Count);
        surface.RenderAndRead(scene, sources, items, drawWhileLoading: true, ref buf, out int w, out int h, out _, out _, restoreShownPicture: true);
        if (buf == null || w <= 0 || h <= 0)
            return false;
        _eyeBgra = buf;
        _eyeFrame = frame;
        _eyeW = w;
        _eyeH = h;
        return true;
    }

    private void EyedropperPick(SurfacePointer pointer, bool final)
    {
        if (_eyeSample == null)
            return;
        if (TryReadEyedropperColor(pointer, out byte r, out byte g, out byte b, out bool outside))
            _eyeSample(r, g, b, final);
        else if (final && outside)
            StopEyedropper(); // let go outside the picture: nothing more to pick
    }

    private bool TryReadEyedropperColor(SurfacePointer pointer, out byte rr, out byte gg, out byte bb) => TryReadEyedropperColor(pointer, out rr, out gg, out bb, out _);

    private bool TryReadEyedropperColor(SurfacePointer pointer, out byte rr, out byte gg, out byte bb, out bool outside)
    {
        rr = gg = bb = 0;
        outside = false;
        if (_eyeBgra == null || _surface == null)
            return false;

        // window pixel -> canvas pixel, through the letterbox and the viewer's zoom / pan (the picture on screen, not the unzoomed one)
        (int winW, int winH) = _surface.PixelSize;
        if (winW <= 0 || winH <= 0)
            return false;
        (double left, double top, double width, double height) = ViewerGizmo.Letterbox(winW, winH, _eyeW, _eyeH);
        if (width < 1.0 || height < 1.0)
            return false;
        double fx = (pointer.X - left) / width;
        double fy = (pointer.Y - top) / height;
        if (fx < 0.0 || fx >= 1.0 || fy < 0.0 || fy >= 1.0)
        {
            outside = true;
            return false;
        }
        int cx = Math.Clamp((int)(fx * _eyeW), 0, _eyeW - 1);
        int cy = Math.Clamp((int)(fy * _eyeH), 0, _eyeH - 1);

        long r = 0, g = 0, b = 0;
        int n = 0;
        for (int y = Math.Max(0, cy - EyedropperRadius); y <= Math.Min(_eyeH - 1, cy + EyedropperRadius); y++)
        {
            int row = y * _eyeW * 4;
            for (int x = Math.Max(0, cx - EyedropperRadius); x <= Math.Min(_eyeW - 1, cx + EyedropperRadius); x++)
            {
                int i = row + (x * 4);
                b += _eyeBgra[i];
                g += _eyeBgra[i + 1];
                r += _eyeBgra[i + 2];
                n++;
            }
        }
        if (n == 0)
            return false;
        rr = (byte)((r + (n / 2)) / n);
        gg = (byte)((g + (n / 2)) / n);
        bb = (byte)((b + (n / 2)) / n);
        return true;
    }
}
