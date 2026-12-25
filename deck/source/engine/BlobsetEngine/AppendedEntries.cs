using System.Text.RegularExpressions;

namespace C26Customizer.BlobsetEngine;

// Entries Extra Cover adds to the game's file table, beside the ones it has.
//
// They go after the game's own, behind one marker entry (a name the game never
// asks for, with no file), so the header itself says where the game's part ends.
// Everything that identifies a build reads only that part: a header with nothing
// added gives the identity it always gave, and adding entries does not change it.
//
// Adding and removing happens only inside a switch (SwitchTransaction.cs). The
// table's length changes, so the header is built whole and renamed into place.
public static partial class BlobsetEngineV4
{
    /// <summary>The dest of a new entry: <c>new/</c> and its 16-digit name hash.</summary>
    public const string NewEntryPrefix = "new/";

    internal const ulong AppendedMarker = 0x46180fa522b1b33cUL;
    private const int MaxAppended = 4096;
    private static readonly HeaderSizes MarkerSizes = new(8, 8, 0, 0);
    private static readonly HeaderSizes NoSizes     = new(0, 0, 0, 0);
    private static readonly Regex NewDestRe = new("^new/(?<hash>[0-9a-f]{16})$", RegexOptions.CultureInvariant);

    public static bool IsNewDest(string destKey) =>
        destKey.Replace('\\', '/').StartsWith(NewEntryPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The name hash of a <c>new/</c> dest; false when it is not a well-formed one.</summary>
    public static bool TryParseNewDest(string destKey, out ulong hash)
    {
        var m = NewDestRe.Match(destKey.Replace('\\', '/'));
        hash = m.Success ? Convert.ToUInt64(m.Groups["hash"].Value, 16) : 0;
        return m.Success && hash != AppendedMarker;
    }

    private static (string Folder, string File) HashPathOf(ulong hash) =>
        ($"{hash >> 56:x2}", $"{hash & 0x00FFFFFFFFFFFFFFUL:x14}");

    private static bool TryHashOf(string folder, string file, out ulong hash)
    {
        hash = 0;
        return folder.Length == 2 && file.Length == 14 &&
            ulong.TryParse(folder + file, System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out hash);
    }

    /// <summary>The header read whole, split into the game's entries and the added ones.</summary>
    private sealed class HeaderTable
    {
        private readonly byte[] _raw;
        private readonly Dictionary<ulong, int> _byHash;

        public int Total { get; }
        /// <summary>How many entries are the game's own: everything before the marker.</summary>
        public int Stock { get; }
        /// <summary>The header's length without the added entries.</summary>
        public long StockLength => _raw.Length - 24L * (Total - Stock);

        public HeaderTable(string blobsetPath)
        {
            _raw = File.ReadAllBytes(blobsetPath);
            if (_raw.Length < 8 || BitConverter.ToUInt32(_raw, 0) != (uint)MagicBlob)
                throw new InvalidDataException("Not a V4 blobset file.");
            long count = BitConverter.ToUInt32(_raw, 4);
            if (8 + count * 24 > _raw.Length) throw new InvalidDataException("Blobset header is truncated.");
            Total   = (int)count;
            Stock   = Total;
            _byHash = new Dictionary<ulong, int>(Total);
            for (int i = 0; i < Total; i++)
            {
                ulong h = HashAt(i);
                if (h == AppendedMarker && Stock == Total) Stock = i;
                _byHash.TryAdd(h, i);
            }
        }

        public ulong HashAt(int i) => BitConverter.ToUInt64(_raw, 8 + i * 8);

        public HeaderSizes SizesAt(int i)
        {
            int at = 8 + Total * 8 + i * 16;
            return new HeaderSizes(BitConverter.ToInt32(_raw, at), BitConverter.ToInt32(_raw, at + 4),
                BitConverter.ToInt32(_raw, at + 8), BitConverter.ToInt32(_raw, at + 12));
        }

        /// <summary>The entry's slot, or -1.</summary>
        public int Find(ulong hash) => _byHash.GetValueOrDefault(hash, -1);

        public IEnumerable<(ulong Hash, HeaderSizes Sizes)> Appended()
        {
            for (int i = Stock + 1; i < Total; i++) yield return (HashAt(i), SizesAt(i));
        }

        /// <summary>This header with exactly <paramref name="appended"/> added to the game's entries.</summary>
        public byte[] With(IReadOnlyList<(ulong Hash, HeaderSizes Sizes)> appended, IEnumerable<(int Slot, HeaderSizes Sizes)> patches)
        {
            var extra = new List<(ulong Hash, HeaderSizes Sizes)>();
            if (appended.Count > 0) { extra.Add((AppendedMarker, MarkerSizes)); extra.AddRange(appended); }

            int total = Stock + extra.Count;
            using var ms = new MemoryStream(_raw.Length + 24 * extra.Count);
            using var bw = new BinaryWriter(ms);
            bw.Write(_raw, 0, 4);
            bw.Write(total);
            bw.Write(_raw, 8, Stock * 8);
            foreach (var e in extra) bw.Write(e.Hash);
            bw.Write(_raw, 8 + Total * 8, Stock * 16);
            foreach (var e in extra) WriteSizes(bw, e.Sizes);
            int tail = 8 + Total * 24;
            bw.Write(_raw, tail, _raw.Length - tail);
            foreach (var (slot, sizes) in patches)
            {
                if (slot < 0 || slot >= Stock) throw new InvalidOperationException("A header change is outside the game's own entries.");
                ms.Position = 8L + total * 8L + slot * 16L;
                WriteSizes(bw, sizes);
            }
            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteSizes(BinaryWriter bw, HeaderSizes s)
        {
            bw.Write(s.MainComp); bw.Write(s.MainUncomp); bw.Write(s.VramComp); bw.Write(s.VramUncomp);
        }
    }

    /// <summary>Entry count and header length of the game's own part, as they were before anything was added.</summary>
    public static (int FilesCount, long Length) StockShape(string blobsetPath)
    {
        var t = new HeaderTable(blobsetPath);
        return (t.Stock, t.StockLength);
    }

    /// <summary>Writes a file next to its target and renames it over, so the target is never half-written.</summary>
    private static void WriteDurable(string path, string temp, byte[] bytes)
    {
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The header backup holds the game's own entries only, whatever is added at the time.</summary>
    private static void BackUpHeader(string blobsetPath, string blobsetBackup)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(blobsetBackup)!);
        var t = new HeaderTable(blobsetPath);
        if (t.Stock < t.Total)
        {
            WriteDurable(blobsetBackup, blobsetBackup + ".tmp", t.With([], []));
            return;
        }
        CopyDurable(blobsetPath, blobsetBackup + ".tmp");
        File.Move(blobsetBackup + ".tmp", blobsetBackup, overwrite: true);
    }

    /// <summary>
    /// Swaps in the header of a switch that adds or removes entries. The old one
    /// is kept whole in <see cref="ApplyJournal.HeaderPrev"/> until commit; the
    /// game has a complete header at every instant.
    /// </summary>
    private static void SwapHeader(string blobsetPath, ApplyJournal journal, SwitchPlan plan)
    {
        var live = new HeaderTable(blobsetPath);
        byte[] next = live.With(plan.Appended!, plan.Steps
            .Where(p => p.Step.Kind is not (StepNew or StepRemoveNew))
            .Select(p => (p.Step.HeaderIndex, p.Step.Target!)));

        Fault("header-copy");
        CopyDurable(blobsetPath, journal.HeaderPrev + ".tmp");
        File.Move(journal.HeaderPrev + ".tmp", journal.HeaderPrev!, overwrite: true);
        Fault("header-swap");
        WriteDurable(blobsetPath, journal.HeaderStaged!, next);
        Fault("header-swapped");
    }

    /// <summary>Puts the old header back if a switch got as far as keeping it, and clears its files.</summary>
    private static void RollBackHeader(ApplyJournal journal, string blobsetPath, bool sameBuild)
    {
        if (journal.HeaderPrev is null) return;
        if (sameBuild && File.Exists(journal.HeaderPrev)) File.Move(journal.HeaderPrev, blobsetPath, overwrite: true);
        DeleteHeaderFiles(journal);
    }

    private static void DeleteHeaderFiles(ApplyJournal journal)
    {
        if (journal.HeaderPrev is null) return;
        foreach (string f in new[] { journal.HeaderPrev, journal.HeaderPrev + ".tmp", journal.HeaderStaged! })
            try { File.Delete(f); } catch { /* inert */ }
    }

    /// <summary>Takes every added entry out of the header, then its file. For a full restore.</summary>
    private static void RemoveAllAppended(string blobsetPath)
    {
        var t = new HeaderTable(blobsetPath);
        if (t.Stock == t.Total) return;
        var added = t.Appended().Select(e => HashPathOf(e.Hash)).ToList();
        WriteDurable(blobsetPath, blobsetPath + ".ec-stage", t.With([], []));
        string gameDir = Path.GetDirectoryName(Path.GetFullPath(blobsetPath))!;
        foreach (var (folder, file) in added)
            try { File.Delete(Path.Combine(gameDir, folder, file)); } catch { /* nothing names it any more */ }
    }
}
