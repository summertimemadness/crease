using System.Text;

namespace C26Customizer.BlobsetEngine;

/// <summary>
/// Encodes RGBA pixels to a BC1 (DXT1) DDS with a full mipmap chain — the
/// format Cricket 26 uses for boundary ad boards and many field textures.
/// Bounding-box endpoint selection: fast, and plenty for signage/logos.
/// The game's own injector never re-encodes, so a well-formed DXT1 DDS here
/// flows through the normal texture-apply path unchanged.
/// </summary>
public static class Bc1Encoder
{
    // DDS header constants
    private const uint DDS_MAGIC   = 0x20534444; // "DDS "
    private const uint FOURCC_DXT1 = 0x31545844; // "DXT1"

    /// <summary>
    /// Builds a complete DXT1 DDS (128-byte header + mip chain) from tightly
    /// packed RGBA bytes (row-major, 4 bytes/pixel, R,G,B,A order).
    /// </summary>
    public static byte[] EncodeDds(byte[] rgba, int width, int height)
    {
        if (rgba.Length < width * height * 4)
            throw new ArgumentException("RGBA buffer smaller than width*height*4");

        // Build the mip chain in RGBA, encoding each level to BC1.
        using var body = new MemoryStream();
        byte[] level = rgba;
        int w = width, h = height, mipCount = 0;
        while (true)
        {
            byte[] block = EncodeLevel(level, w, h);
            body.Write(block, 0, block.Length);
            mipCount++;

            if (w == 1 && h == 1) break;
            int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
            level = Downsample(level, w, h, nw, nh);
            w = nw; h = nh;
        }

        byte[] header = BuildHeader(width, height, mipCount);
        var outBytes = new byte[header.Length + (int)body.Length];
        Array.Copy(header, outBytes, header.Length);
        body.GetBuffer().AsSpan(0, (int)body.Length).CopyTo(outBytes.AsSpan(header.Length));
        return outBytes;
    }

    // ── Per-level BC1 encode (4x4 blocks, padded at edges) ──────────────
    private static byte[] EncodeLevel(byte[] rgba, int w, int h)
    {
        int bw = Math.Max(1, (w + 3) / 4);
        int bh = Math.Max(1, (h + 3) / 4);
        var outBytes = new byte[bw * bh * 8];
        int o = 0;

        Span<byte> r = stackalloc byte[16];
        Span<byte> g = stackalloc byte[16];
        Span<byte> b = stackalloc byte[16];

        for (int by = 0; by < bh; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            // Gather the 4x4 block, clamping reads at the texture edge
            for (int py = 0; py < 4; py++)
            for (int px = 0; px < 4; px++)
            {
                int sx = Math.Min(bx * 4 + px, w - 1);
                int sy = Math.Min(by * 4 + py, h - 1);
                int idx = (sy * w + sx) * 4;
                int k = py * 4 + px;
                r[k] = rgba[idx]; g[k] = rgba[idx + 1]; b[k] = rgba[idx + 2];
            }
            EncodeBlock(r, g, b, outBytes, o);
            o += 8;
        }
        return outBytes;
    }

    private static void EncodeBlock(Span<byte> r, Span<byte> g, Span<byte> b, byte[] dst, int o)
    {
        // Bounding-box endpoints in RGB
        int rMin = 255, gMin = 255, bMin = 255, rMax = 0, gMax = 0, bMax = 0;
        for (int i = 0; i < 16; i++)
        {
            rMin = Math.Min(rMin, r[i]); gMin = Math.Min(gMin, g[i]); bMin = Math.Min(bMin, b[i]);
            rMax = Math.Max(rMax, r[i]); gMax = Math.Max(gMax, g[i]); bMax = Math.Max(bMax, b[i]);
        }

        ushort c0 = Pack565(rMax, gMax, bMax);
        ushort c1 = Pack565(rMin, gMin, bMin);

        // 4-colour opaque mode requires c0 > c1; if equal, flat block
        if (c0 < c1) (c0, c1) = (c1, c0);

        // Reconstruct the 4-colour palette exactly as the GPU will
        (int pr0, int pg0, int pb0) = Unpack565(c0);
        (int pr1, int pg1, int pb1) = Unpack565(c1);
        Span<int> palR = stackalloc int[4];
        Span<int> palG = stackalloc int[4];
        Span<int> palB = stackalloc int[4];
        palR[0] = pr0; palG[0] = pg0; palB[0] = pb0;
        palR[1] = pr1; palG[1] = pg1; palB[1] = pb1;
        palR[2] = (2 * pr0 + pr1) / 3; palG[2] = (2 * pg0 + pg1) / 3; palB[2] = (2 * pb0 + pb1) / 3;
        palR[3] = (pr0 + 2 * pr1) / 3; palG[3] = (pg0 + 2 * pg1) / 3; palB[3] = (pb0 + 2 * pb1) / 3;

        uint indices = 0;
        for (int i = 0; i < 16; i++)
        {
            int best = 0, bestErr = int.MaxValue;
            for (int p = 0; p < 4; p++)
            {
                int dr = r[i] - palR[p], dg = g[i] - palG[p], db = b[i] - palB[p];
                int err = dr * dr + dg * dg + db * db;
                if (err < bestErr) { bestErr = err; best = p; }
            }
            indices |= (uint)best << (i * 2);
        }

        dst[o]     = (byte)(c0 & 0xFF);       dst[o + 1] = (byte)(c0 >> 8);
        dst[o + 2] = (byte)(c1 & 0xFF);       dst[o + 3] = (byte)(c1 >> 8);
        dst[o + 4] = (byte)(indices & 0xFF);  dst[o + 5] = (byte)((indices >> 8) & 0xFF);
        dst[o + 6] = (byte)((indices >> 16) & 0xFF); dst[o + 7] = (byte)((indices >> 24) & 0xFF);
    }

    private static ushort Pack565(int r, int g, int b)
        => (ushort)(((r * 31 + 127) / 255 << 11) | ((g * 63 + 127) / 255 << 5) | (b * 31 + 127) / 255);

    private static (int, int, int) Unpack565(ushort c)
    {
        int r5 = (c >> 11) & 0x1F, g6 = (c >> 5) & 0x3F, b5 = c & 0x1F;
        return ((r5 * 255 + 15) / 31, (g6 * 255 + 31) / 63, (b5 * 255 + 15) / 31);
    }

    // Box-filter downsample RGBA by arbitrary target size (halving each step)
    private static byte[] Downsample(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        for (int x = 0; x < dw; x++)
        {
            int x0 = x * sw / dw, x1 = Math.Min(sw - 1, x0 + 1);
            int y0 = y * sh / dh, y1 = Math.Min(sh - 1, y0 + 1);
            for (int c = 0; c < 4; c++)
            {
                int s = src[(y0 * sw + x0) * 4 + c] + src[(y0 * sw + x1) * 4 + c]
                      + src[(y1 * sw + x0) * 4 + c] + src[(y1 * sw + x1) * 4 + c];
                dst[(y * dw + x) * 4 + c] = (byte)(s / 4);
            }
        }
        return dst;
    }

    private static byte[] BuildHeader(int width, int height, int mipCount)
    {
        var h = new byte[128];
        void U32(int off, uint v)
        {
            h[off] = (byte)v; h[off + 1] = (byte)(v >> 8);
            h[off + 2] = (byte)(v >> 16); h[off + 3] = (byte)(v >> 24);
        }

        U32(0, DDS_MAGIC);
        U32(4, 124);                               // dwSize
        U32(8, 0x1 | 0x2 | 0x4 | 0x1000 | 0x20000 | 0x80000); // caps|h|w|pf|mip|linearsize
        U32(12, (uint)height);
        U32(16, (uint)width);
        U32(20, (uint)(Math.Max(1, (width + 3) / 4) * Math.Max(1, (height + 3) / 4) * 8)); // linear size
        U32(28, (uint)mipCount);
        U32(76, 32);                               // ddspf.dwSize
        U32(80, 0x4);                              // DDPF_FOURCC
        U32(84, FOURCC_DXT1);
        U32(108, 0x1000 | 0x400000 | 0x8);         // TEXTURE | MIPMAP | COMPLEX
        return h;
    }
}
