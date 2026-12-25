using System.Text;
using System.Xml;
using ZstdSharp;

namespace C26Customizer.BlobsetEngine;

/// <summary>
/// One M3MP archive: a top-level blobset entry (stored raw — mainComp ==
/// mainUncomp, no vram) holding a block-compressed bundle of the game's Noesis
/// UI — XAML views, LuaJIT view-model bytecode and TTF fonts. Format:
/// docs/BLOBSET_FORMAT.md → "M3MP archives". Ported from tools/m3mp, the
/// maintainer tool the format was worked out with, so Extra Cover can apply a
/// HUD through its journal and ledger instead of beside them.
/// </summary>
/// <remarks>
/// Layout (little-endian, absolute offsets within the entry):
/// <code>
///   [0]  "M3MP"
///   [4]  u32 fileCount
///   [8]  u32 blockCount
///   [12] u32 tableEnd     — where the name table ends / block table begins
///   [16] fileCount × 16-byte file records:
///          u32 uncompOffset  — into a VIRTUAL stream: every block's output, in order
///          u32 uncompSize
///          u32 nameOffset    — into the name table
///          u32 reserved      — always 0
///   [16 + fileCount×16] name table: back-to-back NUL-terminated ASCII paths
///   [tableEnd] blockCount × 12-byte block records: u32 compOffset, compSize, uncompSize
///   then one zstd frame per block.
/// </code>
/// Block size is per archive and is DISCOVERED from block 0, never assumed
/// (32,768 on every entry sampled).
/// </remarks>
public sealed class M3mpArchive
{
    public const int Magic = 0x504D334D; // "M3MP"

    // Bounds for a file this engine did not write. The UI archive is ~1.6 MB
    // packed and a few MB unpacked; these are generous by two orders of magnitude.
    private const int MaxFiles = 65536;
    private const int MaxBlockDecode = 8 << 20;
    private const long MaxStream = 512L << 20;

    public string[] Names { get; }
    private readonly uint[] _off, _size;
    private readonly byte[] _stream;
    private readonly int _blockSize;
    // The archive as read, and where each block's zstd frame sits in it, so a
    // rebuild can keep a block whose bytes did not change instead of
    // recompressing it. The font archive is 15 MB; appending one font to it
    // must not cost a level-19 pass over every font the game already has.
    private readonly byte[] _raw;
    private readonly (int CompOff, int CompSize, int UncompSize)[] _blocks;

    private M3mpArchive(string[] names, uint[] off, uint[] size, byte[] stream, int blockSize,
        byte[] raw, (int, int, int)[] blocks)
    {
        Names = names; _off = off; _size = size; _stream = stream; _blockSize = blockSize;
        _raw = raw; _blocks = blocks;
    }

    // A file a HUD pack may ADD to the game's font archive: a creator's font,
    // named by its content hash. "zz-" sorts after every font the game ships,
    // so appending it keeps the name table in order and moves no existing
    // file's index (the same rule as new Stadium Creator textures). Nothing
    // else can be added to any archive.
    private static readonly System.Text.RegularExpressions.Regex AddableFontRe = new(
        @"^noesis/workspace/fonts/zz-ec-[0-9a-f]{16}\.(ttf|otf)$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool IsAddableFont(string name) => AddableFontRe.IsMatch(name);

    public const int MaxFontBytes = 8 << 20;

    public int Count => Names.Length;

    public byte[] Slice(int i) => _stream[(int)_off[i]..(int)(_off[i] + _size[i])];

    /// <summary>Index of <paramref name="name"/> (case-insensitive), or -1.</summary>
    public int IndexOf(string name)
    {
        for (int i = 0; i < Names.Length; i++)
            if (string.Equals(Names[i], name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    public static bool HasMagic(ReadOnlySpan<byte> b) =>
        b.Length >= 4 && b[0] == 'M' && b[1] == '3' && b[2] == 'M' && b[3] == 'P';

    /// <summary>
    /// The file names only, read from the header — no decompression. Null when
    /// <paramref name="path"/> is not a readable M3MP archive.
    /// </summary>
    public static string[]? TryReadNames(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var head = new byte[16];
            if (fs.Read(head, 0, 16) != 16 || !HasMagic(head)) return null;
            uint fileCount = BitConverter.ToUInt32(head, 4);
            uint tableEnd = BitConverter.ToUInt32(head, 12);
            if (fileCount > MaxFiles || tableEnd < 16 + fileCount * 16 || tableEnd > fs.Length || tableEnd > (64 << 20)) return null;
            var buf = new byte[tableEnd];
            fs.Position = 0;
            fs.ReadExactly(buf);
            return ReadNames(buf, fileCount, tableEnd, out _, out _);
        }
        catch { return null; }
    }

    private static string[] ReadNames(byte[] buf, uint fileCount, uint tableEnd, out uint[] off, out uint[] size)
    {
        var names = new string[fileCount];
        off = new uint[fileCount];
        size = new uint[fileCount];
        for (int i = 0; i < fileCount; i++)
        {
            int rec = 16 + i * 16;
            off[i] = BitConverter.ToUInt32(buf, rec);
            size[i] = BitConverter.ToUInt32(buf, rec + 4);
            uint nameOff = BitConverter.ToUInt32(buf, rec + 8);
            if (nameOff < 16 + fileCount * 16 || nameOff >= tableEnd)
                throw new InvalidDataException($"M3MP file record {i} names a string outside the name table");
            int end = Array.IndexOf(buf, (byte)0, (int)nameOff, (int)(tableEnd - nameOff));
            if (end < 0) throw new InvalidDataException($"M3MP file record {i} has an unterminated name");
            names[i] = Encoding.ASCII.GetString(buf, (int)nameOff, end - (int)nameOff);
        }
        return names;
    }

    public static M3mpArchive Read(byte[] buf)
    {
        if (buf.Length < 16 || !HasMagic(buf)) throw new InvalidDataException("not an M3MP archive");
        uint fileCount = BitConverter.ToUInt32(buf, 4);
        uint blockCount = BitConverter.ToUInt32(buf, 8);
        uint tableEnd = BitConverter.ToUInt32(buf, 12);
        if (fileCount > MaxFiles || tableEnd < 16 + fileCount * 16 || tableEnd > buf.Length
            || blockCount > (buf.Length - tableEnd) / 12)
            throw new InvalidDataException("M3MP header is out of range");

        string[] names = ReadNames(buf, fileCount, tableEnd, out var off, out var size);
        ulong needed = 0;
        for (int i = 0; i < fileCount; i++) needed = Math.Max(needed, (ulong)off[i] + size[i]);
        if (needed > MaxStream) throw new InvalidDataException("M3MP files claim more than the archive can hold");

        using var dec = new Decompressor();
        var ms = new MemoryStream((int)needed + 65536);
        int blockSize = 0;
        int pos = (int)tableEnd;
        var blocks = new (int, int, int)[blockCount];
        for (int b = 0; b < blockCount; b++, pos += 12)
        {
            uint compOff = BitConverter.ToUInt32(buf, pos);
            uint compSize = BitConverter.ToUInt32(buf, pos + 4);
            if (compOff == 0 || (ulong)compOff + compSize > (ulong)buf.Length)
                throw new InvalidDataException($"M3MP block {b} points outside the file");
            byte[] decoded = dec.Unwrap(buf.AsSpan((int)compOff, (int)compSize), MaxBlockDecode).ToArray();
            if (b == 0) blockSize = decoded.Length;
            blocks[b] = ((int)compOff, (int)compSize, decoded.Length);
            ms.Write(decoded, 0, decoded.Length);
            if (ms.Length > MaxStream) throw new InvalidDataException("M3MP archive decodes to more than it should");
        }
        byte[] stream = ms.ToArray();
        if ((ulong)stream.Length < needed)
            throw new InvalidDataException($"M3MP decoded {stream.Length} bytes, its files need {needed}");
        return new M3mpArchive(names, off, size, stream, blockSize, buf, blocks);
    }

    /// <summary>
    /// Rebuilds the archive with <paramref name="overrides"/> (archive path →
    /// bytes) replacing those files; every other file keeps its bytes exactly.
    /// <paramref name="additions"/> appends new files after the existing ones —
    /// only a name <see cref="IsAddableFont"/> accepts, and only one the archive
    /// does not have. The virtual stream and both tables are rebuilt, so sizes
    /// may change; a block whose bytes are unchanged keeps its original frame.
    /// The result is re-read and every file compared before it is returned —
    /// the check tools/m3mp prints as "verified:".
    /// </summary>
    public byte[] Build(IReadOnlyDictionary<string, byte[]> overrides,
        IReadOnlyDictionary<string, byte[]>? additions = null)
    {
        var replace = new Dictionary<int, byte[]>();
        foreach (var (name, bytes) in overrides)
        {
            int i = IndexOf(name);
            if (i < 0) throw new InvalidDataException($"{name} is not a file in this archive, so nothing would replace it");
            replace[i] = bytes;
        }
        var added = new List<(string Name, byte[] Bytes)>();
        foreach (var (name, bytes) in additions ?? new Dictionary<string, byte[]>())
        {
            if (!IsAddableFont(name)) throw new InvalidDataException($"{name} cannot be added to a game archive");
            if (IndexOf(name) >= 0 || added.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"{name} is already in this archive");
            added.Add((name, bytes));
        }
        string[] names = Names.Concat(added.Select(a => a.Name)).ToArray();
        int count = names.Length;

        var newOff = new uint[count];
        var newSize = new uint[count];
        var body = new MemoryStream(_stream.Length + added.Sum(a => a.Bytes.Length) + 65536);
        for (int i = 0; i < count; i++)
        {
            newOff[i] = (uint)body.Length;
            byte[]? rep = i >= Count ? added[i - Count].Bytes : replace.GetValueOrDefault(i);
            if (rep is not null) { body.Write(rep, 0, rep.Length); newSize[i] = (uint)rep.Length; }
            else { body.Write(_stream, (int)_off[i], (int)_size[i]); newSize[i] = _size[i]; }
        }
        byte[] stream = body.ToArray();
        if (stream.Length > MaxStream) throw new InvalidDataException("the rebuilt archive would be implausibly large");

        int blockSize = _blockSize > 0 ? _blockSize : 32768;
        var oldStart = new long[_blocks.Length];
        for (int b = 1; b < _blocks.Length; b++) oldStart[b] = oldStart[b - 1] + _blocks[b - 1].UncompSize;
        var blocks = new List<byte[]>();
        var rawSizes = new List<int>();
        using (var comp = new Compressor(19))
            for (int off = 0, b = 0; off < stream.Length; off += blockSize, b++)
            {
                int len = Math.Min(blockSize, stream.Length - off);
                // Same place, same length, same bytes: the original frame
                // decodes to exactly this, so it is kept as it was.
                if (b < _blocks.Length && oldStart[b] == off && _blocks[b].UncompSize == len && (long)off + len <= _stream.Length &&
                    stream.AsSpan(off, len).SequenceEqual(_stream.AsSpan(off, len)))
                    blocks.Add(_raw.AsSpan(_blocks[b].CompOff, _blocks[b].CompSize).ToArray());
                else
                    blocks.Add(comp.Wrap(stream.AsSpan(off, len)).ToArray());
                rawSizes.Add(len);
            }

        var nameTable = new MemoryStream();
        var nameOffsets = new uint[count];
        uint tableBase = (uint)(16 + count * 16);
        for (int i = 0; i < count; i++)
        {
            nameOffsets[i] = tableBase + (uint)nameTable.Length;
            byte[] nb = Encoding.ASCII.GetBytes(names[i]);
            nameTable.Write(nb, 0, nb.Length);
            nameTable.WriteByte(0);
        }
        uint tableEnd = tableBase + (uint)nameTable.Length;

        using var outMs = new MemoryStream();
        using (var bw = new BinaryWriter(outMs, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(Magic);
            bw.Write((uint)count);
            bw.Write((uint)blocks.Count);
            bw.Write(tableEnd);
            for (int i = 0; i < count; i++) { bw.Write(newOff[i]); bw.Write(newSize[i]); bw.Write(nameOffsets[i]); bw.Write(0u); }
            bw.Write(nameTable.ToArray());
            uint cursor = tableEnd + (uint)blocks.Count * 12;
            for (int i = 0; i < blocks.Count; i++)
            {
                bw.Write(cursor); bw.Write((uint)blocks[i].Length); bw.Write((uint)rawSizes[i]);
                cursor += (uint)blocks[i].Length;
            }
            foreach (var b in blocks) bw.Write(b);
        }
        byte[] built = outMs.ToArray();

        var back = Read(built);
        if (back.Count != count) throw new InvalidDataException("rebuilt M3MP archive lost files");
        for (int i = 0; i < count; i++)
        {
            if (!string.Equals(back.Names[i], names[i], StringComparison.Ordinal))
                throw new InvalidDataException($"rebuilt M3MP archive renamed {names[i]}");
            byte[] want = i >= Count ? added[i - Count].Bytes : replace.TryGetValue(i, out byte[]? r) ? r : Slice(i);
            if (!want.AsSpan().SequenceEqual(back.Slice(i)))
                throw new InvalidDataException($"rebuilt M3MP archive changed {names[i]}");
        }
        return built;
    }

    /// <summary>
    /// Refuses a font file that is not a plain, well-formed TrueType or
    /// OpenType container. A HUD pack's font is a stranger's file and the game's
    /// font rasteriser reads it, so its outer structure is checked here, by the
    /// process that writes it: size, sfnt signature, a table directory that fits
    /// the file, and the tables every usable font has. This is a shape check,
    /// not a guarantee about the glyph data inside.
    /// </summary>
    public static void RequireFont(byte[] b, string name)
    {
        void Refuse(string why) => throw new InvalidDataException($"{name} is not a font Extra Cover can install ({why})");
        if (b.Length < 12 || b.Length > MaxFontBytes) Refuse("its size is out of range");
        uint tag = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        bool otf = name.EndsWith(".otf", StringComparison.OrdinalIgnoreCase);
        if (tag == 0x00010000 || tag == 0x74727565) { if (otf) Refuse("it is TrueType, not OpenType CFF"); }
        else if (tag == 0x4F54544F) { if (!otf) Refuse("it is OpenType CFF, so it must be named .otf"); }
        else Refuse("it is not a single TrueType or OpenType font");
        int numTables = b[4] << 8 | b[5];
        if (numTables < 4 || numTables > 64 || 12 + numTables * 16 > b.Length) Refuse("its table directory is out of range");
        var tags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < numTables; i++)
        {
            int r = 12 + i * 16;
            string t = Encoding.ASCII.GetString(b, r, 4);
            long off = (uint)(b[r + 8] << 24 | b[r + 9] << 16 | b[r + 10] << 8 | b[r + 11]);
            long len = (uint)(b[r + 12] << 24 | b[r + 13] << 16 | b[r + 14] << 8 | b[r + 15]);
            if (off < 12 + numTables * 16 || off + len > b.Length) Refuse($"its {t.Trim()} table points outside the file");
            if (!tags.Add(t)) Refuse($"it has two {t.Trim()} tables");
        }
        foreach (string need in new[] { "cmap", "head", "hhea", "hmtx", "maxp", "name" })
            if (!tags.Contains(need)) Refuse($"it has no {need} table");
        if (!tags.Contains(otf ? "CFF " : "glyf") && !(otf && tags.Contains("CFF2"))) Refuse("it has no glyph outlines");
    }

    /// <summary>
    /// Refuses XAML a strict XML parser will not read. Malformed XAML hangs
    /// Cricket 26 on its loading screen with no error, so nothing reaches the
    /// game without passing this — however carefully it was generated.
    /// </summary>
    public static void RequireWellFormedXml(byte[] bytes, string name)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 16 << 20,
        };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(bytes), settings);
            while (reader.Read()) { }
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"{name} is not well-formed XAML ({ex.Message})");
        }
    }

    /// <summary>
    /// The archive path a HUD dest may name: forward slashes, a plain character
    /// set, no empty, dot or dot-dot segment. Archive names come from the game,
    /// but a path built from one is also used to write files on extraction.
    /// </summary>
    public static bool IsSafeName(string name)
    {
        if (name.Length == 0 || name.Length > 260 || name.StartsWith('/')) return false;
        foreach (char c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/')) return false;
        foreach (string seg in name.Split('/'))
            if (seg.Length == 0 || seg == "." || seg == "..") return false;
        return true;
    }
}
