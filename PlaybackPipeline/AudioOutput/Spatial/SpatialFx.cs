namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;

/// <summary>
/// The 3D speaker: an audio clip whose Transform has the "3D" switch on (the stage is made by <c>AudioFxChain</c>, the acoustics come from the optional "Speaker Acoustics" effect). p: [0] 3D on, [1..3] speaker x y z (m), [4] yaw, [5] pitch, [6] directional, [7] gain dB, [8] reflections, [9] absorption, [10] quality, [11] sync.
/// 3D off: the sound passes untouched (plain 2D). 3D on: the sound is replaced by what the GPU rendered for this clip (see <see cref="SpatialAudioService"/>): direct sound, reflections,
/// reverb, as the listener (the camera) hears it. Playback: the finished hops of the live GPU stream (<see cref="SpatialLive"/>: the speaker, the camera and the room are followed while it plays).
/// Export (<see cref="AudioSegment.SpatialOffline"/>): the offline render of the whole clip. There is NO fallback: a hop that is not ready (or cannot run: no NVIDIA GPU, no AudioRT.dll) is silent,
/// so a missing or broken render is heard (and logged) instead of being papered over by a different sound. Scrub grains of a 3D speaker are silent (there is no stream for a grain). Audio thread: no allocation.
/// </summary>
internal sealed class SpatialFx : AudioFxProcessor
{
    private AudioSegment? _segment;
    private long _pos;
    private bool _scrub;
    private bool _write = true;
    private float _gain = float.NaN;

    /// <summary>
    /// Called by the mixer before every stretch: which segment this is and where in it (output samples from its start) the stretch begins.
    /// <paramref name="scrub"/>: a scrub grain. <paramref name="write"/> false: the warm-up run before a jump (its output is thrown away).
    /// </summary>
    public void Locate(AudioSegment segment, long segmentSample, bool scrub = false, bool write = true)
    {
        _segment = segment;
        _pos = segmentSample;
        _scrub = scrub;
        _write = write;
    }

    public override void Reset()
    {
        _gain = float.NaN;
    }

    public override void Process(float[] l, float[] r, int count, float[] p)
    {
        if (p[0] < 0.5f)
        {
            _gain = float.NaN;
            return; // 2D: the sound as it is
        }

        AudioSegment? segment = _segment;
        SpatialDesc? desc = segment?.Spatial;
        if (desc == null)
        {
            SpatialDebug.NoteNoDesc();
            Array.Clear(l, 0, count);
            Array.Clear(r, 0, count);
            return;
        }

        if (segment!.SpatialOffline)
        {
            // export: the finished render of the whole clip
            SpatialBake? bake = SpatialAudioService.TryGet(desc.Hash);
            if (bake == null)
            {
                SpatialDebug.NoteMiss(desc.Hash);   // counters only: the debugger reports from its own thread
                Array.Clear(l, 0, count);
                Array.Clear(r, 0, count);
                return;
            }
            SpatialDebug.NoteHit();
            FillBake(l, r, count, bake);
        }
        else
        {
            if (_scrub)
            {
                // no stream exists for a scrub grain: silent (the playing sound is what follows the speaker)
                Array.Clear(l, 0, count);
                Array.Clear(r, 0, count);
                return;
            }

            int missing = SpatialLive.TryFill(desc, _pos, l, r, count);
            if (_write)
            {
                if (missing > 0)
                    SpatialDebug.NoteMiss(desc.Hash);
                else
                    SpatialDebug.NoteHit();
            }
        }

        // gain (smoothed, so dragging it does not click)
        float target = DbToGain(float.IsFinite(p[7]) ? p[7] : 0f);
        float g = float.IsNaN(_gain) ? target : _gain;
        float step = (target - g) / count;
        for (int i = 0; i < count; i++)
        {
            g += step;
            l[i] *= g;
            r[i] *= g;
        }
        _gain = target;
    }

    private void FillBake(float[] l, float[] r, int count, SpatialBake bake)
    {
        float[] bl = bake.L, br = bake.R;
        for (int i = 0; i < count; i++)
        {
            long n = _pos + i;
            if ((ulong)n < (ulong)bl.Length)
            {
                l[i] = bl[n];
                r[i] = br[n];
            }
            else
            {
                l[i] = 0f;
                r[i] = 0f;
            }
        }
    }
}
