using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace C26Customizer.BlobsetEngine;

// Replacing the main part of one of the game's own files, named by its name hash.
//
// For files the engine has no format code for. What goes in is a finished main
// part somebody else built from the original; the engine reads the original out,
// keeps the file's second part as it is, and refuses a main part that was built
// from anything but the original this game has.
public static partial class BlobsetEngineV4
{
    /// <summary>The dest of a replaced entry: <c>entry/</c> and its 16-digit name hash.</summary>
    public const string GameEntryPrefix = "entry/";

    private static readonly Regex EntryDestRe = new("^entry/(?<hash>[0-9a-f]{16})$", RegexOptions.CultureInvariant);

    public static bool IsEntryDest(string destKey) =>
        destKey.Replace('\\', '/').StartsWith(GameEntryPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The name hash of an <c>entry/</c> dest; false when it is not a well-formed one.</summary>
    public static bool TryParseEntryDest(string destKey, out ulong hash)
    {
        var m = EntryDestRe.Match(destKey);
        hash = m.Success ? Convert.ToUInt64(m.Groups["hash"].Value, 16) : 0;
        return m.Success && hash != AppendedMarker;
    }

    /// <summary>One of the game's files as the game shipped it. <paramref name="Vram"/> is as stored.</summary>
    public sealed record GameEntry(byte[] Main, byte[] Vram, HeaderSizes Sizes)
    {
        public string MainMd5 => Convert.ToHexString(MD5.HashData(Main)).ToLowerInvariant();
    }

    /// <summary>
    /// Reads the original of a game file: the backup while a mod is in, else the
    /// live file. A backup is described by the header backup made with it, and one
    /// the two disagree about is not read as an original.
    /// </summary>
    public static GameEntry ReadGameEntry(string blobsetPath, string backupPath, ulong hash)
    {
        var (folder, file) = HashPathOf(hash);
        string backupFile = Path.Combine(backupPath, folder, file);
        bool fromBackup   = File.Exists(backupFile);

        string header = blobsetPath;
        string source = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(blobsetPath))!, folder, file);
        if (fromBackup)
        {
            header = Path.Combine(backupPath, Path.GetFileName(blobsetPath));
            source = backupFile;
            if (!File.Exists(header)) throw new InvalidOperationException(NoOriginal);
        }

        var table = new HeaderTable(header);
        int slot  = table.Find(hash);
        if (slot < 0 || slot >= table.Stock || !File.Exists(source)) throw new KeyNotFoundException(EntryGone);

        var sizes = table.SizesAt(slot);
        if (new FileInfo(source).Length != (long)sizes.MainComp + sizes.VramComp)
            throw new InvalidOperationException(fromBackup ? NoOriginal : LeftoverModMessage($"{folder}/{file}"));

        if (sizes.MainUncomp > MaxGameEntry || (long)sizes.MainComp + sizes.VramComp > MaxGameEntry)
            throw new InvalidOperationException("This game file cannot be replaced whole.");

        var raw  = new byte[sizes.MainComp];
        var vram = new byte[sizes.VramComp];
        using (var fs = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            fs.ReadExactly(raw);
            fs.ReadExactly(vram);
        }
        byte[]? main = KpxtPacker.Decode(raw, sizes.MainComp != sizes.MainUncomp);
        if (main is null || main.Length != sizes.MainUncomp) throw new InvalidDataException("This game file could not be read.");
        return new GameEntry(main, vram, sizes);
    }

    /// <summary>
    /// Writes the file that carries <paramref name="mainFile"/> as the entry's main
    /// part to <paramref name="outFile"/>, and returns its header sizes.
    /// </summary>
    public static HeaderSizes BuildGameEntry(
        string blobsetPath, string backupPath, ulong hash, string mainFile, string originalMd5, string outFile)
    {
        var original = ReadGameEntry(blobsetPath, backupPath, hash);
        if (!string.Equals(original.MainMd5, originalMd5, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A game file this pack builds on has changed. The pack needs an update for this version of Cricket 26.");
        // An archive has its own dest, which checks every file put into it.
        if (original.Main.AsSpan().StartsWith("M3MP"u8) || original.Vram.AsSpan().StartsWith("M3MP"u8))
            throw new InvalidOperationException("This game file cannot be replaced whole.");

        long length = new FileInfo(mainFile).Length;
        if (length == 0 || length + original.Vram.Length > MaxGameEntry) throw new InvalidDataException("A game file this pack replaces is empty or too large.");
        using (var o = new FileStream(outFile, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var i = new FileStream(mainFile, FileMode.Open, FileAccess.Read, FileShare.Read)) i.CopyTo(o);
            o.Write(original.Vram);
            length = o.Length - original.Vram.Length;
        }
        return new HeaderSizes((int)length, (int)length, original.Sizes.VramComp, original.Sizes.VramUncomp);
    }

    private const long MaxGameEntry = 256L * 1024 * 1024;
    private const string EntryGone  = "Cricket 26 no longer has a file this pack changes. The pack needs an update for this game version.";
    private const string NoOriginal =
        "Extra Cover's saved original of a game file is from an older version of Cricket 26. " +
        "Verify the game files in Steam (Settings → Troubleshooting), then install again.";
}
