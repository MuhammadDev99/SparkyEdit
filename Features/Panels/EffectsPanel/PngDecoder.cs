namespace SparkyEdit.EffectsPanel;

using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

/// <summary>
/// A small PNG reader for the HDR image sets of Stage 04 (<c>"kind": "hdr"</c>): GDI+ turns a 16 bit PNG into 8 bit, which would put back the banding the plate was made 16 bit to avoid.
/// Supports gray, gray + alpha, RGB and RGBA at 8 or 16 bits per sample, not interlaced (palette PNGs and interlacing are refused with a clear message). Chunk checksums are not verified.
/// Pure code: no editor, no GPU.
/// </summary>
internal static class PngDecoder
{
    internal sealed class Image
    {
        public int Width { get; init; }
        public int Height { get; init; }
        /// <summary>Samples per pixel: 1 (gray), 2 (gray + alpha), 3 (RGB), 4 (RGBA).</summary>
        public int Channels { get; init; }
        /// <summary>The largest sample value: 255 or 65535.</summary>
        public int MaxValue { get; init; }
        /// <summary>Width * Height * Channels samples, rows top to bottom.</summary>
        public required ushort[] Samples { get; init; }
    }

    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static Image Decode(byte[] file)
    {
        if (file.Length < 33 || !file.AsSpan(0, 8).SequenceEqual(Signature))
            throw new InvalidDataException("not a PNG file");

        int width = 0, height = 0, depth = 0, colorType = -1, interlace = 0;
        var idat = new MemoryStream();
        int pos = 8;
        bool sawHeader = false, sawEnd = false;
        while (pos + 12 <= file.Length && !sawEnd)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos, 4));
            string type = System.Text.Encoding.ASCII.GetString(file, pos + 4, 4);
            int dataStart = pos + 8;
            if (length > int.MaxValue || dataStart + (long)length + 4 > file.Length)
                throw new InvalidDataException("the PNG is cut off");
            int len = (int)length;
            switch (type)
            {
                case "IHDR":
                    if (len < 13)
                        throw new InvalidDataException("bad PNG header");
                    width = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(dataStart, 4));
                    height = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(dataStart + 4, 4));
                    depth = file[dataStart + 8];
                    colorType = file[dataStart + 9];
                    interlace = file[dataStart + 12];
                    sawHeader = true;
                    break;
                case "IDAT":
                    idat.Write(file, dataStart, len);
                    break;
                case "IEND":
                    sawEnd = true;
                    break;
            }
            pos = dataStart + len + 4;
        }

        if (!sawHeader || width < 1 || height < 1 || width > 16384 || height > 16384)
            throw new InvalidDataException("bad PNG size");
        if (interlace != 0)
            throw new InvalidDataException("an interlaced PNG is not supported: save it without interlacing");
        if (depth is not (8 or 16))
            throw new InvalidDataException($"a {depth} bit PNG is not supported here: use 8 or 16 bits per channel");
        int channels = colorType switch
        {
            0 => 1,
            2 => 3,
            4 => 2,
            6 => 4,
            _ => throw new InvalidDataException("a palette PNG is not supported here: save it as gray, RGB or RGBA"),
        };

        int bpp = channels * (depth / 8);
        int stride = width * bpp;
        long rawLength = (long)height * (stride + 1);
        if (rawLength > int.MaxValue)
            throw new InvalidDataException("the PNG is too large");

        var raw = new byte[rawLength];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
        {
            int got = 0;
            while (got < raw.Length)
            {
                int n = z.Read(raw, got, raw.Length - got);
                if (n <= 0)
                    break;
                got += n;
            }
            if (got != raw.Length)
                throw new InvalidDataException("the PNG's image data is incomplete");
        }

        var recon = new byte[(long)height * stride];
        for (int y = 0; y < height; y++)
        {
            int filter = raw[y * (stride + 1)];
            int src = y * (stride + 1) + 1;
            int cur = y * stride;
            int prev = (y - 1) * stride;
            for (int i = 0; i < stride; i++)
            {
                int x = raw[src + i];
                int a = i >= bpp ? recon[cur + i - bpp] : 0;
                int b = y > 0 ? recon[prev + i] : 0;
                int c = (y > 0 && i >= bpp) ? recon[prev + i - bpp] : 0;
                int value;
                switch (filter)
                {
                    case 0: value = x; break;
                    case 1: value = x + a; break;
                    case 2: value = x + b; break;
                    case 3: value = x + ((a + b) >> 1); break;
                    case 4:
                    {
                        int p = a + b - c;
                        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                        value = x + ((pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c));
                        break;
                    }
                    default:
                        throw new InvalidDataException("bad PNG filter type " + filter);
                }
                recon[cur + i] = (byte)value;
            }
        }

        var samples = new ushort[(long)width * height * channels];
        if (depth == 8)
            for (int i = 0; i < samples.Length; i++)
                samples[i] = recon[i];
        else
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (ushort)((recon[i * 2] << 8) | recon[i * 2 + 1]);

        return new Image { Width = width, Height = height, Channels = channels, MaxValue = depth == 16 ? 65535 : 255, Samples = samples };
    }
}
