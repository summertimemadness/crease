// Modified for Crease Linux, 2026-12-25. See README.md. GPL-3.0-or-later.
using System.Text;

namespace C26Customizer.BlobsetEngine;

public record FileMappingEntry(int Index, string FilePath, string FolderHash, string FileHash);

public record HeaderSizes(int MainComp, int MainUncomp, int VramComp, int VramUncomp);

/// <summary>One file to inject. Null <see cref="Sizes"/> means "uncompressed,
/// no vram" (audio/whole-file default): all sizes derived from file length.</summary>
public record ModFile(string SrcFile, string DestKey, HeaderSizes? Sizes = null);

/// <summary>
/// One game entry a preset replaced, with the header bytes it had beforehand.
/// The app persists these per preset so removing one preset touches only its
/// own entries and leaves other applied presets intact.
/// </summary>
public record AppliedEntry(
    int Index,
    string DestKey,
    string FolderHash,
    string FileHash,
    HeaderSizes Original);

/// <summary>
/// Implements Cricket 26 (BlobsetV4) file mapping and mod apply/restore.
/// All paths stay within the game data directory — path traversal is blocked.
/// </summary>
public static partial class BlobsetEngineV4
{
    // Magic numbers (little-endian int32)
    private const int MagicBlob    = 0x424F4C42; // "BLOB"
    private const int MagicWem     = 1179011410; // RIFF (Wwise WEM)
    private const int MagicBnk     = 1145588546; // BKHD (Wwise BNK)
    private const int MagicConvAnt = unchecked((int)0x766E6F63); // "conv" at offset 20 = mini DDS
    private const int MagicM3mp    = M3mpArchive.Magic;            // "M3MP" UI archive (XAML, Lua, fonts)

    // ── Public API ──────────────────────────────────────────────────────

    /// <summary>
    /// Scans Cricket 26 game files and writes a .mapping index.
    /// Detects WEM and BNK audio files (V4 format, uncompressed).
    /// </summary>
    /// <remarks>
    /// Progress carries Done/Total (files scanned / files in the blobset) as well
    /// as Percent. The UI needs the raw counts: Percent alone is an integer, so a
    /// caller wanting a live file counter or a smooth ETA can only reconstruct a
    /// number that steps in ~1500-file jumps. Only this method reports the wider
    /// shape — apply/restore/extract still use (Percent, File).
    /// </remarks>
    public static async Task<ScanCounters> WriteFileMappingAsync(
        string blobsetPath,
        string mappingPath,
        IProgress<(int Percent, string File, int Done, int Total)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string gameDir = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);
        var counters   = new ScanCounters();

        // Step 1: read header into memory (fast, no Task.Run needed)
        // (the game's own entries; ones Extra Cover added are not the game's to map)
        var (_, hashes, sizes) = ReadBlobsetHeader(blobsetPath);
        int filesCount = StockShape(blobsetPath).FilesCount;

        // Step 2: scan game files on background thread
        var entries = await Task.Run(() => ScanGameFiles(
            gameDir, filesCount, hashes, sizes, progress, cancellationToken, counters), cancellationToken);

        // Step 3: sort alphabetically and write mapping
        entries.Sort((a, b) => string.Compare(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase));

        Directory.CreateDirectory(Path.GetDirectoryName(mappingPath)!);

        using var outFs = new FileStream(mappingPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(outFs, Encoding.ASCII, leaveOpen: false);

        bw.Write(entries.Count);
        foreach (var e in entries)
        {
            bw.Write(e.Index);
            WriteLenString(bw, e.FilePath);
            WriteLenString(bw, e.FolderHash);
            WriteLenString(bw, e.FileHash);
        }

        progress?.Report((100, $"Mapped {entries.Count} moddable files", filesCount, filesCount));
        return counters;
    }

    /// <summary>
    /// Reads a .mapping file and returns all entries.
    /// </summary>
    public static List<FileMappingEntry> ReadFileMapping(string mappingPath)
    {
        var entries = new List<FileMappingEntry>();

        using var fs = new FileStream(mappingPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: false);

        int count = br.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            int index      = br.ReadInt32();
            string path    = ReadLenString(br);
            string folder  = ReadLenString(br);
            string file    = ReadLenString(br);
            entries.Add(new FileMappingEntry(index, path, folder, file));
        }

        return entries;
    }

    /// <summary>
    /// Applies mod files to the game. Backs up originals and patches the blobset header.
    /// Dest keys come from the .mapping — e.g. "sound/wem/62292.wem" or
    /// "textures/boundary_ind_ipl_edengardens_01_col.pc".
    /// </summary>
    /// <remarks>
    /// All-or-nothing. It used to resolve and write one destination at a time,
    /// so a pack whose SECOND destination was missing from the index had already
    /// replaced the first file and patched its header when it failed — and the
    /// app, seeing a failure, recorded nothing, leaving a modded game no removal
    /// path knew about. Now:
    ///   1. every destination, source and header slot is resolved before any
    ///      write (preflight), and free space is checked;
    ///   2. an <see cref="ApplyJournal"/> naming every file about to change is
    ///      written durably;
    ///   3. replacements are staged beside their targets, so installing each is
    ///      a same-volume rename;
    ///   4. any exception rolls every step back; a killed process is rolled back
    ///      by <see cref="RecoverInterruptedApply"/> on the next operation.
    /// On success the journal is left in the committed state holding the applied
    /// entries; the caller deletes it once its own ledger records them.
    /// </remarks>
    public static async Task<List<AppliedEntry>> ApplyModsAsync(
        string blobsetPath,
        string mappingPath,
        string backupPath,
        IEnumerable<ModFile> mods,
        IProgress<(int Percent, string File)>? progress = null,
        CancellationToken cancellationToken = default,
        string? tag = null,
        IReadOnlySet<string>? ownSlots = null)
    {
        string gameDir   = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);
        string gameGuard = gameDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var byPath       = new Dictionary<string, FileMappingEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in ReadFileMapping(mappingPath)) byPath.TryAdd(NormalizeSep(e.FilePath), e);
        var modList      = mods.ToList();

        // Anything a previous, interrupted apply left behind goes first — its
        // backups and header bytes are what this one would otherwise record as
        // "original".
        RecoverInterruptedApply(blobsetPath, backupPath);

        int filesCount   = ReadFilesCount(blobsetPath);
        var headerIndex_ = new HeaderIndex(blobsetPath, filesCount);

        // ── 1. Preflight: resolve everything, write nothing ──────────────────
        var steps   = new List<(JournalStep Step, ModFile Mod)>();
        var claimed = new HashSet<int>();
        long stageBytes = 0, backupBytes = 0;

        foreach (var mod in modList)
        {
            if (IsNewDest(mod.DestKey) || IsEntryDest(mod.DestKey)) throw new InvalidOperationException(NewNeedsSwitch);
            if (!File.Exists(mod.SrcFile))
                throw new FileNotFoundException($"Mod source file not found: {mod.SrcFile}");

            var entry = byPath.GetValueOrDefault(NormalizeSep(mod.DestKey))
                ?? throw new KeyNotFoundException(MissingEntryMessage(mod.DestKey));

            int headerIndex = headerIndex_.Resolve(entry.Index, entry.FolderHash, entry.FileHash);
            if (!claimed.Add(headerIndex))
                throw new InvalidOperationException(
                    $"This pack replaces {mod.DestKey.Replace('\\', '/')} more than once.");

            string gameFile = Path.GetFullPath(Path.Combine(gameDir, entry.FolderHash, entry.FileHash));
            // Block path traversal — require trailing separator so "data-evil/" can't match "data"
            if (!gameFile.StartsWith(gameGuard, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException($"Path traversal blocked: {gameFile}");

            string backupFile  = Path.Combine(backupPath, entry.FolderHash, entry.FileHash);
            bool gameExisted   = File.Exists(gameFile);
            bool createsBackup = gameExisted && !File.Exists(backupFile);
            // A set Extra Cover replaces in place (the camera/gameplay Lua set)
            // holds its own slots already: the header describes its own files,
            // and the backup is the original it saved. Only those slots, as the
            // app names them (`folderHash/fileHash`), skip the check; a slot the
            // set newly takes is checked like any other (2026-11-01: the check
            // refused every Lua set rebuild until the app said which).
            bool ownSlot = ownSlots is not null && ownSlots.Contains($"{entry.FolderHash}/{entry.FileHash}");
            if (!createsBackup && !ownSlot && File.Exists(backupFile))
                RequireCurrentBackup(backupFile, ReadHeaderEntry(blobsetPath, headerIndex, filesCount), entry.FilePath);
            if (createsBackup)
                RequireConsistentFile(gameFile, ReadHeaderEntry(blobsetPath, headerIndex, filesCount), entry.FilePath);

            stageBytes += new FileInfo(mod.SrcFile).Length;
            if (createsBackup) backupBytes += new FileInfo(gameFile).Length;

            steps.Add((new JournalStep
            {
                HeaderIndex   = headerIndex,
                DestKey       = entry.FilePath,
                FolderHash    = entry.FolderHash,
                FileHash      = entry.FileHash,
                // Captured before anything changes, so this preset can be
                // individually reverted later.
                Original      = ReadHeaderEntry(blobsetPath, headerIndex, filesCount),
                GameFile      = gameFile,
                GameExisted   = gameExisted,
                BackupFile    = backupFile,
                CreatesBackup = createsBackup,
                Staged        = gameFile + ".ec-stage",
                Prev          = gameFile + ".ec-prev",
            }, mod));
        }

        string blobsetBackup  = Path.Combine(backupPath, Path.GetFileName(blobsetPath));
        bool createsHeaderBak = !File.Exists(blobsetBackup);
        if (createsHeaderBak) backupBytes += new FileInfo(blobsetPath).Length;
        RequireFreeSpace(gameDir, backupPath, stageBytes, backupBytes);

        // ── 2. Journal, before the first write ───────────────────────────────
        var journal = new ApplyJournal
        {
            Blobset              = Path.GetFullPath(blobsetPath),
            Tag                  = tag,
            HashTable            = HashTableIdentity(blobsetPath),
            CreatedBlobsetBackup = createsHeaderBak,
            Steps                = steps.Select(s => s.Step).ToList(),
        };
        journal.Write(backupPath);

        try
        {
            await Task.Run(() =>
            {
                // ── 3. Stage every replacement beside its target ─────────────
                foreach (var (step, mod) in steps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(Path.GetDirectoryName(step.GameFile)!);
                    CopyDurable(mod.SrcFile, step.Staged);
                }

                if (createsHeaderBak) BackUpHeader(blobsetPath, blobsetBackup);

                // ── 4. Install ───────────────────────────────────────────────
                for (int m = 0; m < steps.Count; m++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (step, mod) = steps[m];

                    if (step.GameExisted)
                    {
                        if (step.CreatesBackup)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(step.BackupFile)!);
                            CopyDurable(step.GameFile, step.BackupFile + ".tmp");
                            File.Move(step.BackupFile + ".tmp", step.BackupFile, overwrite: true);
                        }
                        // Parked, not deleted, so rollback restores it byte-for-byte.
                        File.Move(step.GameFile, step.Prev, overwrite: true);
                    }
                    File.Move(step.Staged, step.GameFile, overwrite: false);

                    // Patch header sizes — default: uncompressed whole file, no vram
                    int fileSize = (int)new FileInfo(step.GameFile).Length;
                    var s = mod.Sizes ?? new HeaderSizes(fileSize, fileSize, 0, 0);
                    PatchHeaderEntry(blobsetPath, step.HeaderIndex, filesCount,
                        s.MainComp, s.MainUncomp, s.VramComp, s.VramUncomp);

                    progress?.Report(((m + 1) * 100 / steps.Count, Path.GetFileName(mod.SrcFile)));
                }
            }, cancellationToken);
        }
        catch (Exception applyError)
        {
            try
            {
                RollBack(journal, blobsetPath, backupPath);
            }
            catch (Exception rollbackError)
            {
                // The journal is still on disk, so the next operation retries the
                // rollback. Say so rather than reporting a clean failure.
                throw new InvalidOperationException(
                    $"{applyError.Message} Extra Cover could not undo the partial change yet " +
                    $"({rollbackError.Message}); it will finish undoing it the next time it runs.",
                    applyError);
            }
            throw;
        }

        // ── 5. Commit ────────────────────────────────────────────────────────
        journal.State = ApplyJournal.Committed;
        journal.Write(backupPath);
        foreach (var (step, _) in steps)
            try { File.Delete(step.Prev); } catch { /* a stray .ec-prev is inert */ }

        return steps.Select(s => new AppliedEntry(
            s.Step.HeaderIndex, s.Step.DestKey, s.Step.FolderHash, s.Step.FileHash, s.Step.Original)).ToList();
    }

    /// <summary>
    /// Rolls back an apply that did not finish, if one is recorded in
    /// <paramref name="backupPath"/>. A committed journal is left for the caller
    /// to adopt. Returns the journal that was found (or null).
    /// </summary>
    public static ApplyJournal? RecoverInterruptedApply(string blobsetPath, string backupPath)
    {
        var journal = ApplyJournal.TryRead(backupPath);
        if (journal is null) return null;
        if (journal.State != ApplyJournal.InProgress)
        {
            // Committed, but the process may have died before its cleanup:
            // finish that (parked files, unowned backups) and leave it for adoption.
            FinishCommitted(journal, backupPath);
            return journal;
        }
        RollBack(journal, blobsetPath, backupPath);
        return journal;
    }

    /// <summary>
    /// Undoes every step of an in-progress journal. Idempotent: each step is
    /// decided by which files exist, so a rollback interrupted part-way can run
    /// again from the top.
    /// </summary>
    private static void RollBack(ApplyJournal journal, string blobsetPath, string backupPath)
    {
        if (!string.Equals(Path.GetFullPath(journal.Blobset), Path.GetFullPath(blobsetPath),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "An interrupted change to a different Cricket 26 install is still pending. " +
                "Point Extra Cover back at that install to finish undoing it.");

        // Across a game update the recorded header slots describe another
        // build, and parked files are older than what Steam just wrote. Only
        // our own leftovers are cleared then; nothing is written into the game.
        bool sameBuild = HashTableIdentity(blobsetPath) == journal.HashTable;
        RollBackHeader(journal, blobsetPath, sameBuild);
        int filesCount = ReadFilesCount(blobsetPath);
        var now = journal.HeaderPrev is null ? null : new HeaderTable(blobsetPath);

        for (int i = journal.Steps.Count - 1; i >= 0; i--)
        {
            var s = journal.Steps[i];
            if (sameBuild)
            {
                if (File.Exists(s.Prev))
                    File.Move(s.Prev, s.GameFile, overwrite: true);
                else if (!s.GameExisted && File.Exists(s.GameFile))
                    File.Delete(s.GameFile);

                if (s.HeaderIndex >= 0 && s.HeaderIndex < filesCount)
                {
                    var at = ReadHashAt(blobsetPath, s.HeaderIndex);
                    if (string.Equals(at.Folder, s.FolderHash, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(at.File, s.FileHash, StringComparison.OrdinalIgnoreCase))
                        PatchHeaderEntry(blobsetPath, s.HeaderIndex, filesCount,
                            s.Original.MainComp, s.Original.MainUncomp,
                            s.Original.VramComp, s.Original.VramUncomp);
                }
            }
            else
            {
                if (File.Exists(s.Prev)) File.Delete(s.Prev);
                // A file this switch added, which the updated game does not have.
                if (s.Kind == StepNew && now is not null && TryHashOf(s.FolderHash, s.FileHash, out ulong added) &&
                    now.Find(added) < 0 && File.Exists(s.GameFile))
                    File.Delete(s.GameFile);
            }

            if (File.Exists(s.Staged)) File.Delete(s.Staged);
            if (s.CreatesBackup)
            {
                if (File.Exists(s.BackupFile)) File.Delete(s.BackupFile);
                if (File.Exists(s.BackupFile + ".tmp")) File.Delete(s.BackupFile + ".tmp");
            }
        }

        if (journal.CreatedBlobsetBackup)
        {
            string blobsetBackup = Path.Combine(backupPath, Path.GetFileName(blobsetPath));
            if (File.Exists(blobsetBackup)) File.Delete(blobsetBackup);
            if (File.Exists(blobsetBackup + ".tmp")) File.Delete(blobsetBackup + ".tmp");
        }

        PruneEmptyDirs(backupPath);
        ApplyJournal.Delete(backupPath);
    }

    /// <summary>Copies a file and forces it to disk before returning.</summary>
    private static void CopyDurable(string source, string destination)
    {
        using (var input  = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
        using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            input.CopyTo(output, 1 << 20);
            output.Flush(flushToDisk: true);
        }
    }

    /// <summary>
    /// Refuses before the first write when the staged replacements and new
    /// backups cannot fit. A disk filling half-way is recoverable now, but
    /// discovering it up front is cheaper and says what to do.
    /// </summary>
    private static void RequireFreeSpace(string gameDir, string backupPath, long stageBytes, long backupBytes)
    {
        // Linux queries free space on the directory itself. Both apply and switch can be first.
        Directory.CreateDirectory(backupPath);
        const long Margin = 64L * 1024 * 1024;
        try
        {
            string gameRoot   = Path.GetFullPath(gameDir);
            string backupRoot = Path.GetFullPath(backupPath);
            bool sameVolume   = string.Equals(gameRoot, backupRoot, StringComparison.OrdinalIgnoreCase);

            void Check(string root, long need)
            {
                if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return;
                long free = new DriveInfo(root).AvailableFreeSpace;
                if (free < need + Margin)
                    throw new IOException(
                        $"Not enough free space on {root.TrimEnd('\\')} to apply this pack " +
                        $"(needs about {(need + Margin) / 1048576} MB, {free / 1048576} MB free).");
            }

            if (sameVolume || OperatingSystem.IsLinux()) Check(gameRoot, stageBytes + backupBytes);
            else { Check(gameRoot, stageBytes); Check(backupRoot, backupBytes); }
        }
        catch (IOException) { throw; }
        catch { /* space could not be measured — the journal still protects the game */ }
    }

    /// <summary>
    /// SHA-256 of the blobset's entry count and hash table. That table names
    /// every entry and is never rewritten by applying a pack (only the size table
    /// is), so it identifies a game build — unlike count and length, which a
    /// patch that reorders or replaces entries can leave unchanged. Entries Extra
    /// Cover added (AppendedEntries.cs) are left out, count included, so adding
    /// them does not look like a game update.
    /// </summary>
    public static string HashTableIdentity(string blobsetPath)
    {
        using var fs = new FileStream(blobsetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: true);
        if (br.ReadUInt32() != (uint)MagicBlob)
            throw new InvalidDataException("Not a V4 blobset file.");
        uint count = br.ReadUInt32();
        if (8 + (long)count * 8L > fs.Length)
            throw new InvalidDataException("Blobset header is truncated.");
        byte[] table = br.ReadBytes(checked((int)count * 8));
        if (table.Length != (long)count * 8L) throw new InvalidDataException("Blobset header is truncated.");
        int marker = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(table).IndexOf(AppendedMarker);
        if (marker >= 0) count = (uint)marker;

        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        Span<byte> countBytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(countBytes, count);
        sha.AppendData(countBytes);
        sha.AppendData(table, 0, (int)count * 8);
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Resolves dest keys to blobset entries and reads their current header bytes
    /// WITHOUT writing anything. Used by `apply --dry-run` so the app can detect a
    /// collision with an already-applied preset before it changes a single byte.
    /// </summary>
    public static List<AppliedEntry> ResolveEntries(
        string blobsetPath, string mappingPath, IEnumerable<string> destKeys)
    {
        var mappingList = ReadFileMapping(mappingPath);
        int filesCount  = ReadFilesCount(blobsetPath);
        var resolved    = new List<AppliedEntry>();
        var headerIdx   = new HeaderIndex(blobsetPath, filesCount);

        foreach (string destKey in destKeys)
        {
            if (IsNewDest(destKey) || IsEntryDest(destKey)) throw new InvalidOperationException(NewNeedsSwitch);
            string normalizedKey = NormalizeSep(destKey);
            var entry = mappingList.Find(e =>
                string.Equals(NormalizeSep(e.FilePath), normalizedKey, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException(MissingEntryMessage(destKey));

            int headerIndex = headerIdx.Resolve(entry.Index, entry.FolderHash, entry.FileHash);

            resolved.Add(new AppliedEntry(
                headerIndex, entry.FilePath, entry.FolderHash, entry.FileHash,
                ReadHeaderEntry(blobsetPath, headerIndex, filesCount)));
        }
        return resolved;
    }

    /// <summary>
    /// Reverts just the entries belonging to one preset: puts each backed-up
    /// original back and rewrites that entry's 16 header bytes to what they were
    /// before it was applied. Other applied presets are untouched.
    ///
    /// Backup files are shared by hash path, so a file is only moved back when
    /// this preset is its last remaining owner — <paramref name="keepBackupOf"/>
    /// lists hash paths still claimed by other presets.
    /// </summary>
    /// <returns>
    /// How many entries were put back, and how many were skipped because their
    /// backup no longer matches the header bytes recorded with it — the shape of
    /// "Cricket 26 updated this file while the pack was applied".
    /// </returns>
    public static async Task<(int Restored, int Skipped)> RestoreEntriesAsync(
        string blobsetPath,
        string backupPath,
        IEnumerable<AppliedEntry> entries,
        ISet<string>? keepBackupOf = null,
        IProgress<(int Percent, string File)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string gameDir = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);
        int filesCount = ReadFilesCount(blobsetPath);
        var list       = entries.ToList();
        int restored   = 0;
        int skipped    = 0;
        var headerIdx  = new HeaderIndex(blobsetPath, filesCount);

        await Task.Run(() =>
        {
            string gameDirGuard = gameDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            for (int i = 0; i < list.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var e = list[i];
                // An added entry has no original to put back; a switch removes it.
                if (IsNewDest(e.DestKey)) { skipped++; continue; }

                string rel        = Path.Combine(e.FolderHash, e.FileHash);
                string backupFile = Path.Combine(backupPath, rel);
                string gameFile   = Path.GetFullPath(Path.Combine(gameDir, rel));

                if (!gameFile.StartsWith(gameDirGuard, StringComparison.OrdinalIgnoreCase))
                    continue; // corrupt ledger — never write outside the game dir

                // Same hazard as apply: the ledger's index was recorded against
                // the blobset as it was at apply time, and a game update can move
                // an entry. Restoring on the stale index would put this pack's
                // original sizes onto some unrelated file's header.
                int headerIndex = headerIdx.Resolve(e.Index, e.FolderHash, e.FileHash);

                bool shared = keepBackupOf?.Contains(rel.Replace('\\', '/')) == true;

                if (File.Exists(backupFile))
                {
                    // A backup is only safe to put back if it still matches the
                    // header bytes recorded alongside it. When Cricket 26 updates
                    // a file we had modded, the backup is the OLD version's
                    // content while the header now describes the new one —
                    // writing it back would leave the game reading one version's
                    // bytes through another version's sizes. Skip those: the file
                    // Steam wrote is already the correct original, so doing
                    // nothing is the right answer, and the alternative is the
                    // corruption this whole check exists to avoid.
                    long expected = (long)e.Original.MainComp + e.Original.VramComp;
                    long actual   = new FileInfo(backupFile).Length;

                    if (actual != expected)
                    {
                        skipped++;
                        if (!shared) { try { File.Delete(backupFile); } catch { /* best-effort */ } }
                        progress?.Report(((i + 1) * 100 / Math.Max(1, list.Count), e.DestKey));
                        continue;   // leave both the file and the header alone
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(gameFile)!);
                    if (shared) File.Copy(backupFile, gameFile, overwrite: true);
                    else        File.Move(backupFile, gameFile, overwrite: true);
                    restored++;
                }

                // Header bytes go back whenever the file on disk is (or already
                // was) the original — including the no-backup case, where another
                // owner of this shared hash path put the file back first. The one
                // case that must NOT reach here is the stale-backup skip above:
                // there the modded file is still on disk, and resetting its sizes
                // is precisely the corruption this is guarding against.
                PatchHeaderEntry(blobsetPath, headerIndex, filesCount,
                    e.Original.MainComp, e.Original.MainUncomp,
                    e.Original.VramComp, e.Original.VramUncomp);

                progress?.Report(((i + 1) * 100 / Math.Max(1, list.Count), e.DestKey));
            }

            PruneEmptyDirs(backupPath);
        }, cancellationToken);

        return (restored, skipped);
    }

    // Leaves the backup root in place; only clears hash subfolders it emptied.
    private static void PruneEmptyDirs(string backupPath)
    {
        if (!Directory.Exists(backupPath)) return;
        foreach (string dir in Directory.GetDirectories(backupPath))
        {
            try
            {
                if (Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir);
            }
            catch { /* best-effort */ }
        }
    }

    /// <summary>
    /// Restores all original game files from backup and removes the backup directory.
    /// </summary>
    public static async Task RestoreAsync(
        string blobsetPath,
        string backupPath,
        IProgress<(int Percent, string File)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string gameDir       = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);
        string blobsetBackup = Path.Combine(backupPath, Path.GetFileName(blobsetPath));

        await Task.Run(() =>
        {
            // Restore the blobset header — but ONLY if it still describes this
            // version of the game. This copy is the whole index, so putting a
            // pre-update backup over a post-update blobset does not "revert a
            // mod", it replaces Cricket 26's entire file table with one from a
            // build that no longer exists on disk. Nothing after that point can
            // read the game correctly, including us. A mismatch means the update
            // already replaced the header with a pristine one, so leaving it
            // alone is both the safe answer and the correct one.
            RemoveAllAppended(blobsetPath);
            if (File.Exists(blobsetBackup) && SameBlobsetVersion(blobsetBackup, blobsetPath))
                File.Copy(blobsetBackup, blobsetPath, overwrite: true);

            if (!Directory.Exists(backupPath)) return;

            string blobsetFilename = Path.GetFileName(blobsetPath);
            // Only hash-path backups (<folder>/<file>) go back into the game. The
            // header copy is handled above, and the recovery journal plus any
            // half-written .tmp are bookkeeping that must never land in the data
            // folder.
            var backupFiles = Directory.GetFiles(backupPath, "*", SearchOption.AllDirectories)
                .Where(f => !string.Equals(Path.GetFileName(f), blobsetFilename, StringComparison.OrdinalIgnoreCase))
                .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .Where(f => Path.GetDirectoryName(Path.GetRelativePath(backupPath, f)) is { Length: > 0 })
                .ToList();

            for (int i = 0; i < backupFiles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string backupFile  = backupFiles[i];
                string relative    = Path.GetRelativePath(backupPath, backupFile);
                string destination = Path.GetFullPath(Path.Combine(gameDir, relative));

                // Block path traversal from corrupt backup
                string gameDirGuard = gameDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!destination.StartsWith(gameDirGuard, StringComparison.OrdinalIgnoreCase))
                    continue;

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(backupFile, destination, overwrite: true);

                int pct = (i + 1) * 100 / backupFiles.Count;
                progress?.Report((pct, Path.GetFileName(backupFile)));
            }

            // Clean up backup folder
            try { Directory.Delete(backupPath, recursive: true); } catch { /* best-effort */ }

        }, cancellationToken);
    }

    /// <summary>
    /// Copies every mapped audio file out of the game into a flat folder for
    /// cataloging: &lt;index&gt;.wem / &lt;index&gt;.bnk. WEMs embedded inside BNK
    /// soundbanks (DIDX/DATA chunks) are additionally unpacked flat as
    /// bnk&lt;index&gt;_&lt;wemId&gt;.wem — that's where short SFX and stingers live.
    /// Flat output keeps downstream tooling (convert_wems.bat) working as-is.
    /// </summary>
    public static async Task<(int Wems, int Bnks, int EmbeddedWems)> ExtractAudioAsync(
        string blobsetPath,
        string mappingPath,
        string outDir,
        IProgress<(int Percent, string File)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string gameDir = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);
        var entries    = ReadFileMapping(mappingPath);

        return await Task.Run(() =>
        {
            Directory.CreateDirectory(outDir);
            int wems = 0, bnks = 0, embedded = 0;

            for (int i = 0; i < entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var entry      = entries[i];
                string source  = Path.Combine(gameDir, entry.FolderHash, entry.FileHash);
                if (!File.Exists(source)) continue;

                string ext = Path.GetExtension(entry.FilePath);
                // Mapping also carries texture entries — audio extraction skips them
                if (!ext.Equals(".wem", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".bnk", StringComparison.OrdinalIgnoreCase)) continue;
                string destName = $"{entry.Index}{ext}";
                File.Copy(source, Path.Combine(outDir, destName), overwrite: true);

                if (ext.Equals(".bnk", StringComparison.OrdinalIgnoreCase))
                {
                    bnks++;
                    embedded += ExtractBnkEmbeddedWems(source, outDir, $"bnk{entry.Index}_");
                }
                else
                {
                    wems++;
                }

                if ((i & 0xF) == 0 || i == entries.Count - 1)
                    progress?.Report(((i + 1) * 100 / entries.Count, destName));
            }

            return (wems, bnks, embedded);
        }, cancellationToken);
    }

    /// <summary>
    /// Unpacks WEMs embedded in a Wwise soundbank. BNK layout is a chunk list
    /// ([4cc][u32 len][payload]): DIDX holds 12-byte records (id, offset, size)
    /// pointing into the DATA chunk. Returns the number of WEMs written.
    /// </summary>
    private static int ExtractBnkEmbeddedWems(string bnkPath, string outDir, string filePrefix)
    {
        byte[] bnk = File.ReadAllBytes(bnkPath);
        int pos = 0;
        (int offset, int length)? didx = null, data = null;

        while (pos + 8 <= bnk.Length)
        {
            string tag = Encoding.ASCII.GetString(bnk, pos, 4);
            int len    = BitConverter.ToInt32(bnk, pos + 4);
            if (len < 0 || pos + 8 + len > bnk.Length) break; // corrupt chunk — stop

            if (tag == "DIDX") didx = (pos + 8, len);
            if (tag == "DATA") data = (pos + 8, len);
            pos += 8 + len;
        }

        if (didx is null || data is null || didx.Value.length < 12) return 0;

        int count = 0;
        for (int rec = didx.Value.offset; rec + 12 <= didx.Value.offset + didx.Value.length; rec += 12)
        {
            uint id     = BitConverter.ToUInt32(bnk, rec);
            int  offset = BitConverter.ToInt32(bnk, rec + 4);
            int  size   = BitConverter.ToInt32(bnk, rec + 8);

            if (offset < 0 || size <= 0 || data.Value.offset + offset + size > data.Value.offset + data.Value.length)
                continue; // record points outside DATA — skip

            using var fs = new FileStream(Path.Combine(outDir, $"{filePrefix}{id}.wem"), FileMode.Create, FileAccess.Write);
            fs.Write(bnk, data.Value.offset + offset, size);
            count++;
        }

        return count;
    }

    /// <summary>
    /// Reads the V4 blobset header: per-entry hash path parts and the four
    /// size fields (main/vram × compressed/uncompressed).
    /// </summary>
    internal static (
        int FilesCount,
        (string Folder, string File)[] Hashes,
        (uint MainComp, uint MainUncomp, uint VramComp, uint VramUncomp)[] Sizes)
        ReadBlobsetHeader(string blobsetPath)
    {
        using var fs = new FileStream(blobsetPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: false);

        uint magic = br.ReadUInt32();
        if (magic != (uint)MagicBlob)
            throw new InvalidDataException($"Not a V4 blobset file (magic 0x{magic:X8})");

        int filesCount = (int)br.ReadUInt32();
        var hashes = new (string, string)[filesCount];
        var sizes  = new (uint, uint, uint, uint)[filesCount];

        for (int i = 0; i < filesCount; i++)
        {
            ulong h = br.ReadUInt64();
            byte[] b = BitConverter.GetBytes(h);
            hashes[i] = (
                b[7].ToString("x2"),
                $"{b[6]:x2}{b[5]:x2}{b[4]:x2}{b[3]:x2}{b[2]:x2}{b[1]:x2}{b[0]:x2}"
            );
        }

        for (int i = 0; i < filesCount; i++)
            sizes[i] = (br.ReadUInt32(), br.ReadUInt32(), br.ReadUInt32(), br.ReadUInt32());

        return (filesCount, hashes, sizes);
    }

    // ── Private helpers ─────────────────────────────────────────────────

    /// <summary>
    /// What the scan had to skip, and why. Silently dropping an entry used to be
    /// invisible until an apply failed with "No mapping entry for ..." — these
    /// counts make the same information available at the moment it is learned.
    /// </summary>
    public sealed class ScanCounters
    {
        private int _missing, _unreadable, _mismatched;

        /// <summary>Header names a chunk file that is not on disk.</summary>
        public int MissingCount => _missing;
        /// <summary>Looks like a texture, but its mini-TXPK header would not parse.</summary>
        public int UnreadableCount => _unreadable;
        /// <summary>On-disk size disagrees with the header's own declared sizes.</summary>
        public int MismatchedCount => _mismatched;

        internal void Missing()    => Interlocked.Increment(ref _missing);
        internal void Unreadable() => Interlocked.Increment(ref _unreadable);
        internal void Mismatched() => Interlocked.Increment(ref _mismatched);
    }

    private static List<FileMappingEntry> ScanGameFiles(
        string gameDir,
        int filesCount,
        (string folder, string file)[] hashes,
        (uint mainComp, uint mainUncomp, uint vramComp, uint vramUncomp)[] sizes,
        IProgress<(int Percent, string File, int Done, int Total)>? progress,
        CancellationToken cancellationToken,
        ScanCounters counters)
    {
        // The scan is I/O-bound (a small read per game file, 100k+ files) —
        // parallelising it cuts wall time several-fold on SSDs.
        var entries   = new System.Collections.Concurrent.ConcurrentBag<FileMappingEntry>();
        var textures  = new System.Collections.Concurrent.ConcurrentBag<(int Index, string Name, string Folder, string File)>();
        int processed = 0;

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 4, 16),
            CancellationToken      = cancellationToken,
        };

        try
        {
            Parallel.For(0, filesCount, options, i =>
            {
                ScanOneFile(gameDir, i, hashes[i], sizes[i], entries, textures, counters);

                int done = Interlocked.Increment(ref processed);
                // Every 256 files: frequent enough that a file counter reads as
                // live (~10 updates/s on a typical scan) and an ETA has fresh
                // data to work from, still only ~600 lines for a 150k blobset.
                if ((done & 0xFF) == 0)
                    progress?.Report((done * 100 / filesCount, hashes[i].file, done, filesCount));
            });
        }
        catch (OperationCanceledException) { /* partial scan discarded by caller */ }

        // Resolve duplicate texture names deterministically regardless of scan
        // order: the lowest blobset index keeps the plain name, later ones get
        // a "~<index>" suffix. Keeps mapping keys stable across re-indexes.
        var texNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result   = entries.ToList();
        foreach (var t in textures.OrderBy(t => t.Index))
        {
            string name = texNames.Add(t.Name) ? t.Name : $"{t.Name}~{t.Index}";
            result.Add(new FileMappingEntry(t.Index, Path.Combine("textures", name), t.Folder, t.File));
        }
        return result;
    }

    private static void ScanOneFile(
        string gameDir,
        int i,
        (string folder, string file) hash,
        (uint mainComp, uint mainUncomp, uint vramComp, uint vramUncomp) size,
        System.Collections.Concurrent.ConcurrentBag<FileMappingEntry> entries,
        System.Collections.Concurrent.ConcurrentBag<(int, string, string, string)> textures,
        ScanCounters counters)
    {
        var (mainComp, mainUncomp, vramComp, vramUncomp) = size;

        string filePath = Path.Combine(gameDir, hash.folder, hash.file);
        if (!File.Exists(filePath)) { counters.Missing(); return; }

        // A chunk file is exactly its two header-declared parts laid end to end.
        // When it isn't, the payload on disk and the header describing it come
        // from different versions of the game — the fingerprint of "Cricket 26
        // was updated while mods were applied", where Steam restores the blobset
        // header but leaves the modded chunk files in place. Worth counting: it
        // is the difference between "your index is stale" and "your game files
        // are", which need completely different fixes.
        try
        {
            if (new FileInfo(filePath).Length != (long)mainComp + vramComp) counters.Mismatched();
        }
        catch { /* size is a diagnostic, never a reason to drop an entry */ }

        // Entries with vram data are textures — single-DDS mini-TXPKs get
        // collected raw here; duplicate names are resolved deterministically
        // after the parallel scan completes.
        if (vramUncomp != 0)
        {
            string? texName = TextureExtractor.TryReadName(filePath, mainComp != mainUncomp);
            if (texName is not null)
            {
                textures.Add((i, texName, hash.folder, hash.file));
                return;
            }

            // Not a single texture: a KPXT container holding many. Keyed by the
            // content of its directory, so every byte-identical copy the game
            // ships (one per stadium using that art) lands under one prefix —
            // that is how apply finds all of them. The index keeps the key unique.
            byte[]? main = KpxtPacker.TryReadMain(filePath, mainComp, mainUncomp);
            if (main is not null)
                entries.Add(new FileMappingEntry(i, ContainerKey(KpxtPacker.ContentId(main), i), hash.folder, hash.file));
            else
                counters.Unreadable();
            return;
        }

        // Audio files (WEM/BNK) are uncompressed and have no vram data
        if (mainComp != mainUncomp) return;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 4) return;

            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: false);

            // Skip mini DDS TXPK (has "conv" at offset 20)
            if (fs.Length > 24)
            {
                fs.Position = 20;
                int convCheck = br.ReadInt32();
                if (convCheck == MagicConvAnt) return;
            }

            fs.Position = 0;
            int magic = br.ReadInt32();

            string? friendlyName = magic switch
            {
                MagicWem => Path.Combine("sound", "wem", $"{i}.wem"),
                MagicBnk => Path.Combine("sound", "bnk", $"{i}.bnk"),
                // UI archives are keyed by index only; nothing addresses them by
                // key. A HUD dest names a file INSIDE one (m3mp/<anchor>/<path>)
                // and FindM3mpArchive picks the archive holding it, so a game
                // update that renumbers entries needs a re-index, not a new pack.
                MagicM3mp => Path.Combine("m3mp", i.ToString()),
                _        => null
            };

            if (friendlyName is not null)
                entries.Add(new FileMappingEntry(i, friendlyName, hash.folder, hash.file));
        }
        catch { /* skip unreadable file */ }
    }

    /// <summary>
    /// Mapping key of one KPXT container: <c>containers/&lt;contentId&gt;/&lt;index&gt;</c>.
    /// Every copy with the same content shares the prefix up to the index.
    /// </summary>
    public static string ContainerKey(string contentId, int index) =>
        Path.Combine("containers", contentId.ToLowerInvariant(), index.ToString());

    /// <summary>The mapping rows for every copy of one container's content.</summary>
    public static List<FileMappingEntry> ContainerCopies(List<FileMappingEntry> mapping, string contentId)
    {
        string prefix = NormalizeSep($"containers/{contentId.ToLowerInvariant()}/");
        return mapping.Where(e => NormalizeSep(e.FilePath).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                      .OrderBy(e => e.Index).ToList();
    }

    /// <summary>Whether this mapping was built by an engine that indexes KPXT containers.</summary>
    public static bool IndexesContainers(List<FileMappingEntry> mapping) =>
        mapping.Any(e => NormalizeSep(e.FilePath).StartsWith(NormalizeSep("containers/"), StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether this mapping was built by an engine that indexes M3MP UI archives.</summary>
    public static bool IndexesM3mp(List<FileMappingEntry> mapping) =>
        mapping.Any(e => NormalizeSep(e.FilePath).StartsWith(NormalizeSep("m3mp/"), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The one M3MP archive holding a file named <paramref name="anchor"/> (an
    /// archive path, or its last segment), with the file to read it from: the
    /// backed-up original when Extra Cover has already replaced the entry, so a
    /// HUD is always compiled and rebuilt from the game's own archive.
    /// </summary>
    public static (FileMappingEntry Entry, string BaseFile, M3mpArchive? Archive) FindM3mpArchive(
        List<FileMappingEntry> mapping, string blobsetPath, string backupPath, string anchor, bool load = true)
    {
        string gameDir = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);
        var hits = new List<(FileMappingEntry, string)>();
        foreach (var e in mapping)
        {
            if (!NormalizeSep(e.FilePath).StartsWith(NormalizeSep("m3mp/"), StringComparison.OrdinalIgnoreCase)) continue;
            string backupFile = Path.Combine(backupPath, e.FolderHash, e.FileHash);
            string baseFile = File.Exists(backupFile) ? backupFile : Path.Combine(gameDir, e.FolderHash, e.FileHash);
            var names = M3mpArchive.TryReadNames(baseFile);
            if (names is null) continue;
            if (names.Any(n => string.Equals(n, anchor, StringComparison.OrdinalIgnoreCase)
                            || n.EndsWith("/" + anchor, StringComparison.OrdinalIgnoreCase)))
                hits.Add((e, baseFile));
        }
        if (hits.Count == 0)
            throw new InvalidOperationException(IndexesM3mp(mapping)
                ? "The game's interface changed in a Cricket 26 update. This HUD pack needs an update for the new game version."
                : "Extra Cover's game index is from an older version and doesn't include the game's interface yet. " +
                  "Re-index from Settings, then try again.");
        if (hits.Count > 1)
            throw new InvalidOperationException($"More than one interface archive holds {anchor}; refusing to guess.");
        var (entry, file) = hits[0];
        return (entry, file, load ? M3mpArchive.Read(File.ReadAllBytes(file)) : null);
    }

    /// <summary>
    /// The 16 header bytes of a mapped entry, resolving the mapping's cached
    /// index by hash first (see <see cref="HeaderIndex"/>).
    /// </summary>
    public static HeaderSizes ReadEntrySizes(string blobsetPath, FileMappingEntry entry)
    {
        int filesCount = ReadFilesCount(blobsetPath);
        int index = new HeaderIndex(blobsetPath, filesCount).Resolve(entry.Index, entry.FolderHash, entry.FileHash);
        return ReadHeaderEntry(blobsetPath, index, filesCount);
    }

    /// <summary>
    /// The header bytes of many mapped entries from one read of the header,
    /// resolved by hash. An entry the header no longer holds is left out.
    /// </summary>
    public static Dictionary<FileMappingEntry, HeaderSizes> ReadEntrySizesMany(
        string blobsetPath, IEnumerable<FileMappingEntry> entries)
    {
        var (_, hashes, sizes) = ReadBlobsetHeader(blobsetPath);
        var byHash = new Dictionary<string, int>(hashes.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < hashes.Length; i++) byHash.TryAdd($"{hashes[i].Folder}/{hashes[i].File}", i);

        var result = new Dictionary<FileMappingEntry, HeaderSizes>();
        foreach (var e in entries)
        {
            if (!byHash.TryGetValue($"{e.FolderHash}/{e.FileHash}", out int i)) continue;
            var s = sizes[i];
            result[e] = new HeaderSizes((int)s.MainComp, (int)s.MainUncomp, (int)s.VramComp, (int)s.VramUncomp);
        }
        return result;
    }

    private static int ReadFilesCount(string blobsetPath)
    {
        using var fs = new FileStream(blobsetPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: false);
        br.ReadUInt32(); // magic
        return (int)br.ReadUInt32();
    }

    /// <summary>
    /// The message a user sees when a pack names a game file the index doesn't
    /// have. "No mapping entry for: textures/x" was accurate and useless — it
    /// named an internal artefact and gave no idea what to do. In practice this
    /// almost always means the game was updated while packs were applied, which
    /// leaves modded files behind that the re-index then can't read.
    /// </summary>
    public static string MissingEntryMessage(string destKey) =>
        $"Cricket 26's index has no entry for \"{destKey}\". This usually means the game " +
        "was updated while packs were still applied. Verify the game files in Steam " +
        "(right-click Cricket 26 → Properties → Installed Files → Verify integrity), " +
        "then re-index from Settings.";

    private const string NewNeedsSwitch = "This game file can only be changed together with the rest of its set.";

    /// <summary>
    /// Do two blobset files describe the same game build? Entry count and byte
    /// length are NOT enough on their own: an update that reorders or replaces
    /// entries can leave both unchanged, and copying the old header over it then
    /// swaps in a file table for content that is no longer on disk. The hash
    /// table is what names the entries, and applying a pack never rewrites it,
    /// so it has to match as well.
    /// </summary>
    private static bool SameBlobsetVersion(string a, string b)
    {
        try
        {
            return StockShape(a) == StockShape(b)
                && HashTableIdentity(a) == HashTableIdentity(b);
        }
        catch { return false; }   // unreadable backup is never safe to trust
    }

    /// <summary>Reads the folder/file hash pair the blobset header holds at one index.</summary>
    private static (string Folder, string File) ReadHashAt(string blobsetPath, int index)
    {
        using var fs = new FileStream(blobsetPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Position = 8L + ((long)index * 8L);
        Span<byte> b = stackalloc byte[8];
        if (fs.Read(b) < 8) return ("", "");
        return (
            b[7].ToString("x2"),
            $"{b[6]:x2}{b[5]:x2}{b[4]:x2}{b[3]:x2}{b[2]:x2}{b[1]:x2}{b[0]:x2}"
        );
    }

    /// <summary>
    /// Confirms the mapping's cached index still addresses the entry it was built
    /// for, and re-resolves it by hash when it does not.
    /// </summary>
    /// <remarks>
    /// The mapping addresses header entries BY INDEX, but a game update can move
    /// an entry without changing the file count or the blobset's size — the two
    /// things our staleness check compares. Patching the cached index then writes
    /// this mod's sizes over an unrelated file's header: the game reads garbage
    /// for a file nobody touched, and nothing anywhere reports an error. Upstream
    /// Blobset-Tools hit the same class of bug and fixed it the same way in
    /// 1.1.9.45 ("random game crashes after an update"): treat the index as a
    /// hint, and let the folder/file hash — which is what actually identifies the
    /// content — have the final say.
    /// </remarks>
    /// <remarks>
    /// The full-header lookup is built at most once per operation and only if some
    /// entry actually needs it. Resolving each entry independently would re-read
    /// and re-string 153k hash pairs per mod file — fine for one, minutes for a
    /// pack, and the cost lands exactly when things are already going wrong.
    /// </remarks>
    private sealed class HeaderIndex
    {
        private readonly string _blobsetPath;
        private readonly int _filesCount;
        private Dictionary<string, int>? _byHash;

        public HeaderIndex(string blobsetPath, int filesCount)
        {
            _blobsetPath = blobsetPath;
            _filesCount  = filesCount;
        }

        private static string Key(string folderHash, string fileHash) =>
            $"{folderHash}/{fileHash}".ToLowerInvariant();

        public int Resolve(int cachedIndex, string folderHash, string fileHash)
        {
            if (cachedIndex >= 0 && cachedIndex < _filesCount)
            {
                var at = ReadHashAt(_blobsetPath, cachedIndex);
                if (string.Equals(at.Folder, folderHash, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(at.File,   fileHash,   StringComparison.OrdinalIgnoreCase))
                    return cachedIndex;
            }

            if (_byHash is null)
            {
                var (_, hashes, _) = ReadBlobsetHeader(_blobsetPath);
                _byHash = new Dictionary<string, int>(hashes.Length);
                for (int i = 0; i < hashes.Length; i++)
                    _byHash[Key(hashes[i].Folder, hashes[i].File)] = i;
            }

            if (_byHash.TryGetValue(Key(folderHash, fileHash), out int found)) return found;

            throw new InvalidOperationException(
                $"The game file this pack replaces ({folderHash}/{fileHash}) is no longer in " +
                "Cricket 26's index. Re-index from Settings; if that doesn't help, this pack " +
                "needs an update for the current game version.");
        }
    }

    /// <summary>
    /// Reads an entry's 16 header bytes. Captured before patching so a single
    /// preset can be removed later without restoring the whole header — which is
    /// what makes more than one preset applyable at a time.
    /// </summary>
    /// <summary>
    /// A backup is the original of a file only for the game build it was taken
    /// from. When a pack goes onto a slot nothing in the ledger holds, the header
    /// still describes that original, so a backup of another length is from
    /// before a game update (2026-10-29: reinstalls built cameras from the old
    /// build's Lua and wrote them into the new game). Refused, never trusted.
    /// </summary>
    internal static void RequireCurrentBackup(string backupFile, HeaderSizes live, string destKey)
    {
        if (StaleBackup(backupFile, live))
            throw new InvalidOperationException(StaleBackupMessage(destKey));
    }

    internal static bool StaleBackup(string backupFile, HeaderSizes live) =>
        new FileInfo(backupFile).Length != (long)live.MainComp + live.VramComp;

    internal static string StaleBackupMessage(string destKey) =>
        $"Extra Cover's saved original of {destKey.Replace('\\', '/')} is from an older version of Cricket 26. " +
        "Restart Extra Cover so it can catch up with the game update. If this keeps happening, " +
        "verify the game files in Steam.";

    /// <summary>
    /// A file that disagrees with its own header slot is not an original: it
    /// is a mod left behind when Steam rewrote the header (a game update) and
    /// nothing knows its original any more (no backup: a new PC, a cleaned
    /// AppData). Backing it up would record the mod as the stock file, and
    /// removal would later "restore" the mod. Refused; only Steam can repair it.
    /// Stock files always agree with the header, which the switch also verifies.
    /// </summary>
    internal static void RequireConsistentFile(string gameFile, HeaderSizes live, string destKey)
    {
        if (LeftoverFile(gameFile, live))
            throw new InvalidOperationException(LeftoverModMessage(destKey));
    }

    internal static bool LeftoverFile(string gameFile, HeaderSizes live) =>
        File.Exists(gameFile) && new FileInfo(gameFile).Length != (long)live.MainComp + live.VramComp;

    public static string LeftoverModMessage(string destKey) =>
        $"The game's copy of {destKey.Replace('\\', '/')} still holds a mod from before the last Cricket 26 update, " +
        "which Extra Cover did not install or can no longer undo. Verify the game files in Steam " +
        "(Settings → Troubleshooting), then install again.";

    /// <summary>How many of these game files disagree with their header slot (mods left behind).</summary>
    public static int CountLeftovers(string blobsetPath, IEnumerable<(string Folder, string File)> files)
    {
        var (_, hashes, sizes) = ReadBlobsetHeader(blobsetPath);
        var slot = new Dictionary<string, int>(hashes.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < hashes.Length; i++) slot[$"{hashes[i].Folder}/{hashes[i].File}"] = i;
        string gameDir = Path.GetDirectoryName(Path.GetFullPath(blobsetPath))!;
        int n = 0;
        foreach (var (folder, file) in files)
        {
            if (!slot.TryGetValue($"{folder}/{file}", out int i)) continue;
            var f = new FileInfo(Path.Combine(gameDir, folder, file));
            if (f.Exists && f.Length != (long)sizes[i].MainComp + sizes[i].VramComp) n++;
        }
        return n;
    }

    internal static HeaderSizes ReadHeaderEntry(string blobsetPath, int entryIndex, int filesCount)
    {
        long dataOffset = 8L + ((long)filesCount * 8L);
        long position   = dataOffset + ((long)entryIndex * 16L);

        using var fs = new FileStream(blobsetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Position = position;
        using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: false);
        return new HeaderSizes(br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
    }

    private static void PatchHeaderEntry(
        string blobsetPath,
        int entryIndex,
        int filesCount,
        int mainComp,
        int mainUncomp,
        int vramComp,
        int vramUncomp)
    {
        long dataOffset = 8L + ((long)filesCount * 8L);
        long position   = dataOffset + ((long)entryIndex * 16L);

        using var fs = new FileStream(blobsetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fs.Position = position;
        using var bw = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: false);
        bw.Write(mainComp);
        bw.Write(mainUncomp);
        bw.Write(vramComp);
        bw.Write(vramUncomp);
    }

    // Length-prefixed ASCII string: [byte len][N bytes]
    private static void WriteLenString(BinaryWriter bw, string s)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(s);
        if (bytes.Length > 255)
            throw new ArgumentException($"String too long for mapping: {s}");
        bw.Write((byte)bytes.Length);
        bw.Write(bytes);
    }

    private static string ReadLenString(BinaryReader br)
    {
        byte len  = br.ReadByte();
        byte[] b  = br.ReadBytes(len);
        return Encoding.ASCII.GetString(b);
    }

    private static string NormalizeSep(string path)
        => path.Replace('/', Path.DirectorySeparatorChar);
}
