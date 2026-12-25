using System.Security.Cryptography;
using System.Text;
using ZstdSharp;

namespace C26Customizer.BlobsetEngine;

/// <summary>One texture inside a KPXT container, as its directory describes it.</summary>
public sealed record KpxtSlot(
    int Slot, string AssetPath, uint Width, uint Height, uint ImageType,
    uint VramOffset, uint VramSize);

/// <summary>
/// Reads KPXT multi-texture containers and replaces textures inside them.
///
/// <para>
/// <b>Same-size replacement only, and the output stays as close to the game's own
/// file as the edit allows.</b> The main part (directory + names) is copied
/// verbatim, so its header sizes never change. In the vram part every chunk that
/// holds no edited byte is copied through byte-for-byte; only the chunks an edit
/// touches are recompressed. A replacement keeps the original DDS header and mip
/// count (<see cref="FitDds"/>), so every texture keeps its offset and size and
/// the directory needs no rewrite.
/// </para>
///
/// <para>
/// <b>Recompressed chunks must match the game's zstd framing.</b> A first
/// in-game test that re-chunked with one-shot <c>Compressor.Wrap</c> — the call
/// <see cref="TexturePacker"/> uses, which works for mini-TXPKs — hung Cricket 26
/// on its loading screen. The game's own frames declare a 2 MB window (0x58),
/// which only a streaming compressor writes, and chunks zstd cannot shrink are
/// stored raw. Doing both is what rendered. Do not "simplify" this to
/// <c>Wrap</c>.
/// </para>
/// </summary>
public static class KpxtPacker
{
    private const uint ZstdMagic = 0xFD2FB528;
    private const int CompressionLevel = 3;
    private static readonly byte[] Magic = "KPXT"u8.ToArray();

    // ── Reading ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The container's decompressed main part, or null when the entry is not a
    /// KPXT. Tries the header's compression claim and then the other reading,
    /// for the same reason <see cref="TextureExtractor"/> does: the claim and the
    /// bytes on disk can disagree after a game update.
    /// </summary>
    public static byte[]? TryReadMain(string file, uint mainComp, uint mainUncomp)
    {
        if (mainComp < 8 || mainComp > 64 * 1024 * 1024) return null;
        byte[] raw;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < mainComp) return null;
            raw = new byte[mainComp];
            fs.ReadExactly(raw);
        }
        catch { return null; }

        bool claimed = mainComp != mainUncomp;
        return DecodeMain(raw, claimed) ?? DecodeMain(raw, !claimed);
    }

    private static byte[]? DecodeMain(byte[] raw, bool compressed) =>
        Decode(raw, compressed) is byte[] main && ParseDirectory(main) is not null ? main : null;

    /// <summary>A stored main part, unpacked when it is chunk-compressed. Null when it does not read as claimed.</summary>
    internal static byte[]? Decode(byte[] raw, bool compressed)
    {
        try
        {
            byte[] main;
            if (!compressed) main = raw;
            else
            {
                using var ms = new MemoryStream();
                int pos = 0;
                using var dec = new Decompressor();
                while (pos + 4 <= raw.Length)
                {
                    int total = BitConverter.ToInt32(raw, pos);
                    if (total < 4 || pos + total > raw.Length) return null;
                    ms.Write(Unchunk(dec, raw.AsSpan(pos + 4, total - 4)));
                    pos += total;
                }
                if (pos != raw.Length) return null;
                main = ms.ToArray();
            }
            return main;
        }
        catch { return null; }
    }

    /// <summary>
    /// Identity of a container's contents: MD5 of its decompressed main part,
    /// lowercase hex. The main part lists every texture's name, size and place,
    /// and is identical across the byte-identical copies the game ships once per
    /// stadium — so one hash names the whole duplicate group, and survives a game
    /// patch that moves entries around. Pack Studio computes the same value.
    /// </summary>
    public static string ContentId(byte[] main) =>
        Convert.ToHexString(MD5.HashData(main)).ToLowerInvariant();

    public static List<KpxtSlot>? ParseDirectory(byte[] main)
    {
        if (main.Length < 8 || !main.AsSpan(0, 4).SequenceEqual(Magic)) return null;
        int count = BitConverter.ToInt32(main, 4);
        if (count <= 0 || 8 + (long)count * 16 > main.Length) return null;

        var slots = new List<KpxtSlot>(count);
        for (int r = 0; r < count; r++)
        {
            int rec = 8 + r * 16;
            int descOff = BitConverter.ToInt32(main, rec);
            int descLen = BitConverter.ToInt32(main, rec + 4);
            uint vramOff = BitConverter.ToUInt32(main, rec + 8);
            uint vramSize = BitConverter.ToUInt32(main, rec + 12);
            if (descOff < 0 || descLen < 21 || (long)descOff + descLen > main.Length) return null;

            int nameEnd = Array.IndexOf(main, (byte)0, descOff + 20);
            if (nameEnd < 0 || nameEnd > descOff + descLen) return null;
            string name = Encoding.ASCII.GetString(main, descOff + 20, nameEnd - (descOff + 20));

            slots.Add(new KpxtSlot(r, name.Replace('\\', '/'),
                BitConverter.ToUInt32(main, descOff), BitConverter.ToUInt32(main, descOff + 4),
                BitConverter.ToUInt32(main, descOff + 8), vramOff, vramSize));
        }
        return slots;
    }

    // ── Replacing ────────────────────────────────────────────────────────────

    /// <summary>One texture to replace, by its asset path inside the container.</summary>
    public sealed record Edit(string AssetPath, byte[] Dds, string? OrigMd5);

    /// <summary>
    /// Writes <paramref name="outFile"/>: <paramref name="baseFile"/> with the
    /// edited textures replaced. <paramref name="mainComp"/>,
    /// <paramref name="mainUncomp"/> and <paramref name="vramUncomp"/> describe
    /// the base file and are unchanged by any edit this makes, so the current
    /// header's values are valid even when the base is a backup of an entry that
    /// is modded right now. Returns the header sizes for the new file.
    /// </summary>
    /// <exception cref="KpxtMismatchException">
    /// The container does not hold what the pack was made against: a texture is
    /// missing, or its original bytes no longer match the pack's fingerprint.
    /// </exception>
    public static HeaderSizes Repack(
        string baseFile, int mainComp, int mainUncomp, int vramUncomp,
        IReadOnlyList<Edit> edits, string outFile, List<KpxtMismatchException>? differing = null)
    {
        using var input = new FileStream(baseFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        long vramComp = input.Length - mainComp;
        if (mainComp <= 0 || vramComp <= 0)
            throw new InvalidDataException("This game file is not a texture container.");

        byte[] rawMain = new byte[mainComp];
        input.ReadExactly(rawMain);
        byte[] main = DecodeMain(rawMain, mainComp != mainUncomp) ?? DecodeMain(rawMain, mainComp == mainUncomp)
            ?? throw new InvalidDataException("This game file is not a texture container.");
        var slots = ParseDirectory(main)!;

        // ── Resolve every edit to a slot before reading any pixels ──
        // Edits naming the same asset path are ALTERNATIVES for one slot (only a
        // relocated pack passes them: one per container the pack was made
        // against); the one whose fingerprint matches the original is used. A
        // pack applied by its own container ids never has two (PreparePreset
        // refuses a path twice per container), so this is the old one-edit path.
        var targets = new List<(KpxtSlot Slot, Edit Edit)>();
        var alternatives = new Dictionary<int, List<Edit>>();
        foreach (var byPath in edits.GroupBy(e => e.AssetPath, StringComparer.OrdinalIgnoreCase))
        {
            var edit = byPath.First();
            var hits = slots.Where(s => string.Equals(s.AssetPath, edit.AssetPath, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0)
                throw new KpxtMismatchException($"{Leaf(edit.AssetPath)} is no longer in this part of the game.") { AssetPath = edit.AssetPath };
            if (hits.Count > 1)
                throw new InvalidDataException($"{Leaf(edit.AssetPath)} appears more than once in one game file; it cannot be replaced safely.");
            if ((long)hits[0].VramOffset + hits[0].VramSize > vramUncomp)
                throw new InvalidDataException("This texture container's directory does not fit its data.");
            targets.Add((hits[0], edit));
            alternatives[hits[0].Slot] = byPath.ToList();
        }
        if (targets.Count == 0) throw new ArgumentException("No textures to replace.");

        bool chunked = vramComp != vramUncomp || !IsRawVram(input, mainComp, vramComp, vramUncomp);
        long lastEnd = targets.Max(t => (long)t.Slot.VramOffset + t.Slot.VramSize);

        // ── Pass 1: read the originals, and learn each chunk's decompressed length ──
        var originals = new Dictionary<int, byte[]>();
        foreach (var t in targets) originals[t.Slot.Slot] = new byte[t.Slot.VramSize];
        var chunks = new List<(long RawPos, int RawTotal, long DecompPos, int DecompLen)>();

        if (chunked)
        {
            using var dec = new Decompressor();
            long rawPos = mainComp, decompPos = 0;
            while (decompPos < lastEnd)
            {
                var (total, payload) = ReadChunk(input, rawPos, mainComp + vramComp);
                byte[] plain = Unchunk(dec, payload);
                chunks.Add((rawPos, total, decompPos, plain.Length));
                foreach (var t in targets) CopyOverlap(plain, decompPos, t.Slot, originals[t.Slot.Slot], toSlot: true);
                rawPos += total;
                decompPos += plain.Length;
            }
        }
        else
        {
            foreach (var t in targets)
            {
                input.Position = mainComp + t.Slot.VramOffset;
                input.ReadExactly(originals[t.Slot.Slot]);
            }
        }

        // ── Verify the originals, then shape each replacement to fit exactly ──
        var replacement = new Dictionary<int, byte[]>();
        foreach (var (slot, first) in targets)
        {
            byte[] orig = originals[slot.Slot];
            string origMd5 = Convert.ToHexString(MD5.HashData(orig));
            // No fingerprint is accepted only for a container named by content
            // id: the CLI refuses to relocate an unfingerprinted entry by search.
            var edit = alternatives[slot.Slot].FirstOrDefault(e =>
                e.OrigMd5 is null || string.Equals(origMd5, e.OrigMd5, StringComparison.OrdinalIgnoreCase));
            if (edit is null)
            {
                var mismatch = new KpxtMismatchException($"{Leaf(first.AssetPath)} changed in a game update.")
                {
                    AssetPath = first.AssetPath,
                    FoundMd5 = origMd5.ToLowerInvariant(),
                    ExpectedMd5 = alternatives[slot.Slot].Select(e => e.OrigMd5!.ToLowerInvariant()).Distinct().ToList(),
                };
                // Only on the player's say-so (a different build of the game
                // ships different pixels here): the replacement is still fitted
                // to this original's exact size, format and mips below.
                if (differing is null) throw mismatch;
                differing.Add(mismatch);
                edit = first;
            }
            replacement[slot.Slot] = FitDds(orig, edit.Dds, Leaf(edit.AssetPath));
        }

        long newVramComp = WriteOutput(input, outFile, rawMain, mainComp, vramComp, chunked, chunks, targets, replacement);
        if (newVramComp > int.MaxValue) throw new InvalidDataException("Texture container is too large.");
        var sizes = new HeaderSizes(mainComp, mainUncomp, (int)newVramComp, vramUncomp);

        // Read our own output back before anyone installs it: every edited
        // texture must come out exactly as intended.
        foreach (var t in targets)
            if (!ReadSlot(outFile, sizes, t.Slot).AsSpan().SequenceEqual(replacement[t.Slot.Slot]))
                throw new InvalidDataException($"{Leaf(t.Edit.AssetPath)} did not survive repacking; nothing was changed.");
        return sizes;
    }

    private static long WriteOutput(
        FileStream input, string outFile, byte[] rawMain, int mainComp, long vramComp, bool chunked,
        List<(long RawPos, int RawTotal, long DecompPos, int DecompLen)> chunks,
        List<(KpxtSlot Slot, Edit Edit)> targets, Dictionary<int, byte[]> replacement)
    {
        using var output = new FileStream(outFile, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        output.Write(rawMain);

        long newVramComp;
        if (chunked)
        {
            long written = 0;
            foreach (var (rawPos, rawTotal, decompPos, decompLen) in chunks)
            {
                bool touched = targets.Any(t => Overlaps(decompPos, decompLen, t.Slot));
                if (!touched)
                {
                    CopyRange(input, rawPos, rawTotal, output);
                    written += rawTotal;
                    continue;
                }

                var (_, payload) = ReadChunk(input, rawPos, mainComp + vramComp);
                using var dec = new Decompressor();
                byte[] plain = Unchunk(dec, payload);
                foreach (var t in targets) CopyOverlap(plain, decompPos, t.Slot, replacement[t.Slot.Slot], toSlot: false);

                byte[] frame = GameFrame(plain);
                output.Write(BitConverter.GetBytes(frame.Length + 4));
                output.Write(frame);
                written += frame.Length + 4;
            }

            // Everything after the last edited byte is the game's own chunk stream.
            long tailPos = chunks.Count == 0 ? mainComp : chunks[^1].RawPos + chunks[^1].RawTotal;
            long tail = mainComp + vramComp - tailPos;
            CopyRange(input, tailPos, tail, output);
            newVramComp = written + tail;
        }
        else
        {
            CopyRange(input, mainComp, vramComp, output);
            foreach (var t in targets)
            {
                output.Position = mainComp + t.Slot.VramOffset;
                output.Write(replacement[t.Slot.Slot]);
            }
            newVramComp = vramComp;
        }
        output.Flush(flushToDisk: true);
        return newVramComp;
    }

    /// <summary>
    /// Reads back the textures <see cref="Repack"/> wrote, from the file itself.
    /// Used to prove an output before it goes anywhere near the game.
    /// </summary>
    public static byte[] ReadSlot(string file, HeaderSizes sizes, KpxtSlot slot)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        long end = (long)sizes.MainComp + sizes.VramComp;
        byte[] result = new byte[slot.VramSize];
        if (sizes.VramComp == sizes.VramUncomp && IsRawVram(input, sizes.MainComp, sizes.VramComp, sizes.VramUncomp))
        {
            input.Position = sizes.MainComp + slot.VramOffset;
            input.ReadExactly(result);
            return result;
        }

        using var dec = new Decompressor();
        long rawPos = sizes.MainComp, decompPos = 0, need = (long)slot.VramOffset + slot.VramSize;
        while (decompPos < need)
        {
            var (total, payload) = ReadChunk(input, rawPos, end);
            byte[] plain = Unchunk(dec, payload);
            CopyOverlap(plain, decompPos, slot, result, toSlot: true);
            rawPos += total;
            decompPos += plain.Length;
        }
        return result;
    }

    // ── DDS fitting ──────────────────────────────────────────────────────────

    // Bc5: the game's normal maps (`_nrm`, DX10 dxgi 83: 2,005 of its 2,006
    // distinct ones, surveyed 2026-11-10). Two BC4 channels, 16 bytes a block.
    // Rgba16F: half-float colour, one texture of the particle container. Copied as
    // it is, never converted, so a replacement must bring every mip.
    private enum PixelKind { Unsupported, Bc1, Bc7, Rgba32, Bc5, Rgba16F }

    private sealed record DdsInfo(PixelKind Kind, int Width, int Height, int Mips, int HeaderLen, uint[] Masks);

    /// <summary>
    /// Shapes a replacement DDS into exactly the original's byte layout: the
    /// ORIGINAL header, followed by the new image's first N mip levels, N being
    /// the original's count. Whatever wrote the replacement — our encoders write
    /// full chains and their own header variant — the game sees the header it
    /// shipped and a payload of the length it expects, which is what lets every
    /// other texture keep its offset. Uncompressed art whose replacement has no
    /// mips gets them generated here.
    /// </summary>
    public static byte[] FitDds(byte[] original, byte[] replacement, string label = "texture")
    {
        var o = Describe(original) ?? throw new InvalidDataException($"{label}: the game's copy is not a texture this tool can replace.");
        var n = Describe(replacement) ?? throw new InvalidDataException($"{label}: the replacement is not a readable DDS image.");
        if (o.Kind == PixelKind.Unsupported)
            throw new InvalidDataException($"{label} uses an image format this tool cannot write.");
        if (n.Kind != o.Kind)
            throw new InvalidDataException($"{label}: the replacement is {n.Kind} but the game's texture is {o.Kind}.");
        if (n.Width != o.Width || n.Height != o.Height)
            throw new InvalidDataException($"{label} must stay {o.Width}×{o.Height}, but the replacement is {n.Width}×{n.Height}.");

        long origPayload = MipBytes(o, o.Mips);
        if (o.HeaderLen + origPayload != original.Length)
            throw new InvalidDataException($"{label}: the game's copy has a layout this tool does not recognise.");

        var levels = new List<byte[]>();
        int pos = n.HeaderLen;
        for (int m = 0; m < Math.Min(n.Mips, o.Mips); m++)
        {
            int len = (int)LevelBytes(n, m);
            if (pos + len > replacement.Length)
                throw new InvalidDataException($"{label}: the replacement image is truncated.");
            levels.Add(replacement.AsSpan(pos, len).ToArray());
            pos += len;
        }

        if (o.Kind == PixelKind.Rgba32)
        {
            // Channel order is whatever each file's masks say it is.
            for (int m = 0; m < levels.Count; m++) levels[m] = Remask(levels[m], n.Masks, o.Masks);
            while (levels.Count < o.Mips)
            {
                int m = levels.Count;
                levels.Add(Downsample(levels[m - 1], Math.Max(1, o.Width >> (m - 1)), Math.Max(1, o.Height >> (m - 1)), o.Masks));
            }
        }
        else if (levels.Count < o.Mips)
        {
            throw new InvalidDataException(
                $"{label}: the replacement has {n.Mips} mip level(s) but the game's texture needs {o.Mips}.");
        }

        var result = new byte[original.Length];
        Array.Copy(original, result, o.HeaderLen);
        int at = o.HeaderLen;
        foreach (var l in levels) { Array.Copy(l, 0, result, at, l.Length); at += l.Length; }
        return result;
    }

    private static DdsInfo? Describe(byte[] d)
    {
        if (d.Length < 128 || BitConverter.ToUInt32(d, 0) != 0x20534444) return null;
        int height = BitConverter.ToInt32(d, 12), width = BitConverter.ToInt32(d, 16);
        int mips = Math.Max(1, BitConverter.ToInt32(d, 28));
        uint pfFlags = BitConverter.ToUInt32(d, 80), fourCC = BitConverter.ToUInt32(d, 84);
        uint bits = BitConverter.ToUInt32(d, 88);
        uint caps2 = BitConverter.ToUInt32(d, 112);
        if (width <= 0 || height <= 0 || mips > 16) return null;
        if ((caps2 & 0x200) != 0 || (caps2 & 0x200000) != 0) return new DdsInfo(PixelKind.Unsupported, width, height, mips, 128, Array.Empty<uint>()); // cube / volume

        var masks = new[] { BitConverter.ToUInt32(d, 92), BitConverter.ToUInt32(d, 96), BitConverter.ToUInt32(d, 100), BitConverter.ToUInt32(d, 104) };
        if (fourCC == 0x30315844) // "DX10"
        {
            if (d.Length < 148) return null;
            uint dxgi = BitConverter.ToUInt32(d, 128), dim = BitConverter.ToUInt32(d, 132), arr = BitConverter.ToUInt32(d, 140);
            var kind = (dim != 3 || arr > 1) ? PixelKind.Unsupported : dxgi switch
            {
                70 or 71 or 72 => PixelKind.Bc1,
                97 or 98 or 99 => PixelKind.Bc7,
                82 or 83 => PixelKind.Bc5,   // BC5 typeless / unorm (the signed 84 stays out: the game has none)
                _ => PixelKind.Unsupported,
            };
            return new DdsInfo(kind, width, height, mips, 148, masks);
        }
        if (fourCC == 0x31545844) return new DdsInfo(PixelKind.Bc1, width, height, mips, 128, masks); // "DXT1"
        if (fourCC is 0x32495441 or 0x55354342) return new DdsInfo(PixelKind.Bc5, width, height, mips, 128, masks); // "ATI2", "BC5U"
        if (fourCC == 113) return new DdsInfo(PixelKind.Rgba16F, width, height, mips, 128, masks); // D3DFMT_A16B16G16R16F
        if (fourCC == 0 && (pfFlags & 0x40) != 0 && bits == 32) return new DdsInfo(PixelKind.Rgba32, width, height, mips, 128, masks);
        return new DdsInfo(PixelKind.Unsupported, width, height, mips, 128, masks);
    }

    private static long LevelBytes(DdsInfo i, int level)
    {
        long w = Math.Max(1, i.Width >> level), h = Math.Max(1, i.Height >> level);
        return i.Kind switch
        {
            PixelKind.Bc1 => Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * 8,
            PixelKind.Bc7 or PixelKind.Bc5 => Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * 16,
            PixelKind.Rgba16F => w * h * 8,
            _ => w * h * 4,
        };
    }

    private static long MipBytes(DdsInfo i, int mips)
    {
        long sum = 0;
        for (int m = 0; m < mips; m++) sum += LevelBytes(i, m);
        return sum;
    }

    private static byte[] Remask(byte[] px, uint[] from, uint[] to)
    {
        if (from.AsSpan().SequenceEqual(to)) return px;
        var outp = new byte[px.Length];
        for (int p = 0; p < px.Length; p += 4)
        {
            uint v = BitConverter.ToUInt32(px, p), r = 0;
            for (int c = 0; c < 4; c++)
            {
                if (to[c] == 0) continue;
                uint val = from[c] == 0 ? (c == 3 ? 0xFFu : 0u) : (v & from[c]) >> System.Numerics.BitOperations.TrailingZeroCount(from[c]);
                r |= (val << System.Numerics.BitOperations.TrailingZeroCount(to[c])) & to[c];
            }
            BitConverter.TryWriteBytes(outp.AsSpan(p), r);
        }
        return outp;
    }

    // 2×2 box filter, channel by channel, in the file's own mask layout.
    private static byte[] Downsample(byte[] src, int w, int h, uint[] masks)
    {
        int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
        var dst = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
        for (int x = 0; x < nw; x++)
        {
            for (int b = 0; b < 4; b++)
            {
                int sum = 0, n = 0;
                for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    int sx = Math.Min(w - 1, x * 2 + dx), sy = Math.Min(h - 1, y * 2 + dy);
                    sum += src[(sy * w + sx) * 4 + b]; n++;
                }
                dst[(y * nw + x) * 4 + b] = (byte)((sum + n / 2) / n);
            }
        }
        return dst;
    }

    // ── Chunk stream ─────────────────────────────────────────────────────────

    /// <summary>
    /// One chunk compressed the way the game's files are: a streaming zstd frame
    /// (declares the level's default window rather than one shrunk to the
    /// input), or the raw bytes when compression does not make them smaller.
    /// </summary>
    internal static byte[] GameFrame(byte[] plain)
    {
        var ms = new MemoryStream();
        using (var cs = new CompressionStream(ms, CompressionLevel, leaveOpen: true))
            cs.Write(plain, 0, plain.Length);
        byte[] frame = ms.ToArray();
        return frame.Length < plain.Length ? frame : plain;
    }

    private static byte[] Unchunk(Decompressor dec, ReadOnlySpan<byte> payload) =>
        payload.Length >= 4 && BitConverter.ToUInt32(payload) == ZstdMagic
            ? dec.Unwrap(payload).ToArray()
            : payload.ToArray();

    private static (int Total, byte[] Payload) ReadChunk(FileStream fs, long pos, long end)
    {
        if (pos + 4 > end) throw new InvalidDataException("Texture container ends before its data does.");
        fs.Position = pos;
        Span<byte> len = stackalloc byte[4];
        fs.ReadExactly(len);
        int total = BitConverter.ToInt32(len);
        if (total < 4 || pos + total > end) throw new InvalidDataException("Texture container data is damaged.");
        byte[] payload = new byte[total - 4];
        fs.ReadExactly(payload);
        return (total, payload);
    }

    /// <summary>
    /// Whether the vram part is stored as plain bytes rather than a chunk
    /// stream. Only possible when its stored and decompressed sizes agree, and
    /// then decided by whether the bytes parse as a chunk stream that exactly
    /// fills the part.
    /// </summary>
    private static bool IsRawVram(FileStream fs, long mainComp, long vramComp, long vramUncomp)
    {
        if (vramComp != vramUncomp) return false;
        long pos = mainComp, end = mainComp + vramComp;
        Span<byte> len = stackalloc byte[4];
        while (pos + 4 <= end)
        {
            fs.Position = pos;
            fs.ReadExactly(len);
            int total = BitConverter.ToInt32(len);
            if (total < 4 || pos + total > end) return true;
            pos += total;
        }
        return pos != end;
    }

    private static bool Overlaps(long pos, int len, KpxtSlot s) =>
        pos < (long)s.VramOffset + s.VramSize && s.VramOffset < pos + len;

    /// <summary>Copies the overlap of a chunk (at <paramref name="chunkPos"/>) and a
    /// slot, in the given direction.</summary>
    private static void CopyOverlap(byte[] chunk, long chunkPos, KpxtSlot s, byte[] slotBytes, bool toSlot)
    {
        long start = Math.Max(chunkPos, s.VramOffset);
        long end = Math.Min(chunkPos + chunk.Length, (long)s.VramOffset + s.VramSize);
        if (start >= end) return;
        int len = (int)(end - start);
        if (toSlot) Array.Copy(chunk, start - chunkPos, slotBytes, start - s.VramOffset, len);
        else Array.Copy(slotBytes, start - s.VramOffset, chunk, start - chunkPos, len);
    }

    private static void CopyRange(FileStream input, long pos, long count, Stream output)
    {
        input.Position = pos;
        byte[] buf = new byte[1 << 20];
        while (count > 0)
        {
            int n = input.Read(buf, 0, (int)Math.Min(buf.Length, count));
            if (n <= 0) throw new EndOfStreamException("Texture container is shorter than its header says.");
            output.Write(buf, 0, n);
            count -= n;
        }
    }

    private static string Leaf(string assetPath)
    {
        int slash = assetPath.LastIndexOf('/');
        return slash < 0 ? assetPath : assetPath[(slash + 1)..];
    }
}

/// <summary>A pack was made against a version of a container this game no longer has.</summary>
public sealed class KpxtMismatchException(string message) : Exception(message)
{
    /// <summary>The texture that did not match, when one is known (for the log).</summary>
    public string? AssetPath { get; init; }
    /// <summary>MD5 of the original actually found in this game file.</summary>
    public string? FoundMd5 { get; init; }
    /// <summary>The fingerprints the pack was made against.</summary>
    public IReadOnlyList<string>? ExpectedMd5 { get; init; }
}
