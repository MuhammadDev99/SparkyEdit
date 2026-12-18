namespace SparkyEdit.SceneViewerPanel;

using SparkyEdit.PlaybackPipeline.GpuRendering;
using System;
using System.Globalization;

/// <summary>
/// The counters in the top right corner of the Scene Viewer (F3 shows / hides them):
///   - fps: how many frames per second the viewer really draws. It only draws when something changed (camera, scene, selection), so the number is the
///     rate while you move; when nothing moves for a second it says "idle" instead of a stale value.
///   - shadows: the GPU time of the ray tracing setup (TLAS update) alone, averaged over the last moments (GPU timestamps, read back a few frames late). Without GPU timing
///     (an older SceneRenderer.dll, or SPARKYEDIT_GPU_TIMING=0) it shows the CPU time spent on that setup instead and says so. The rays themselves are part of the scene pass.
/// The picture is rebuilt at most four times a second, and never because of itself, so an idle viewer stays idle.
/// </summary>
public sealed partial class SceneViewerPanelControl
{
    private const double StatsWindow = 1.0;     // seconds of draws the fps is taken from
    private const double StatsRefresh = 0.25;   // the counters are rebuilt at most this often
    private const double StatsIdleAfter = 1.0;  // no draw for this long: "idle"

    private bool _statsVisible = true;
    private readonly double[] _statsDraws = new double[256]; // timestamps of the last draws (ring buffer)
    private int _statsHead, _statsCount;
    private readonly double[] _statsShown = new double[256]; // timestamps of the draws that were also presented (what reaches the screen)
    private int _statsShownHead, _statsShownCount;
    private double _statsLastDraw, _statsBuiltAt;
    private bool _statsDirty, _statsShownIdle, _statsBuiltOnce;
    private float _statsScale;
    private double _statsShadowSum;
    private int _statsShadowN;
    private bool _statsShadowGpu, _statsShadowActive;

    private void ToggleStats()
    {
        _statsVisible = !_statsVisible;
        _statsBuiltOnce = false;   // rebuild (or hide) on the next frame
        _statsDirty = _statsVisible;
        _statsShownIdle = false;
        _needFull = true;          // make sure the next frame draws, so the change shows at once
    }

    /// <summary>A frame that changed the picture was drawn: count it for the fps and add its ray tracing setup time to the average.</summary>
    private void StatsRecordDraw(double now, DiligentRenderer.FrameStats native, bool hasNative, bool presented = true)
    {
        if (presented)
        {
            _statsShown[_statsShownHead] = now;
            _statsShownHead = (_statsShownHead + 1) % _statsShown.Length;
            if (_statsShownCount < _statsShown.Length)
                _statsShownCount++;
        }
        _statsDraws[_statsHead] = now;
        _statsHead = (_statsHead + 1) % _statsDraws.Length;
        if (_statsCount < _statsDraws.Length)
            _statsCount++;
        _statsLastDraw = now;
        _statsDirty = true;

        if (!hasNative)
            return;
        _statsShadowActive = native.ShadowActive != 0;
        if (native.GpuState == 2)
        {
            _statsShadowGpu = true;
            _statsShadowSum += native.GpuShadowMs;
            _statsShadowN++;
        }
        else if (native.GpuState == 0)
        {
            _statsShadowGpu = false;
            _statsShadowSum += native.ShadowMs;
            _statsShadowN++;
        }
        // GpuState 1 (no GPU result yet): nothing to add
    }

    /// <summary>Events per second of the newest <see cref="StatsWindow"/> seconds of a ring of timestamps (0 when there are fewer than two).</summary>
    private double RingRate(double[] ring, int head, int count)
    {
        if (count < 2)
            return 0;
        double newest = ring[(head - 1 + ring.Length) % ring.Length];
        int n = 0;
        double oldest = newest;
        for (int i = 0; i < count; i++)
        {
            double t = ring[(head - 1 - i + ring.Length) % ring.Length];
            if (newest - t > StatsWindow)
                break;
            n++;
            oldest = t;
        }
        double span = newest - oldest;
        return n >= 2 && span > 0 ? (n - 1) / span : 0;
    }

    /// <summary>Rebuilds / places the counters. True when the picture changed (the viewer then draws once more).</summary>
    private bool UpdateStats(int pw, float scale)
    {
        if (!_statsVisible || !global::SparkyEdit.Features.SettingsStore.Instance.Current.ShowViewportPerformance)
        {
            bool wasShown = _hud.Stats.Present;
            _statsBuiltOnce = false;
            _hud.HideStats();
            return wasShown;
        }

        double now = _clock.Elapsed.TotalSeconds;
        bool idle = _statsLastDraw > 0 && now - _statsLastDraw > StatsIdleAfter;
        bool scaleChanged = Math.Abs(scale - _statsScale) > 0.001f;
        bool rebuild = !_statsBuiltOnce || scaleChanged
            || (_statsDirty && now - _statsBuiltAt >= StatsRefresh)
            || (idle && !_statsShownIdle);

        bool changed = false;
        if (rebuild)
        {
            _statsBuiltOnce = true;
            _statsScale = scale;
            _statsBuiltAt = now;
            _statsDirty = false;
            _statsShownIdle = idle;

            string fps = "-";
            string shadow = "-";
            if (!idle)
            {
                // fps = frames that were drawn AND presented, nothing else
                double shown = RingRate(_statsShown, _statsShownHead, _statsShownCount);
                if (shown > 0)
                    fps = shown.ToString("0", CultureInfo.InvariantCulture);

                if (!_statsShadowActive)
                    shadow = "none";
                else if (_statsShadowN > 0)
                    shadow = (_statsShadowSum / _statsShadowN).ToString("0.00", CultureInfo.InvariantCulture) + " ms" + (_statsShadowGpu ? " GPU" : " CPU") + " (RT setup)";
                _statsShadowSum = 0;
                _statsShadowN = 0;
            }
            else
            {
                fps = "idle";
                _statsShadowSum = 0;
                _statsShadowN = 0;
            }

            _hud.BuildStats(fps, shadow, scale);
            changed = true;
        }

        // top right corner, same margin as the toolbar has on the left
        int x = Math.Max(0, pw - _hud.Stats.Width - (int)(12 * scale));
        int y = (int)(12 * scale);
        changed |= Place(_hud.Stats, x, y);
        return changed;
    }
}
