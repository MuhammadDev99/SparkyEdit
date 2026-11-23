namespace SparkyEdit.ViewerPanel;

using System;

/// <summary>
/// The viewer's zoom and pan: the mouse wheel zooms the picture under the cursor, the middle button drags it, Home (or a double click of the middle button) fits it to the window again.
/// The renderer scales the letterboxed canvas (SRRenderer::Blit) and <see cref="ViewerGizmo.Letterbox"/> mirrors the maths, so the on-screen controls,
/// the motion path and every hit test follow the picture. Only the VIEW changes: nothing is written to the project.
/// </summary>
public sealed partial class CameraViewerWindow
{
    private const double MinViewZoom = 0.05;
    private const double MaxViewZoom = 64.0;

    private bool _panning;
    private (float X, float Y) _panLast;

    // Double click of the middle button: two presses within the system's double click time and close together (so a pan that ended elsewhere does not count)
    private long _midDownAt;
    private (float X, float Y) _midDownPos;
    private const float MiddleDoubleClickSlop = 6f; // pixels

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private static long DoubleClickMs => OperatingSystem.IsWindows() ? GetDoubleClickTime() : 500;

    /// <summary>Call on every middle button press: true when this press completes a double click (the next press starts counting again).</summary>
    private bool IsMiddleDoubleClick(SurfacePointer pointer)
    {
        long now = Environment.TickCount64;
        bool doubleClick = _midDownAt != 0
            && now - _midDownAt <= DoubleClickMs
            && Math.Abs(pointer.X - _midDownPos.X) <= MiddleDoubleClickSlop
            && Math.Abs(pointer.Y - _midDownPos.Y) <= MiddleDoubleClickSlop;
        _midDownAt = doubleClick ? 0 : now;
        _midDownPos = (pointer.X, pointer.Y);
        return doubleClick;
    }

    /// <summary>Home: the whole picture fits the window again.</summary>
    public void ResetView() => SetView(1.0, 0.0, 0.0);

    private void OnSurfaceWheel(float notches, SurfacePointer pointer)
    {
        if (_drag == null && (TryBrushWheel(notches, pointer) || TryKeyBrushWheel(notches, pointer)))
            return; // Ctrl + wheel with the Smart Brush: the brush size, not the zoom
        if (_surface == null || notches == 0f || _drag != null || _pathGrab != null || _pick != null || _pathBand != null || _panning)
            return;
        double zoom = Math.Clamp(ViewerGizmo.ViewZoom * Math.Pow(1.15, notches), MinViewZoom, MaxViewZoom);
        if (Math.Abs(zoom - 1.0) < 0.02)
            zoom = 1.0; // a notch near 100% lands on it
        double k = zoom / ViewerGizmo.ViewZoom;
        if (_scene is not { } scene)
        {
            SetView(zoom, ViewerGizmo.ViewPanX, ViewerGizmo.ViewPanY);
            return;
        }

        // keep the point under the mouse where it is: the picture grows / shrinks about the cursor
        (int width, int height) = _surface.PixelSize;
        (double fitLeft, double fitTop, double fitW, double fitH) = ViewerGizmo.Fit(width, height, scene.CanvasWidth, scene.CanvasHeight);
        double baseX = fitLeft + (fitW * 0.5);
        double baseY = fitTop + (fitH * 0.5);
        double panX = ((pointer.X - baseX) * (1.0 - k)) + (ViewerGizmo.ViewPanX * k);
        double panY = ((pointer.Y - baseY) * (1.0 - k)) + (ViewerGizmo.ViewPanY * k);
        if (zoom == 1.0 && Math.Abs(panX) < 2.0 && Math.Abs(panY) < 2.0)
            panX = panY = 0.0;
        SetView(zoom, panX, panY);
    }

    private void PanBy(float dx, float dy)
    {
        if (dx == 0f && dy == 0f)
            return;
        SetView(ViewerGizmo.ViewZoom, ViewerGizmo.ViewPanX + dx, ViewerGizmo.ViewPanY + dy);
    }

    private void SetView(double zoom, double panX, double panY)
    {
        if (zoom == ViewerGizmo.ViewZoom && panX == ViewerGizmo.ViewPanX && panY == ViewerGizmo.ViewPanY)
            return;
        ViewerGizmo.ViewZoom = zoom;
        ViewerGizmo.ViewPanX = panX;
        ViewerGizmo.ViewPanY = panY;
        _surface?.SetViewTransform(zoom, panX, panY);
        _overlayFingerprint = 0; // the controls, the path and the snap lines sit somewhere else now
        _hasSignature = false;   // draw the picture again with them
        PumpDrag();
    }
}
