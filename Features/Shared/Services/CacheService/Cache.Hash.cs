namespace SparkyEdit.Features;

using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text;

/// <summary>
/// The two ids a cached file has. Both are BLAKE2b with a 16-byte digest, exactly like the old Python generator, so every file
/// keeps the id (and so the metadata file and artifacts) it already has in an existing cache.
/// </summary>
internal static class CacheHash
{
    /// <summary>Id of this specific file on disk: its full path and size. Names the file's own metadata JSON.</summary>
    public static string FileId(string canonicalPath, long size)
        => Blake2b128(Encoding.UTF8.GetBytes(canonicalPath + "_" + size.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>Id of the content: size + first / middle / last 64 KB. Shared by all copies of the same media.</summary>
    public static string ContentHash(string path)
    {
        const int chunk = 64 * 1024;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        long size = stream.Length;

        using var data = new MemoryStream();
        byte[] sizeText = Encoding.ASCII.GetBytes(size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        data.Write(sizeText, 0, sizeText.Length);

        byte[] buffer = new byte[chunk];
        void AppendFrom(long position)
        {
            stream.Position = position;
            int total = 0;
            while (total < chunk)
            {
                int n = stream.Read(buffer, total, chunk - total);
                if (n <= 0)
                    break;
                total += n;
            }
            data.Write(buffer, 0, total);
        }

        AppendFrom(0);
        if (size > chunk * 2L)
            AppendFrom(size / 2);
        if (size > chunk)
            AppendFrom(Math.Max(0, size - chunk));

        return Blake2b128(data.ToArray());
    }

    // ---------------------------------------------------------------------------------------------------------------
    // BLAKE2b (RFC 7693), unkeyed, 16-byte digest, lowercase hex. .NET has no built-in BLAKE2b.
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly ulong[] IV =
    {
        0x6a09e667f3bcc908UL, 0xbb67ae8584caa73bUL, 0x3c6ef372fe94f82bUL, 0xa54ff53a5f1d36f1UL,
        0x510e527fade682d1UL, 0x9b05688c2b3e6c1fUL, 0x1f83d9abfb41bd6bUL, 0x5be0cd19137e2179UL,
    };

    private static readonly byte[][] Sigma =
    {
        new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
        new byte[] { 14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3 },
        new byte[] { 11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4 },
        new byte[] { 7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8 },
        new byte[] { 9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13 },
        new byte[] { 2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9 },
        new byte[] { 12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11 },
        new byte[] { 13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10 },
        new byte[] { 6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5 },
        new byte[] { 10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0 },
    };

    private const int DigestLength = 16;
    private const int BlockLength = 128;

    public static string Blake2b128(byte[] data)
    {
        ulong[] h = (ulong[])IV.Clone();
        h[0] ^= 0x01010000UL ^ DigestLength; // parameter block: digest length, no key, fanout 1, depth 1

        int blocks = Math.Max(1, (data.Length + BlockLength - 1) / BlockLength);
        byte[] block = new byte[BlockLength];
        ulong counter = 0;

        for (int i = 0; i < blocks; i++)
        {
            bool last = i == blocks - 1;
            int offset = i * BlockLength;
            int length = Math.Min(BlockLength, data.Length - offset);

            Array.Clear(block, 0, BlockLength);
            if (length > 0)
                Buffer.BlockCopy(data, offset, block, 0, length);

            counter += (ulong)length;
            Compress(h, block, counter, last);
        }

        byte[] digest = new byte[64];
        for (int i = 0; i < 8; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(digest.AsSpan(i * 8, 8), h[i]);
        return Convert.ToHexString(digest, 0, DigestLength).ToLowerInvariant();
    }

    private static void Compress(ulong[] h, byte[] block, ulong counter, bool last)
    {
        ulong[] m = new ulong[16];
        for (int i = 0; i < 16; i++)
            m[i] = BinaryPrimitives.ReadUInt64LittleEndian(block.AsSpan(i * 8, 8));

        ulong[] v = new ulong[16];
        for (int i = 0; i < 8; i++)
        {
            v[i] = h[i];
            v[i + 8] = IV[i];
        }
        v[12] ^= counter;
        if (last)
            v[14] = ~v[14];

        for (int round = 0; round < 12; round++)
        {
            byte[] s = Sigma[round % 10];
            Mix(v, 0, 4, 8, 12, m[s[0]], m[s[1]]);
            Mix(v, 1, 5, 9, 13, m[s[2]], m[s[3]]);
            Mix(v, 2, 6, 10, 14, m[s[4]], m[s[5]]);
            Mix(v, 3, 7, 11, 15, m[s[6]], m[s[7]]);
            Mix(v, 0, 5, 10, 15, m[s[8]], m[s[9]]);
            Mix(v, 1, 6, 11, 12, m[s[10]], m[s[11]]);
            Mix(v, 2, 7, 8, 13, m[s[12]], m[s[13]]);
            Mix(v, 3, 4, 9, 14, m[s[14]], m[s[15]]);
        }

        for (int i = 0; i < 8; i++)
            h[i] ^= v[i] ^ v[i + 8];
    }

    private static void Mix(ulong[] v, int a, int b, int c, int d, ulong x, ulong y)
    {
        v[a] = unchecked(v[a] + v[b] + x);
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 32);
        v[c] = unchecked(v[c] + v[d]);
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 24);
        v[a] = unchecked(v[a] + v[b] + y);
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] = unchecked(v[c] + v[d]);
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 63);
    }
}
