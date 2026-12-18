namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;
using System.IO;
using System.IO.MemoryMappedFiles;

/// <summary>
/// A conformed cache WAV (16-bit PCM, written by the cache generator) mapped into memory. PCM needs no decoding, so reading
/// a sample is a pointer read: random access (seek, reverse, speed change) costs nothing. Handles RIFF and RF64 headers and
/// headers with placeholder sizes (data length is then taken from the file length).
/// </summary>
internal sealed unsafe class WavSource : IDisposable
{
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _basePtr;
    private readonly short* _samples;
    private readonly object _lifetime = new(); // held while a thread reads the mapping; Dispose takes it, so the view is never unmapped under a reader
    private bool _disposed;

    public string FilePath { get; }
    public long FrameCount { get; }
    public int Channels { get; }
    public int SampleRate { get; }

    private WavSource(string path, MemoryMappedFile file, MemoryMappedViewAccessor view, byte* basePtr, long dataOffset, long frames, int channels, int rate)
    {
        FilePath = path;
        _file = file;
        _view = view;
        _basePtr = basePtr;
        _samples = (short*)(basePtr + view.PointerOffset + dataOffset);
        FrameCount = frames;
        Channels = channels;
        SampleRate = rate;
    }

    public static WavSource? Open(string path)
    {
        FileStream? stream = null;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!TryParseHeader(stream, out long dataOffset, out long dataBytes, out int channels, out int rate))
            {
                stream.Dispose();
                return null;
            }

            long frames = dataBytes / (2L * channels);
            if (frames <= 0)
            {
                stream.Dispose();
                return null;
            }

            MemoryMappedFile file = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, false);
            MemoryMappedViewAccessor view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            byte* ptr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            return new WavSource(path, file, view, ptr, dataOffset, frames, channels, rate);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("WavSource.Open failed for " + path + ": " + ex.Message);
            stream?.Dispose();
            return null;
        }
    }

    private static bool TryParseHeader(FileStream fs, out long dataOffset, out long dataBytes, out int channels, out int rate)
    {
        dataOffset = 0;
        dataBytes = 0;
        channels = 0;
        rate = 0;

        long length = fs.Length;
        if (length < 44)
            return false;

        using BinaryReader br = new(fs, System.Text.Encoding.ASCII, leaveOpen: true);
        string riff = Tag(br);
        if (riff != "RIFF" && riff != "RF64")
            return false;
        br.ReadUInt32();
        if (Tag(br) != "WAVE")
            return false;

        long ds64Data = -1;
        bool haveFormat = false;

        while (fs.Position + 8 <= length)
        {
            string id = Tag(br);
            uint size = br.ReadUInt32();
            long body = fs.Position;

            if (id == "fmt ")
            {
                ushort tag = br.ReadUInt16();
                channels = br.ReadUInt16();
                rate = (int)br.ReadUInt32();
                br.ReadUInt32();
                br.ReadUInt16();
                ushort bits = br.ReadUInt16();
                if ((tag != 1 && tag != 0xFFFE) || bits != 16 || channels < 1 || channels > 2 || rate <= 0)
                    return false;
                haveFormat = true;
            }
            else if (id == "ds64")
            {
                br.ReadUInt64();              // RIFF size
                ds64Data = (long)br.ReadUInt64(); // data size
            }
            else if (id == "data")
            {
                if (!haveFormat)
                    return false;
                long declared = size == 0xFFFFFFFFu ? (ds64Data >= 0 ? ds64Data : long.MaxValue) : size;
                if (declared <= 0)
                    declared = long.MaxValue; // streaming header: trust the file length
                dataOffset = body;
                dataBytes = Math.Min(declared, length - body);
                return true;
            }

            if (size == 0xFFFFFFFFu)
                return false;
            fs.Position = body + size + (size & 1);
        }

        return false;
    }

    private static string Tag(BinaryReader br) => new(br.ReadChars(4));

    /// <summary>Stereo sample at a fractional source position (linear interpolation). Outside the file = silence.</summary>
    public void Read(double pos, out float left, out float right)
    {
        long i = (long)Math.Floor(pos);
        if (i < 0 || i >= FrameCount)
        {
            left = right = 0f;
            return;
        }

        const float Scale = 1f / 32768f;
        short* p = _samples + i * Channels;
        float l = p[0] * Scale;
        float r = Channels > 1 ? p[1] * Scale : l;

        double f = pos - i;
        if (f > 1e-6 && i + 1 < FrameCount)
        {
            short* q = p + Channels;
            float l1 = q[0] * Scale;
            float r1 = Channels > 1 ? q[1] * Scale : l1;
            float t = (float)f;
            l += (l1 - l) * t;
            r += (r1 - r) * t;
        }

        left = l;
        right = r;
    }

    /// <summary>
    /// <see cref="Read"/> for a source that is played at <paramref name="step"/> source samples per output sample. At |step| &lt;= 1 (normal speed or slowed down)
    /// it is the plain linear interpolation. Sped up (|step| &gt; 1) the signal is read faster than it is sampled, and plain interpolation folds everything above
    /// the new Nyquist back into the audible range (the harsh noise of a fast clip, worst while scrubbing). So the samples the output sample "covers" are
    /// averaged: |step| evenly spaced taps over the window [pos - |step| / 2, pos + |step| / 2), a box low-pass that follows the speed.
    /// </summary>
    public void ReadBandLimited(double pos, double step, out float left, out float right)
    {
        double width = Math.Abs(step);
        if (width <= 1.0 || double.IsNaN(width) || double.IsInfinity(width))
        {
            Read(pos, out left, out right);
            return;
        }

        int taps = Math.Min(32, (int)Math.Ceiling(width));
        double first = pos - width / 2.0 + width / (2.0 * taps); // the middle of each of the equal slices of the window
        double gap = width / taps;
        float sumL = 0f, sumR = 0f;
        for (int k = 0; k < taps; k++)
        {
            Read(first + gap * k, out float l, out float r);
            sumL += l;
            sumR += r;
        }

        left = sumL / taps;
        right = sumR / taps;
    }

    /// <summary>
    /// Fills <paramref name="mono"/> with the mono (L+R)/2 band limited signal of <paramref name="count"/> output samples, for threads other than the
    /// audio thread (the 3D speaker render). Reads in small chunks under the lifetime lock, so <see cref="Dispose"/> can never unmap the file while it is read.
    /// False = the source was disposed meanwhile (the caller drops the job; it is rendered again when wanted).
    /// </summary>
    public bool TryReadMono(float[] mono, int count, double pos0, double step)
    {
        const int Chunk = 4096;
        for (int start = 0; start < count; start += Chunk)
        {
            int end = Math.Min(count, start + Chunk);
            lock (_lifetime)
            {
                if (_disposed)
                    return false;
                for (int i = start; i < end; i++)
                {
                    ReadBandLimited(pos0 + (step * i), step, out float l, out float r);
                    mono[i] = (l + r) * 0.5f;
                }
            }
        }
        return true;
    }

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_basePtr != null)
            {
                _view.SafeMemoryMappedViewHandle.ReleasePointer();
                _basePtr = null;
            }
            _view.Dispose();
            _file.Dispose();
        }
    }
}
