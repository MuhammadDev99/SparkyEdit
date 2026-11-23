namespace SparkyEdit.EffectsPanel;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

/// <summary>
/// Reads a <c>.cube</c> 3D LUT (Adobe / Resolve text format) and lays it out as the 2D STRIP an image set uploads (Stage 04): <c>N * N</c> texels wide and <c>N</c> high, RGBA16F.
/// The strip holds N slices side by side, one per BLUE value; inside a slice x is red and y is green: the texel of grid index (r, g, b) is at x = b * N + r, y = g.
/// <c>SpLutAt</c> (Native/SceneRenderer/Shaders/SparkyStdTex.hlsl) samples it with the same layout. Pure code: no editor, no GPU.
/// </summary>
internal static class CubeLut
{
    /// <summary>The most a grid may have per side (a 65 grid is 4225 x 65 texels).</summary>
    public const int MaxSize = 65;

    /// <summary>Parses the text: the grid size N and N^3 RGB triples with RED running fastest (the order of the file). Throws InvalidDataException with the line number for anything it cannot use.</summary>
    public static (int Size, float[] Rgb) Parse(string text)
    {
        int size = 0;
        var values = new List<float>();
        int lineNo = 0;
        foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            lineNo++;
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            if (char.IsLetter(line[0]))
            {
                string[] words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                switch (words[0].ToUpperInvariant())
                {
                    case "TITLE":
                        break;
                    case "LUT_3D_SIZE":
                        if (words.Length < 2 || !int.TryParse(words[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out size) || size < 2 || size > MaxSize)
                            throw new InvalidDataException($"line {lineNo}: LUT_3D_SIZE has to be a whole number from 2 to {MaxSize}");
                        break;
                    case "LUT_1D_SIZE":
                        throw new InvalidDataException($"line {lineNo}: a 1D LUT (LUT_1D_SIZE) is not supported, use a 3D one (LUT_3D_SIZE)");
                    case "DOMAIN_MIN":
                    case "DOMAIN_MAX":
                    {
                        float expected = words[0].Equals("DOMAIN_MIN", StringComparison.OrdinalIgnoreCase) ? 0f : 1f;
                        for (int i = 1; i < words.Length; i++)
                        {
                            if (!float.TryParse(words[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float d) || Math.Abs(d - expected) > 1e-6f)
                                throw new InvalidDataException($"line {lineNo}: only the domain 0 to 1 is supported ({words[0]} {expected:0})");
                        }
                        break;
                    }
                    default:
                        throw new InvalidDataException($"line {lineNo}: unknown keyword '{words[0]}'");
                }
                continue;
            }

            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
                throw new InvalidDataException($"line {lineNo}: a LUT entry is three numbers (red green blue)");
            foreach (string part in parts)
            {
                if (!float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || float.IsNaN(v) || float.IsInfinity(v))
                    throw new InvalidDataException($"line {lineNo}: '{part}' is not a number");
                values.Add(v);
            }
        }

        if (size == 0)
            throw new InvalidDataException("there is no LUT_3D_SIZE line");
        if (values.Count != (long)size * size * size * 3)
            throw new InvalidDataException($"LUT_3D_SIZE {size} needs {size * size * size} entries, the file has {values.Count / 3}");
        return (size, values.ToArray());
    }

    /// <summary>The strip of one LUT as IEEE halves (RGBA, alpha 1): N*N x N texels, rows top to bottom.</summary>
    public static ushort[] ToStrip(int size, float[] rgb)
    {
        int width = size * size;
        var strip = new ushort[width * size * 4];
        ushort one = BitConverter.HalfToUInt16Bits((Half)1f);
        for (int b = 0; b < size; b++)
            for (int g = 0; g < size; g++)
                for (int r = 0; r < size; r++)
                {
                    int src = (r + size * (g + size * b)) * 3;
                    int dst = (g * width + b * size + r) * 4;
                    strip[dst] = BitConverter.HalfToUInt16Bits((Half)rgb[src]);
                    strip[dst + 1] = BitConverter.HalfToUInt16Bits((Half)rgb[src + 1]);
                    strip[dst + 2] = BitConverter.HalfToUInt16Bits((Half)rgb[src + 2]);
                    strip[dst + 3] = one;
                }
        return strip;
    }

    /// <summary>The lookup SpLutAt does on the GPU (bilinear inside one slice, blended on blue), reading the STRIP the way the GPU does: for the self test.</summary>
    public static (float R, float G, float B) SampleStrip(int size, ushort[] strip, float r, float g, float b)
    {
        int width = size * size;
        float n1 = size - 1;
        float fr = Math.Clamp(r, 0f, 1f) * n1, fg = Math.Clamp(g, 0f, 1f) * n1, fb = Math.Clamp(b, 0f, 1f) * n1;
        int b0 = (int)MathF.Floor(fb), b1 = Math.Min(b0 + 1, size - 1);
        float tb = fb - b0;
        int r0 = (int)MathF.Floor(fr), g0 = (int)MathF.Floor(fg);
        int r1 = Math.Min(r0 + 1, size - 1), g1 = Math.Min(g0 + 1, size - 1);
        float tr = fr - r0, tg = fg - g0;

        float[] Slice(int bi)
        {
            var o = new float[3];
            for (int c = 0; c < 3; c++)
            {
                float T(int ri, int gi) => (float)BitConverter.UInt16BitsToHalf(strip[(gi * width + bi * size + ri) * 4 + c]);
                o[c] = (T(r0, g0) * (1 - tr) + T(r1, g0) * tr) * (1 - tg) + (T(r0, g1) * (1 - tr) + T(r1, g1) * tr) * tg;
            }
            return o;
        }

        float[] s0 = Slice(b0), s1 = Slice(b1);
        return (s0[0] + (s1[0] - s0[0]) * tb, s0[1] + (s1[1] - s0[1]) * tb, s0[2] + (s1[2] - s0[2]) * tb);
    }
}
