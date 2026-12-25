using System.Text;
using ZstdSharp;

namespace C26Customizer.BlobsetEngine;

/// <summary>One texture inside a KPXT container, as a browser lists it.</summary>
public sealed record LibraryKpxtSub(
    int Slot, string AssetPath, uint Width, uint Height, uint ImageType,
    uint VramOffset, uint VramSize);

/// <summary>
/// Read-only access to the game's texture and sound library, for authoring
/// tools. Served to Pack Studio by the CLI's <c>serve</c> command.
///
/// <para>
/// These are the readers Pack Studio used to carry as its own ports, moved here
/// unchanged so that all game-format code lives in the GPL engine
/// and Pack Studio reaches it only across a process boundary (see
/// <c>LICENSING.md</c>). They intentionally differ from the apply-side readers in
/// two ways a browser needs: a KPXT directory record that does not parse is
/// skipped rather than failing the whole container, and every read tries the
/// header's compression claim and then the other interpretation, because the
/// header and the bytes on disk disagree while a pack is applied.
/// </para>
/// </summary>
public static class LibraryReader
{
    private const uint ZstdMagic = 0xFD2FB528;
    private static readonly byte[] KpxtMagic = "KPXT"u8.ToArray();

    // ── Blobset header ───────────────────────────────────────────────────────

    public static (int Count, (string Folder, string File)[] Hashes,
                   (uint MainComp, uint MainUncomp, uint VramComp, uint VramUncomp)[] Sizes) ReadHeader(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs);
        if (br.ReadUInt32() != 0x424F4C42) throw new InvalidDataException("not a BLOB header");
        int n = (int)br.ReadUInt32();
        var hashes = new (string, string)[n];
        for (int i = 0; i < n; i++)
        {
            ulong h = br.ReadUInt64();
            hashes[i] = ($"{h >> 56:x2}", $"{h & 0x00FFFFFFFFFFFFFFUL:x14}");
        }
        var sizes = new (uint, uint, uint, uint)[n];
        for (int i = 0; i < n; i++)
            sizes[i] = (br.ReadUInt32(), br.ReadUInt32(), br.ReadUInt32(), br.ReadUInt32());
        // The game's own entries: ones Extra Cover added come after them.
        int stock = BlobsetEngineV4.StockShape(path).FilesCount;
        return stock == n ? (n, hashes, sizes) : (stock, hashes[..stock], sizes[..stock]);
    }

    // ── Mini-TXPK textures ───────────────────────────────────────────────────

    /// <summary>One mini-TXPK texture: its asset path and DDS bytes, or null.</summary>
    public static (string AssetPath, byte[] Dds)? ReadTexture(
        string path, (uint MainComp, uint MainUncomp, uint VramComp, uint VramUncomp) size)
    {
        if (!File.Exists(path)) return null;

        byte[] raw = File.ReadAllBytes(path);
        bool claimed = size.MainComp != size.MainUncomp;
        return ParseTexture(raw, size, claimed) ?? ParseTexture(raw, size, !claimed);
    }

    private static (string AssetPath, byte[] Dds)? ParseTexture(
        byte[] raw,
        (uint MainComp, uint MainUncomp, uint VramComp, uint VramUncomp) size,
        bool mainCompressed)
    {
        try
        {
            byte[] header;
            int ddsStart;
            if (mainCompressed)
            {
                if (raw.Length < 4) return null;
                int total = BitConverter.ToInt32(raw, 0);
                if (total < 8 || total > raw.Length) return null;
                header = Unzstd(raw.AsSpan(4, total - 4).ToArray());
                ddsStart = total;
            }
            else { header = raw; ddsStart = -1; }

            // "conv" at offset 20 marks a single-texture mini-TXPK.
            if (header.Length < 24 || BitConverter.ToInt32(header, 20) != 0x766E6F63) return null;
            int pathEnd = Array.IndexOf(header, (byte)0, 20);
            if (pathEnd < 0) return null;

            string assetPath = Encoding.ASCII.GetString(header, 20, pathEnd - 20);
            if (!mainCompressed) ddsStart = pathEnd + 1;

            byte[] dds = (size.VramComp != size.VramUncomp || mainCompressed)
                ? Unchunk(raw, ddsStart)
                : raw.AsSpan(ddsStart).ToArray();

            return (assetPath, dds);
        }
        // Reading with the wrong interpretation lands in arbitrary bytes, so the
        // decompressor throwing is the expected way for a wrong guess to fail.
        catch { return null; }
    }

    /// <summary>
    /// Header-only read of a mini-TXPK's asset path, from a bounded prefix of the
    /// file — a 2048px texture is 10 MB and none of it is needed for a name.
    /// </summary>
    public static string? TryReadAssetPath(string path, bool mainCompressed)
    {
        const int MaxHeader = 64 * 1024;
        byte[] buf;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            buf = new byte[(int)Math.Min(MaxHeader, fs.Length)];
            int read = fs.Read(buf, 0, buf.Length);
            if (read < 24) return null;
            if (read < buf.Length) Array.Resize(ref buf, read);
        }
        catch { return null; }

        return ParseAssetPath(buf, mainCompressed) ?? ParseAssetPath(buf, !mainCompressed);
    }

    private static string? ParseAssetPath(byte[] buf, bool mainCompressed)
    {
        try
        {
            byte[] header;
            if (mainCompressed)
            {
                int total = BitConverter.ToInt32(buf, 0);
                if (total < 8 || total > buf.Length) return null;   // header beyond our prefix
                header = Unzstd(buf.AsSpan(4, total - 4).ToArray());
            }
            else header = buf;

            if (header.Length < 24 || BitConverter.ToInt32(header, 20) != 0x766E6F63) return null;
            int pathEnd = Array.IndexOf(header, (byte)0, 20);
            if (pathEnd < 0) return null;
            return Encoding.ASCII.GetString(header, 20, pathEnd - 20);
        }
        catch { return null; }
    }

    private static byte[] Unzstd(byte[] chunk)
    {
        if (chunk.Length >= 4 && BitConverter.ToUInt32(chunk, 0) == ZstdMagic)
        {
            using var d = new Decompressor();
            return d.Unwrap(chunk).ToArray();
        }
        return chunk;
    }

    private static byte[] Unchunk(byte[] raw, int offset)
    {
        using var ms = new MemoryStream();
        while (offset + 4 <= raw.Length)
        {
            int total = BitConverter.ToInt32(raw, offset);
            if (total < 8 || offset + total > raw.Length) break;
            byte[] c = Unzstd(raw.AsSpan(offset + 4, total - 4).ToArray());
            ms.Write(c, 0, c.Length);
            offset += total;
        }
        return ms.ToArray();
    }

    // ── KPXT containers ──────────────────────────────────────────────────────

    /// <summary>
    /// A container's directory plus its content id — the same id
    /// <see cref="KpxtPacker.ContentId"/> computes at apply time.
    /// </summary>
    public static (string ContentId, List<LibraryKpxtSub> Subs)? TryReadContainer(
        string path, (uint MainComp, uint MainUncomp, uint VramComp, uint VramUncomp) size)
    {
        byte[]? main = KpxtPacker.TryReadMain(path, size.MainComp, size.MainUncomp);
        if (main is null) return null;
        var subs = ParseDirectory(main);
        return subs is null ? null : (KpxtPacker.ContentId(main), subs);
    }

    private static List<LibraryKpxtSub>? ParseDirectory(byte[] main)
    {
        if (main.Length < 8 || !main.AsSpan(0, 4).SequenceEqual(KpxtMagic)) return null;
        int count = BitConverter.ToInt32(main, 4);
        if (count <= 0 || 8 + (long)count * 16 > main.Length) return null;

        var subs = new List<LibraryKpxtSub>(count);
        for (int r = 0; r < count; r++)
        {
            int rec = 8 + r * 16;
            int descOff = BitConverter.ToInt32(main, rec);
            int descLen = BitConverter.ToInt32(main, rec + 4);
            uint vramOff = BitConverter.ToUInt32(main, rec + 8);
            uint vramSize = BitConverter.ToUInt32(main, rec + 12);
            // A desc block is a 20-byte mini-TXPK header plus a name and its NUL.
            if (descOff < 0 || descLen < 21 || (long)descOff + descLen > main.Length) continue;

            uint w = BitConverter.ToUInt32(main, descOff);
            uint h = BitConverter.ToUInt32(main, descOff + 4);
            uint type = BitConverter.ToUInt32(main, descOff + 8);
            int nameEnd = Array.IndexOf(main, (byte)0, descOff + 20);
            if (nameEnd < 0 || nameEnd > descOff + descLen) nameEnd = descOff + descLen;
            string name = Encoding.ASCII.GetString(main, descOff + 20, nameEnd - (descOff + 20));
            if (name.Length == 0) continue;

            subs.Add(new LibraryKpxtSub(r, name.Replace('\\', '/'), w, h, type, vramOff, vramSize));
        }
        return subs.Count > 0 ? subs : null;
    }

    /// <summary>
    /// Extracts one sub-texture's DDS.
    /// <para>
    /// <b>Decompression stops as soon as the wanted bytes are out.</b> A container
    /// reaches 800 MB and payloads are stored in directory order, so decompressing
    /// the whole vram part to slice one 700 KB texture would make browsing a large
    /// stadium unusable. Slot 0 of the biggest container costs one chunk, not 800 MB.
    /// </para>
    /// </summary>
    public static byte[]? ReadSubTexture(
        string path,
        (uint MainComp, uint MainUncomp, uint VramComp, uint VramUncomp) size,
        uint vramOffset, uint vramSize)
    {
        if (!File.Exists(path) || vramSize == 0) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            long comp = size.VramComp;
            if (fs.Length < size.MainComp || comp <= 0 || size.MainComp + comp > fs.Length) return null;

            // The header's compression claim first, then the other reading: the
            // header and the file on disk disagree while a pack is applied.
            bool claimed = size.VramComp != size.VramUncomp;
            foreach (bool compressed in new[] { claimed, !claimed })
            {
                try
                {
                    byte[]? dds = compressed
                        ? ReadChunkedSlice(fs, size.MainComp, size.MainComp + comp, vramOffset, vramSize)
                        : ReadRawSlice(fs, size.MainComp, comp, vramOffset, vramSize);
                    if (dds is not null) return dds;
                }
                catch { /* wrong interpretation — try the other */ }
            }
            return null;
        }
        catch { return null; }
    }

    private static byte[]? ReadRawSlice(FileStream fs, long vramStart, long vramLength, uint offset, uint length)
    {
        if ((long)offset + length > vramLength) return null;
        var dds = new byte[length];
        fs.Position = vramStart + offset;
        fs.ReadExactly(dds);
        return dds;
    }

    /// <summary>
    /// One texture out of the blobset's chunk stream (repeating
    /// <c>[u32 totalSize][payload]</c>, the payload a zstd frame when it carries
    /// the magic and raw bytes when it does not), streamed from the file.
    /// <para>
    /// Only one chunk is in memory at a time, and only the wanted bytes are kept.
    /// This used to read the container's whole compressed vram into one array
    /// (up to ~800 MB) for every thumbnail, then grow a stream to the texture's
    /// end, so a deep scroll through stadium art churned gigabytes. A zstd chunk wholly before the texture is skipped without being
    /// decompressed when its frame header records its size.
    /// </para>
    /// </summary>
    private static byte[]? ReadChunkedSlice(FileStream fs, long start, long end, uint offset, uint length)
    {
        long need = (long)offset + length;
        var dds = new byte[length];
        var head = new byte[4 + 18];          // chunk size + the longest zstd frame header
        using var dec = new Decompressor();
        long pos = start, decompPos = 0;
        while (pos + 4 <= end && decompPos < need)
        {
            fs.Position = pos;
            fs.ReadExactly(head, 0, 4);
            int total = BitConverter.ToInt32(head, 0);
            if (total < 4 || pos + total > end) return null;
            int payload = total - 4;

            if (payload >= 4)
            {
                int peek = Math.Min(payload, head.Length - 4);
                fs.ReadExactly(head, 4, peek);
                if (BitConverter.ToUInt32(head, 4) == ZstdMagic)
                {
                    ulong known = 0;
                    try { known = Decompressor.GetDecompressedSize(head.AsSpan(4, peek)); } catch { known = 0; }
                    if (known is > 0 and < (1UL << 40) && decompPos + (long)known <= offset)
                    {
                        decompPos += (long)known;   // wholly before the texture: skip it unread
                        pos += total;
                        continue;
                    }
                }
                fs.Position = pos + 4;
            }

            byte[] buf = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(payload, 1));
            try
            {
                fs.ReadExactly(buf, 0, payload);
                ReadOnlySpan<byte> plain = payload >= 4 && BitConverter.ToUInt32(buf, 0) == ZstdMagic
                    ? dec.Unwrap(buf.AsSpan(0, payload))
                    : buf.AsSpan(0, payload);
                long chunkEnd = decompPos + plain.Length;
                long from = Math.Max(decompPos, offset), to = Math.Min(chunkEnd, need);
                if (to > from)
                    plain.Slice((int)(from - decompPos), (int)(to - from)).CopyTo(dds.AsSpan((int)(from - offset)));
                decompPos = chunkEnd;
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
            pos += total;
        }
        return decompPos >= need ? dds : null;
    }

    // ── Sound banks ──────────────────────────────────────────────────────────

    /// <summary>
    /// The WEMs embedded in a Wwise bank: DIDX holds 12-byte id/offset/size
    /// records into DATA. Offsets returned are absolute into the bank file, so a
    /// preview read is one seek.
    /// </summary>
    public static IEnumerable<(uint Id, int Offset, int Size)> ReadBnkEmbedded(byte[] bnk)
    {
        int pos = 0;
        (int offset, int length)? didx = null, data = null;

        while (pos + 8 <= bnk.Length)
        {
            string tag = Encoding.ASCII.GetString(bnk, pos, 4);
            int len = BitConverter.ToInt32(bnk, pos + 4);
            if (len < 0 || pos + 8 + len > bnk.Length) break;
            if (tag == "DIDX") didx = (pos + 8, len);
            if (tag == "DATA") data = (pos + 8, len);
            pos += 8 + len;
        }

        if (didx is null || data is null || didx.Value.length < 12) yield break;

        for (int rec = didx.Value.offset; rec + 12 <= didx.Value.offset + didx.Value.length; rec += 12)
        {
            uint id = BitConverter.ToUInt32(bnk, rec);
            int offset = BitConverter.ToInt32(bnk, rec + 4);
            int size = BitConverter.ToInt32(bnk, rec + 8);
            if (offset < 0 || size <= 0 ||
                data.Value.offset + offset + size > data.Value.offset + data.Value.length)
                continue;
            yield return (id, data.Value.offset + offset, size);
        }
    }
}
