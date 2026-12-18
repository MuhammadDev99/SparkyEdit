namespace SparkyEdit.AssetPanel;

using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

/// <summary>
/// The "white image" behind a Quad. A Quad is an ordinary <see cref="ImageAsset"/> (so the 2D / 3D switch, Transform, corner pin, effects, save and load all work unchanged) whose file is a tiny
/// solid white PNG. The picture is only a carrier: it gives the clip its aspect ratio (a picture is fitted into the canvas, so 16 x 9 is as big on screen as a 4K one) and a white for a generator effect
/// of the Effects panel (stripes, squares ... category "Generate") to multiply. The pattern is computed per pixel on the GPU from the UV coordinates, never drawn or uploaded by the CPU.
/// The file is written once and never changed.
/// </summary>
public static class QuadCarrier
{
    public const int Width = 16;
    public const int Height = 9;

    /// <summary>Where the carrier files live (one per Quad of a project, because the asset panel does not take the same file twice).</summary>
    public static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } local ? local : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "SparkyEdit",
        "Quads");

    /// <summary>
    /// True for the white picture of a particle emitter (<c>Particles.png</c>, <c>Particles 2.png</c> ... in <see cref="Folder"/>): such a file is only the carrier of an emitter, so the asset panel shows no card for it
    /// (the asset gets its <see cref="ImageAsset.ParticleJson"/> only after it was imported, and the import already reports it).
    /// </summary>
    public static bool IsParticleCarrier(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        try
        {
            string name = Path.GetFileName(path);
            if (!name.StartsWith("Particles", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                return false;
            string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
            return folder != null && string.Equals(Path.TrimEndingDirectorySeparator(folder), Path.TrimEndingDirectorySeparator(Folder), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>True for an asset that is a particle emitter (not a picture): it belongs to the clips that play it and gets no card in the asset panel.</summary>
    public static bool IsEmitter(Asset? asset) => asset is ImageAsset image && (image.ParticleJson != null || IsParticleCarrier(image.SourcePath));

    /// <summary>Writes the white PNG as <paramref name="fileName"/> in <see cref="Folder"/> (nothing is done when it is already there) and returns its full path.</summary>
    public static string Ensure(string fileName)
    {
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, fileName);
        if (File.Exists(path) && new FileInfo(path).Length > 0)
            return path;

        // temp + move: an interrupted write never leaves a half PNG behind
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, BuildPng());
        File.Move(temp, path, overwrite: true);
        return path;
    }

    /// <summary>A solid white, fully opaque 8 bit RGBA PNG of <see cref="Width"/> x <see cref="Height"/> pixels.</summary>
    public static byte[] BuildPng()
    {
        // every scanline: filter type 0 + RGBA white
        byte[] raw = new byte[Height * (1 + Width * 4)];
        for (int y = 0; y < Height; y++)
        {
            int row = y * (1 + Width * 4);
            raw[row] = 0;
            for (int i = 1; i < 1 + Width * 4; i++)
                raw[row + i] = 255;
        }

        byte[] idat;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            idat = ms.ToArray();
        }

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), Height);
        ihdr[8] = 8;   // bit depth
        ihdr[9] = 6;   // colour type: RGBA
        ihdr[10] = 0;  // compression
        ihdr[11] = 0;  // filter
        ihdr[12] = 0;  // no interlace

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", idat);
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);

        byte[] typeBytes = [(byte)type[0], (byte)type[1], (byte)type[2], (byte)type[3]];
        s.Write(typeBytes);
        s.Write(data);

        uint crc = Crc32(typeBytes, 0xFFFFFFFFu);
        crc = Crc32(data, crc) ^ 0xFFFFFFFFu;
        Span<byte> c = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(c, crc);
        s.Write(c);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] data, uint crc)
    {
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
