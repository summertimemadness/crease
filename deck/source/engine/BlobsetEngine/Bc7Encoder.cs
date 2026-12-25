namespace C26Customizer.BlobsetEngine;

/// <summary>
/// Encodes RGBA pixels to a BC7 (DXGI_FORMAT_BC7_UNORM) DDS with a full mipmap
/// chain — the format Cricket 26 uses for stumps, <c>sponsor_field_*</c> boards
/// and low-res stadium thumbnails.
///
/// **Mode 6 only.** BC7 has eight block modes; mode 6 is the single-subset
/// RGBA one — two 7-bit-per-channel endpoints plus a per-endpoint p-bit, and
/// 4-bit interpolation weights. It is the only mode that carries full-precision
/// alpha, and at 4 bpp it is a strict quality win over BC1 for the signage and
/// logo art we author. The multi-subset modes (1–3) would beat it on blocks
/// with two distinct colour regions; if a future texture needs that, add them
/// here — a decoder reads the mode from the block, so mixing modes later is
/// backward-compatible with anything we ship today.
///
/// As with <see cref="Bc1Encoder"/>, the game never re-encodes: a well-formed
/// BC7 DDS flows through the normal texture-apply path unchanged.
/// </summary>
public static class Bc7Encoder
{
    private const uint DDS_MAGIC   = 0x20534444; // "DDS "
    private const uint FOURCC_DX10 = 0x30315844; // "DX10"
    private const uint DXGI_BC7_UNORM = 98;

    // BC7 4-bit index interpolation weights (D3D spec, aWeight4).
    private static readonly int[] Weights4 =
        { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

    /// <summary>
    /// Builds a complete BC7 DDS (128-byte header + 20-byte DX10 header + mip
    /// chain) from tightly packed RGBA bytes (row-major, 4 bytes/pixel).
    /// </summary>
    public static byte[] EncodeDds(byte[] rgba, int width, int height)
    {
        if (rgba.Length < width * height * 4)
            throw new ArgumentException("RGBA buffer smaller than width*height*4");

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

    // ── Per-level encode (4x4 blocks, 16 bytes each, padded at edges) ────
    private static byte[] EncodeLevel(byte[] rgba, int w, int h)
    {
        int bw = Math.Max(1, (w + 3) / 4);
        int bh = Math.Max(1, (h + 3) / 4);
        var outBytes = new byte[bw * bh * 16];

        // One 4x4 block of RGBA, channel-planar: px[c][i]
        var px = new byte[4][];
        for (int c = 0; c < 4; c++) px[c] = new byte[16];

        for (int by = 0; by < bh; by++)
        for (int bx = 0; bx < bw; bx++)
        {
            for (int py = 0; py < 4; py++)
            for (int pxi = 0; pxi < 4; pxi++)
            {
                int sx = Math.Min(bx * 4 + pxi, w - 1);
                int sy = Math.Min(by * 4 + py, h - 1);
                int idx = (sy * w + sx) * 4;
                int k = py * 4 + pxi;
                px[0][k] = rgba[idx];
                px[1][k] = rgba[idx + 1];
                px[2][k] = rgba[idx + 2];
                px[3][k] = rgba[idx + 3];
            }
            EncodeBlock(px, outBytes, (by * bw + bx) * 16);
        }
        return outBytes;
    }

    /// <summary>
    /// Mode 6 block: 7 mode bits (six 0s then a 1), then R0 R1 G0 G1 B0 B1
    /// A0 A1 at 7 bits each, then p-bits P0 P1, then 16 four-bit indices with
    /// the first one stored in 3 bits (its high bit is implied 0) — 128 bits.
    /// </summary>
    private static void EncodeBlock(byte[][] px, byte[] dst, int o)
    {
        // ── Initial endpoint axis ────────────────────────────────────────
        // A per-channel bounding box only fits blocks whose colours vary along
        // a single direction. Anything spreading two ways (a gradient in x and
        // y, an edge between two hues) has its bbox corners well off the data,
        // and interpolating between them blurs the whole block. So fit the
        // dominant axis of the block instead, seeded by the bbox diagonal.
        Span<double> e0f = stackalloc double[4];
        Span<double> e1f = stackalloc double[4];
        FitAxis(px, e0f, e1f);

        int bestErr = int.MaxValue, bestP0 = 0, bestP1 = 0;
        Span<int> bestE0 = stackalloc int[4];
        Span<int> bestE1 = stackalloc int[4];
        Span<byte> bestIdx = stackalloc byte[16];

        Span<int> e0 = stackalloc int[4];
        Span<int> e1 = stackalloc int[4];
        Span<byte> idx = stackalloc byte[16];

        // Two passes: fit indices to the current endpoints, then least-squares
        // refit the endpoints to those indices and try again. The best result
        // across every trial wins, so a pass can never make the block worse.
        for (int pass = 0; pass < 2; pass++)
        {
            // The p-bit is the low bit of each reconstructed endpoint, so the
            // two endpoints can only land on values sharing that parity. Try
            // all four (P0,P1) pairs and keep the lowest-error fit.
            for (int p0 = 0; p0 < 2; p0++)
            for (int p1 = 0; p1 < 2; p1++)
            {
                for (int c = 0; c < 4; c++)
                {
                    e0[c] = Quantise7((int)Math.Round(e0f[c]), p0);
                    e1[c] = Quantise7((int)Math.Round(e1f[c]), p1);
                }

                int err = AssignIndices(px, e0, e1, idx);
                if (err < bestErr)
                {
                    bestErr = err; bestP0 = p0; bestP1 = p1;
                    e0.CopyTo(bestE0); e1.CopyTo(bestE1); idx.CopyTo(bestIdx);
                }
            }

            if (bestErr == 0) break;
            if (pass == 0 && !RefitEndpoints(px, bestIdx, e0f, e1f)) break;
        }

        // Anchor constraint: pixel 0's index is stored in 3 bits, so it must be
        // <= 7. Swapping the endpoints and inverting every index is a lossless
        // transform of the same block, so this never costs quality.
        if (bestIdx[0] > 7)
        {
            for (int c = 0; c < 4; c++) (bestE0[c], bestE1[c]) = (bestE1[c], bestE0[c]);
            (bestP0, bestP1) = (bestP1, bestP0);
            for (int i = 0; i < 16; i++) bestIdx[i] = (byte)(15 - bestIdx[i]);
        }

        // ── Pack, LSB-first from bit 0 of dst[o] ─────────────────────────
        var writer = new BitWriter(dst, o);
        writer.Write(1u << 6, 7);                          // mode 6: 0000001b
        for (int c = 0; c < 4; c++)
        {
            writer.Write((uint)(bestE0[c] >> 1), 7);        // endpoint 0 channel c
            writer.Write((uint)(bestE1[c] >> 1), 7);        // endpoint 1 channel c
        }
        writer.Write((uint)bestP0, 1);
        writer.Write((uint)bestP1, 1);
        writer.Write(bestIdx[0], 3);                       // anchor: high bit implied
        for (int i = 1; i < 16; i++) writer.Write(bestIdx[i], 4);
    }

    /// <summary>
    /// Picks the closest of the 16 interpolated colours for each pixel and
    /// returns the total squared error for the block.
    /// </summary>
    private static int AssignIndices(byte[][] px, Span<int> e0, Span<int> e1, Span<byte> idx)
    {
        // Palette: 16 entries x 4 channels, interpolated the way the GPU will.
        Span<int> pal = stackalloc int[16 * 4];
        for (int p = 0; p < 16; p++)
        {
            int wgt = Weights4[p];
            for (int c = 0; c < 4; c++)
                pal[p * 4 + c] = ((64 - wgt) * e0[c] + wgt * e1[c] + 32) >> 6;
        }

        int total = 0;
        for (int i = 0; i < 16; i++)
        {
            int best = 0, bestErr = int.MaxValue;
            for (int p = 0; p < 16; p++)
            {
                int err = 0;
                for (int c = 0; c < 4; c++)
                {
                    int d = px[c][i] - pal[p * 4 + c];
                    err += d * d;
                }
                if (err < bestErr) { bestErr = err; best = p; }
            }
            idx[i] = (byte)best;
            total += bestErr;
        }
        return total;
    }

    /// <summary>
    /// Picks the block's dominant colour axis by power iteration on the 4-channel
    /// covariance (never materialised — each step is just "project onto the
    /// current guess, accumulate"), then returns the extreme projections as the
    /// two endpoints. Falls back to the mean for a flat block.
    /// </summary>
    private static void FitAxis(byte[][] px, Span<double> e0, Span<double> e1)
    {
        Span<double> mean = stackalloc double[4];
        for (int c = 0; c < 4; c++)
        {
            double s = 0;
            for (int i = 0; i < 16; i++) s += px[c][i];
            mean[c] = s / 16.0;
        }

        // Seed with the bounding-box diagonal — already the right answer for
        // single-axis blocks, and a good starting guess for the rest.
        Span<double> axis = stackalloc double[4];
        for (int c = 0; c < 4; c++)
        {
            int mn = 255, mx = 0;
            for (int i = 0; i < 16; i++)
            {
                if (px[c][i] < mn) mn = px[c][i];
                if (px[c][i] > mx) mx = px[c][i];
            }
            axis[c] = mx - mn;
        }

        Span<double> next = stackalloc double[4];
        for (int iter = 0; iter < 8; iter++)
        {
            next.Clear();
            for (int i = 0; i < 16; i++)
            {
                double dot = 0;
                for (int c = 0; c < 4; c++) dot += (px[c][i] - mean[c]) * axis[c];
                for (int c = 0; c < 4; c++) next[c] += dot * (px[c][i] - mean[c]);
            }

            double len = 0;
            for (int c = 0; c < 4; c++) len += next[c] * next[c];
            if (len < 1e-12) break;   // flat block, or axis collapsed
            len = Math.Sqrt(len);
            for (int c = 0; c < 4; c++) axis[c] = next[c] / len;
        }

        double axisLen = 0;
        for (int c = 0; c < 4; c++) axisLen += axis[c] * axis[c];
        if (axisLen < 1e-12)
        {
            mean.CopyTo(e0); mean.CopyTo(e1);
            return;
        }
        axisLen = Math.Sqrt(axisLen);
        for (int c = 0; c < 4; c++) axis[c] /= axisLen;

        double tMin = double.MaxValue, tMax = double.MinValue;
        for (int i = 0; i < 16; i++)
        {
            double t = 0;
            for (int c = 0; c < 4; c++) t += (px[c][i] - mean[c]) * axis[c];
            if (t < tMin) tMin = t;
            if (t > tMax) tMax = t;
        }

        for (int c = 0; c < 4; c++)
        {
            e0[c] = Math.Clamp(mean[c] + tMin * axis[c], 0, 255);
            e1[c] = Math.Clamp(mean[c] + tMax * axis[c], 0, 255);
        }
    }

    /// <summary>
    /// With the indices fixed, the endpoints that minimise squared error follow
    /// in closed form: each pixel is a known blend <c>e0*(1-w) + e1*w</c>, so
    /// per channel it's a 2x2 least-squares solve. Returns false if the system
    /// is degenerate (every pixel on the same index — nothing to solve).
    /// </summary>
    private static bool RefitEndpoints(byte[][] px, Span<byte> idx, Span<double> e0, Span<double> e1)
    {
        double a = 0, b = 0, c2 = 0;
        for (int i = 0; i < 16; i++)
        {
            double w = Weights4[idx[i]] / 64.0, u = 1.0 - w;
            a += u * u; b += u * w; c2 += w * w;
        }

        double det = a * c2 - b * b;
        if (Math.Abs(det) < 1e-9) return false;

        for (int c = 0; c < 4; c++)
        {
            double d0 = 0, d1 = 0;
            for (int i = 0; i < 16; i++)
            {
                double w = Weights4[idx[i]] / 64.0, u = 1.0 - w;
                d0 += px[c][i] * u; d1 += px[c][i] * w;
            }
            e0[c] = Math.Clamp((c2 * d0 - b * d1) / det, 0, 255);
            e1[c] = Math.Clamp((a * d1 - b * d0) / det, 0, 255);
        }
        return true;
    }

    // Nearest 8-bit endpoint of the form (q7 << 1) | p, for a fixed p-bit.
    private static int Quantise7(int value, int pBit)
    {
        int q = (value - pBit + 1) >> 1;
        if (q < 0) q = 0; else if (q > 127) q = 127;
        return (q << 1) | pBit;
    }

    /// <summary>Little-endian, LSB-first bit packer over a 16-byte block.</summary>
    private ref struct BitWriter
    {
        private readonly byte[] _dst;
        private readonly int _base;
        private int _bit;

        public BitWriter(byte[] dst, int baseOffset)
        {
            _dst = dst; _base = baseOffset; _bit = 0;
        }

        public void Write(uint value, int bits)
        {
            for (int i = 0; i < bits; i++, _bit++)
                if (((value >> i) & 1) != 0)
                    _dst[_base + (_bit >> 3)] |= (byte)(1 << (_bit & 7));
        }
    }

    // Box-filter downsample RGBA (halving each step) — same as Bc1Encoder.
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

    /// <summary>
    /// BC7 needs the DX10 extension header (dxgiFormat carries the format —
    /// there is no legacy fourCC for it), so this is 148 bytes, not 128.
    /// </summary>
    private static byte[] BuildHeader(int width, int height, int mipCount)
    {
        var h = new byte[148];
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
        U32(20, (uint)(Math.Max(1, (width + 3) / 4) * Math.Max(1, (height + 3) / 4) * 16)); // linear size
        U32(24, 1);                                // dwDepth — the game writes 1
        U32(28, (uint)mipCount);
        U32(76, 32);                               // ddspf.dwSize
        U32(80, 0x4);                              // DDPF_FOURCC
        U32(84, FOURCC_DX10);
        U32(108, 0x1000 | 0x400000 | 0x8);         // TEXTURE | MIPMAP | COMPLEX

        // DDS_HEADER_DXT10
        U32(128, DXGI_BC7_UNORM);
        U32(132, 3);                               // D3D10_RESOURCE_DIMENSION_TEXTURE2D
        U32(136, 0);                               // miscFlag
        U32(140, 1);                               // arraySize
        U32(144, 1);                               // miscFlags2 — DDS_ALPHA_MODE_STRAIGHT
        return h;
    }
}
