namespace SparkyEdit.SceneViewerPanel;

using Avalonia.Controls;
using Avalonia.Input;
using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.ViewerPanel;
using System;
using System.Numerics;

/// <summary>
/// Text mode of the scene viewer (the Text button of the toolbar, key T): the same typing on the picture as the Camera Viewer's Text mode (<see cref="TextEditSession"/>),
/// but the click is a ray against the text's quad in the 3D world. While the mode is on a press on a text clip puts the caret there (a drag selects, a double click selects
/// a word, a triple click the line) and the keyboard goes to the text; Esc finishes. A press on anything else ends the typing and works as usual.
/// A text with corner pins is not edited here (its picture is not a plain rectangle any more): switch the pins off, or type in the Camera Viewer.
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private bool _textMode;
    private int _typingClipId = -1;
    private Item? _textSelect;                // the text whose letters the mouse is selecting right now (button down)
    private long _textPressTicks;             // the last press on a text: a second one close in time and place selects a word, a third the line
    private Vector2 _textPressAt;
    private int _textPressClip = -1;
    private int _textClicks;

    private void SetTextMode(bool on)
    {
        if (_textMode == on)
            return;

        AbortDrag();
        _textSelect = null;
        _textMode = on;
        _hoverHandle = -1;
        if (on)
            SetPoseMode(false); // one mode at a time
        if (!on)
        {
            TextEditSession.End();
            _typingClipId = -1;
        }
        _needFull = true;
    }

    /// <summary>
    /// A key while a text is being typed (called by the window before the viewer's own shortcuts, so W A S D, T and the rest are letters while typing).
    /// False when nothing is being typed or the key is not one the typing uses.
    /// </summary>
    public bool HandleTextKey(KeyEventArgs e)
    {
        if (!TextEditSession.IsActive || !TextEditSession.HandleKey(e))
            return false;

        _needFull = true; // the picture of the text changed (letters, caret, selection): draw the world again
        return true;
    }

    /// <summary>
    /// A press while Text mode is on. True when the press was used for the text (<paramref name="keepMouse"/>: the mouse stays captured so that moving it selects letters);
    /// false when it was not on a text this mode can edit, and goes on to the normal handling.
    /// </summary>
    private bool TextPress(SurfacePointer pointer, out bool keepMouse)
    {
        keepMouse = false;
        Item? top = PickAt(pointer.X, pointer.Y);
        bool onTyped = top != null && TextEditSession.IsActive && ReferenceEquals(top.Clip.Asset, TextEditSession.Asset) && top.Clip.Id == _typingClipId;

        // A click on anything but the text being typed ends the typing
        if (TextEditSession.IsActive && !onTyped)
        {
            TextEditSession.End();
            _typingClipId = -1;
            _needFull = true;
        }

        if (top == null || top.IsLight || top.IsMesh || IsPinned(top) || pointer.Ctrl || top.Clip.Asset is not TextAsset shared)
            return false;

        if (!onTyped)
        {
            // A duplicated text shares its asset with the original: this clip gets its own copy first, so typing changes only it
            TextAsset editable = shared;
            try
            {
                if (TimelineEditor.Clips.MakeTextUnique(top.Clip) && top.Clip.Asset is TextAsset copy)
                    editable = copy;
            }
            catch (Exception ex)
            {
                global::SparkyEdit.TimelinePanel.Features.CommandFailure.Report("Could not make the text unique", ex);
            }

            TextEditSession.Begin(editable, TopLevel.GetTopLevel(this));
            _typingClipId = top.Clip.Id;
            if (top.Clip.SelectType == ClipSelectType.None || _sel.Count != 1)
                SetSelection([top.Clip.Id]); // the Effect Controls follow the text being typed
        }

        int at = TextIndexAt(top, pointer.X, pointer.Y, clamp: false);
        _needFull = true;
        if (at < 0)
        {
            keepMouse = false;
            return true;
        }

        // 1 press = caret, 2 = word, 3 = line (the same clip, within 450 ms and a few pixels)
        long now = Environment.TickCount64;
        Vector2 here = new(pointer.X, pointer.Y);
        bool again = onTyped && _textPressClip == top.Clip.Id && now - _textPressTicks <= 450 && Vector2.Distance(here, _textPressAt) <= 6f;
        _textClicks = again ? _textClicks + 1 : 1;
        _textPressTicks = now;
        _textPressAt = here;
        _textPressClip = top.Clip.Id;

        if (_textClicks == 2)
        {
            TextEditSession.SelectWord(at);
            return true;
        }
        if (_textClicks >= 3)
        {
            TextEditSession.SelectLine(at);
            _textClicks = 0;
            return true;
        }

        TextEditSession.Place(at, pointer.Shift);
        _textSelect = top;
        _mode = Mode.Dead; // nothing else (orbit, marquee, gizmo) may start while the letters are being selected
        keepMouse = true;
        return true;
    }

    /// <summary>The mouse moved with the button down on a text: the end of the selection follows it (also while the mouse is beside the picture).</summary>
    private void TextDrag(SurfacePointer pointer)
    {
        if (_textSelect is not { } item)
            return;

        int at = TextIndexAt(item, pointer.X, pointer.Y, clamp: true);
        if (at < 0)
            return;

        TextEditSession.Extend(at);
        _needFull = true;
    }

    /// <summary>
    /// The character of the text under a point of the window: the mouse ray meets the plane of the text's quad, which gives the place in the picture (u, v over 0..1),
    /// and the rasterizer says which letter stands there. The picture is the text AS STYLED at this frame (its Text effect is keyframable). -1 when it cannot be told.
    /// </summary>
    private int TextIndexAt(Item item, float x, float y, bool clamp)
    {
        if (item.Clip.Asset is not TextAsset asset)
            return -1;

        TextAsset text = TextStyling.Resolve(asset, item.Clip, item.Local);
        (Vector3 origin, Vector3 dir) = _cam.Ray(x, y);
        if (!SceneMath.RayQuadUv(origin, dir, item.Box, out float u, out float v))
            return -1;
        if (clamp)
        {
            u = Math.Clamp(u, 0f, 1f);
            v = Math.Clamp(v, 0f, 1f);
        }

        (int w, int h) = TextRasterizer.SizeOf(text);
        if (w <= 0 || h <= 0)
            return -1;
        return TextRasterizer.IndexAt(text, u * w * TextRasterizer.Supersample, v * h * TextRasterizer.Supersample);
    }
}
