namespace SparkyEdit.ViewerPanel;

using System;
using System.Diagnostics;

/// <summary>
/// Opt-in (environment variable SPARKYEDIT_LOCKPROBE=1): once per second, one Logger line (group "LockProbe") that says what each thread spends INSIDE the shared render lock
/// while the viewers draw: the camera viewer's worker (waiting for the lock, decoding, drawing, and the swap chain Present on its own) and the scene viewer (the same).
/// The point is to see whether a Present that waits for the display is held inside the lock, so the two windows' display waits add up instead of overlapping.
/// </summary>
internal static class LockProbe
{
    public static readonly bool On = Environment.GetEnvironmentVariable("SPARKYEDIT_LOCKPROBE") == "1";

    private static readonly object Gate = new();
    private static long _since = Stopwatch.GetTimestamp();
    private static int _wN, _sN;
    private static int _skBusy, _skNothing, _skThrottle, _skLock, _frames, _pN;
    private static double _pSum, _pMax;
    private static double _wWait, _wDecode, _wDraw, _wPresent, _sWait, _sDraw, _sPresent;

    /// <summary>The camera viewer's worker finished one frame (all in ms). <paramref name="drawMs"/> includes the Present.</summary>
    public static void Worker(double waitMs, double decodeMs, double drawMs, double presentMs)
    {
        lock (Gate)
        {
            _wN++;
            _wWait += waitMs;
            _wDecode += decodeMs;
            _wDraw += drawMs;
            _wPresent += presentMs;
            Flush();
        }
    }

    /// <summary>The scene viewer drew one frame on the UI thread (all in ms). <paramref name="drawMs"/> includes the Present.</summary>
    public static void Scene(double waitMs, double drawMs, double presentMs)
    {
        lock (Gate)
        {
            _sN++;
            _sWait += waitMs;
            _sDraw += drawMs;
            _sPresent += presentMs;
            Flush();
        }
    }

    /// <summary>Why the scene viewer did not draw a display frame: 0 = nothing changed, 1 = its last Present is still running, 2 = scrub throttle, 3 = the render lock was busy; -1 = a frame was asked for.</summary>
    public static void SceneSkip(int why)
    {
        lock (Gate)
        {
            switch (why)
            {
                case -1: _frames++; break;
                case 0: _skNothing++; break;
                case 1: _skBusy++; break;
                case 2: _skThrottle++; break;
                case 3: _skLock++; break;
            }
        }
    }

    /// <summary>The scene viewer's presenter thread (native): Presents finished, total and worst duration in ms.</summary>
    public static void Presenter(double sumMs, double maxMs, int count)
    {
        lock (Gate)
        {
            _pN += count;
            _pSum += sumMs;
            _pMax = Math.Max(_pMax, maxMs);
        }
    }

    private static void Flush() // under Gate
    {
        long now = Stopwatch.GetTimestamp();
        if (now - _since < Stopwatch.Frequency)
            return;

        double seconds = (now - _since) / (double)Stopwatch.Frequency;
        string worker = _wN == 0
            ? "camera viewer worker: no frames"
            : $"camera viewer worker: {_wN / seconds:0} fps | per frame: lock wait {_wWait / _wN:0.0}, decode {_wDecode / _wN:0.0}, draw+Present {_wDraw / _wN:0.0} (Present alone {_wPresent / _wN:0.0}) ms";
        string scene = _sN == 0
            ? "scene viewer: no draws"
            : $"scene viewer: {_sN / seconds:0} draws/s | per draw: lock wait {_sWait / _sN:0.0}, draw+Present {_sDraw / _sN:0.0} (Present alone {_sPresent / _sN:0.0}) ms";
        string why = $"scene frames asked {_frames / seconds:0}/s, not drawn: nothing changed {_skNothing}, last Present still running {_skBusy}, scrub throttle {_skThrottle}, lock busy {_skLock}";
        string presenter = _pN == 0 ? "presenter thread: no Presents" : $"presenter thread: {_pN / seconds:0} Presents/s, avg {_pSum / _pN:0.0} ms, max {_pMax:0.0} ms";
        SparkyLogger.Log($"{worker}  ||  {scene}\n    {why}\n    {presenter}", "lock probe", "LockProbe");
        _skBusy = _skNothing = _skThrottle = _skLock = _frames = _pN = 0;
        _pSum = _pMax = 0;

        _since = now;
        _wN = _sN = 0;
        _wWait = _wDecode = _wDraw = _wPresent = _sWait = _sDraw = _sPresent = 0;
    }
}
