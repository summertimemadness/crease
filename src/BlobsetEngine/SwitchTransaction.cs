// Modified for Crease Linux, 2026-12-25. See README.md. GPL-3.0-or-later.
using System.Text;

namespace C26Customizer.BlobsetEngine;

/// <summary>One ledger record leaving the game in a switch: its tag and the entries it recorded.</summary>
public sealed record SwitchRemoval(string Tag, IReadOnlyList<AppliedEntry> Entries);

/// <summary>One pack entering the game in a switch: its tag and its built mod files.</summary>
public sealed record SwitchApply(string Tag, IReadOnlyList<ModFile> Mods);

/// <summary>Why one pack of a switch cannot go in. <c>Code</c> is a fixed category.</summary>
public sealed record SwitchRefusal(string Tag, string Code, string Message);

/// <summary>A switch refused before any write, naming each pack that stopped it.</summary>
public sealed class SwitchRefusedException : Exception
{
    public IReadOnlyList<SwitchRefusal> Refusals { get; }

    public SwitchRefusedException(IReadOnlyList<SwitchRefusal> refusals)
        : base(refusals.Count == 1
            ? refusals[0].Message
            : $"{refusals.Count} problems stop this change. First: {refusals[0].Message}")
    {
        Refusals = refusals;
    }
}

/// <summary>What a committed switch did. <c>Applied</c> holds each entering tag's ledger entries.</summary>
public sealed record SwitchOutcome(
    IReadOnlyDictionary<string, List<AppliedEntry>> Applied,
    IReadOnlyList<string> Removed,
    int Restored,
    int Replaced,
    int Skipped);

public static partial class BlobsetEngineV4
{
    private const string StepApply         = "apply";
    private const string StepReplace       = "replace";
    private const string StepRestore       = "restore";
    private const string StepRestoreHeader = "restore-header";
    private const string StepNew           = "new";          // an entry the game does not have, added
    private const string StepRemoveNew     = "remove-new";   // one of those taken out again

    /// <summary>One planned step, plus what the journal does not need to hold.</summary>
    private sealed class PlannedStep
    {
        public required JournalStep Step;
        /// <summary>File copied to <see cref="JournalStep.Staged"/>: a pack file, or the backup for a restore.</summary>
        public string? Source;
        /// <summary>Whether the file on disk must match the header after install.</summary>
        public bool VerifyFile;
    }

    private sealed class SwitchPlan
    {
        public readonly List<PlannedStep> Steps = new();
        public readonly List<SwitchRefusal> Refusals = new();
        /// <summary>Hash paths whose backup goes once the switch commits.</summary>
        public readonly List<string> DropBackups = new();
        public int Skipped;
        public long StageBytes;
        public long BackupBytes;
        public bool CreatesHeaderBackup;
        /// <summary>Every added entry after the switch, when it changes them; null leaves the table's length alone.</summary>
        public List<(ulong Hash, HeaderSizes Sizes)>? Appended;
    }

    /// <summary>
    /// Takes the game from one set of applied packs to another in ONE journaled
    /// transaction: every <paramref name="removals"/> record out, every
    /// <paramref name="applies"/> pack in, the <paramref name="keep"/> hash paths
    /// (packs staying in the game) untouched.
    /// </summary>
    /// <remarks>
    /// This exists because removing packs one at a time is not crash-safe:
    /// restore-preset moves backups and patches header slots with nothing on disk
    /// saying how far it got. A profile switch or "remove all" built from those
    /// calls could stop between any two of them and leave a game that is neither
    /// the old set nor the new one, and remove-all once left a header disagreeing
    /// with its file (entry 83670, 2026-10-21; the game crashed at start).
    ///
    /// Every header slot gets exactly one fate (docs/PROFILES_PLAN.md §3.1):
    /// restore (only a removal has it), apply (only an applied pack has it),
    /// replace (both — the backup stays and the stock bytes are CARRIED from the
    /// removed record, never re-read from a header that holds the other pack's
    /// sizes), or nothing. Then:
    ///   1. preflight: resolve everything, refuse per pack, check free space;
    ///   2. journal (v2), before the first write;
    ///   3. stage every new file beside its target, a restore's backup included —
    ///      the slow phase, and it changes nothing the game reads;
    ///   4. install: park, rename, then every header slot on one handle, flushed;
    ///   5. verify: each slot's header reads back as written and its file is as
    ///      long as the header says. A mismatch rolls the whole switch back;
    ///   6. commit, then drop parked files and backups nobody owns any more.
    /// Entries the game does not have (AppendedEntries.cs) join the same way: added,
    /// or parked and dropped. They change the table's length, so step 4 then
    /// replaces the header whole instead of patching slots.
    /// Rollback is the single-apply rollback: <see cref="JournalStep.Original"/>
    /// is the slot's header before this transaction, for every kind of step.
    /// </remarks>
    public static async Task<SwitchOutcome> SwitchAsync(
        string blobsetPath,
        string? mappingPath,
        string backupPath,
        IReadOnlyList<SwitchRemoval> removals,
        IReadOnlyList<SwitchApply> applies,
        IReadOnlySet<string> keep,
        IProgress<(int Percent, string File)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        RecoverInterruptedApply(blobsetPath, backupPath);

        var plan = PlanSwitch(blobsetPath, mappingPath, backupPath, removals, applies, keep, dryRun: false);
        if (plan.Refusals.Count > 0) throw new SwitchRefusedException(plan.Refusals);

        string gameDir = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);
        RequireFreeSpace(gameDir, backupPath, plan.StageBytes, plan.BackupBytes);

        var journal = new ApplyJournal
        {
            Version              = 2,
            Kind                 = "switch",
            Tag                  = "switch",
            Blobset              = Path.GetFullPath(blobsetPath),
            HashTable            = HashTableIdentity(blobsetPath),
            CreatedBlobsetBackup = plan.CreatesHeaderBackup,
            Removed              = removals.Select(r => r.Tag).Distinct(StringComparer.Ordinal).ToList(),
            DropBackups          = plan.DropBackups,
            Steps                = plan.Steps.Select(s => s.Step).ToList(),
            HeaderStaged         = plan.Appended is null ? null : Path.GetFullPath(blobsetPath) + ".ec-stage",
            HeaderPrev           = plan.Appended is null ? null : Path.GetFullPath(blobsetPath) + ".ec-prev",
        };
        journal.Write(backupPath);
        Fault("journal");

        int filesCount = ReadFilesCount(blobsetPath);
        try
        {
            await Task.Run(() =>
            {
                // ── Stage (byte-weighted 0–80 %) ─────────────────────────────
                long staged = 0;
                int n = 0;
                foreach (var p in plan.Steps)
                {
                    if (p.Source is null) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    Fault("stage", n++);
                    Directory.CreateDirectory(Path.GetDirectoryName(p.Step.GameFile)!);
                    CopyDurable(p.Source, p.Step.Staged);
                    staged += new FileInfo(p.Step.Staged).Length;
                    progress?.Report(((int)(staged * 80 / Math.Max(1, plan.StageBytes)), p.Step.DestKey));
                }

                if (plan.CreatesHeaderBackup)
                    BackUpHeader(blobsetPath, Path.Combine(backupPath, Path.GetFileName(blobsetPath)));

                // ── Install: renames only, then the header in one pass ───────
                cancellationToken.ThrowIfCancellationRequested();
                for (int m = 0; m < plan.Steps.Count; m++)
                {
                    Fault("install", m);
                    var s = plan.Steps[m].Step;
                    if (s.Kind == StepRestoreHeader) continue;

                    if (s.CreatesBackup)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(s.BackupFile)!);
                        CopyDurable(s.GameFile, s.BackupFile + ".tmp");
                        File.Move(s.BackupFile + ".tmp", s.BackupFile, overwrite: true);
                    }
                    if (s.GameExisted) File.Move(s.GameFile, s.Prev, overwrite: true);
                    if (s.Kind != StepRemoveNew) File.Move(s.Staged, s.GameFile, overwrite: false);
                }
                progress?.Report((90, "header"));

                if (plan.Appended is null)
                    WriteHeaderSlots(blobsetPath, filesCount, plan.Steps
                        .Where(p => p.Step.Kind != StepRemoveNew)
                        .Select(p => (p.Step.HeaderIndex, p.Step.Target!)));
                else
                {
                    SwapHeader(blobsetPath, journal, plan);
                    filesCount = ReadFilesCount(blobsetPath);
                    if (HashTableIdentity(blobsetPath) != journal.HashTable)
                        throw new InvalidDataException("The game's own file table changed while adding to it.");
                }

                // ── Verify before commit ─────────────────────────────────────
                Fault("verify");
                VerifySwitch(blobsetPath, filesCount, plan.Steps);
                progress?.Report((100, "verified"));
            }, cancellationToken);
        }
        catch (Exception switchError)
        {
            try
            {
                RollBack(journal, blobsetPath, backupPath);
            }
            catch (Exception rollbackError)
            {
                throw new InvalidOperationException(
                    $"{switchError.Message} Extra Cover could not undo the partial change yet " +
                    $"({rollbackError.Message}); it will finish undoing it the next time it runs.",
                    switchError);
            }
            throw;
        }

        // ── Commit ───────────────────────────────────────────────────────────
        journal.State = ApplyJournal.Committed;
        journal.Write(backupPath);
        Fault("commit");
        FinishCommitted(journal, backupPath);

        return SwitchOutcomeOf(journal, plan.Skipped);
    }

    /// <summary>
    /// The preflight alone: resolves every slot and reports what would stop the
    /// switch, per pack, without writing anything. Mod sources need not exist
    /// (a dry run resolves dest keys without building banks or textures).
    /// </summary>
    public static IReadOnlyList<SwitchRefusal> CheckSwitch(
        string blobsetPath,
        string? mappingPath,
        string backupPath,
        IReadOnlyList<SwitchRemoval> removals,
        IReadOnlyList<SwitchApply> applies,
        IReadOnlySet<string> keep)
        => PlanSwitch(blobsetPath, mappingPath, backupPath, removals, applies, keep, dryRun: true).Refusals;

    /// <summary>
    /// The ledger result of a committed switch journal: each entering tag's
    /// entries with their STOCK header bytes.
    /// </summary>
    public static SwitchOutcome SwitchOutcomeOf(ApplyJournal journal, int skipped = 0)
    {
        var applied = new Dictionary<string, List<AppliedEntry>>(StringComparer.Ordinal);
        int restored = 0, replaced = 0;
        foreach (var s in journal.Steps)
        {
            if (s.Kind is StepRestore or StepRestoreHeader or StepRemoveNew) { restored++; continue; }
            if (s.Kind == StepReplace) replaced++;
            string tag = s.Tag ?? journal.Tag ?? "";
            if (!applied.TryGetValue(tag, out var list)) applied[tag] = list = new();
            list.Add(new AppliedEntry(s.HeaderIndex, s.DestKey, s.FolderHash, s.FileHash, s.Stock ?? s.Original));
        }
        return new SwitchOutcome(applied, journal.Removed ?? new List<string>(), restored, replaced, skipped);
    }

    private static SwitchPlan PlanSwitch(
        string blobsetPath,
        string? mappingPath,
        string backupPath,
        IReadOnlyList<SwitchRemoval> removals,
        IReadOnlyList<SwitchApply> applies,
        IReadOnlySet<string> keep,
        bool dryRun)
    {
        var plan       = new SwitchPlan();
        string gameDir = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);
        string guard   = gameDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        int filesCount = ReadFilesCount(blobsetPath);
        var headerIdx  = new HeaderIndex(blobsetPath, filesCount);
        var table      = new HeaderTable(blobsetPath);

        // One read of the mapping, one dictionary: resolving each dest with a
        // linear search was ~150k comparisons per file, per pack.
        var byPath = new Dictionary<string, FileMappingEntry>(StringComparer.OrdinalIgnoreCase);
        if (mappingPath is not null)
            foreach (var e in ReadFileMapping(mappingPath)) byPath.TryAdd(NormalizeSep(e.FilePath), e);
        else if (applies.Count > 0)
            throw new ArgumentException("Applying packs needs the game index (--mapping).");

        var keepPaths = new HashSet<string>(keep.Select(k => k.Replace('\\', '/').ToLowerInvariant()), StringComparer.Ordinal);
        static string HashPath(string folder, string file) => $"{folder}/{file}".ToLowerInvariant();

        string GameFileFor(string folder, string file)
        {
            string full = Path.GetFullPath(Path.Combine(gameDir, folder, file));
            if (new DirectoryInfo(Path.GetDirectoryName(full)!).LinkTarget != null || new FileInfo(full).LinkTarget != null) throw new IOException("Refusing a linked game asset.");
            if (Path.GetDirectoryName(Path.GetDirectoryName(full)) != gameDir ||
                new DirectoryInfo(Path.Combine(backupPath, folder)).LinkTarget != null ||
                File.Exists(full + ".ec-prev") || File.Exists(full + ".ec-stage"))
                throw new IOException("Unexpected path or unfinished changes from another mod manager.");
            if (!full.StartsWith(guard, StringComparison.Ordinal))
                throw new UnauthorizedAccessException($"Path traversal blocked: {full}");
            return full;
        }

        // ── Removals: which slot each recorded entry is now ─────────────────
        var removedBySlot = new Dictionary<int, (string Tag, AppliedEntry Entry)>();
        // Added entries whose file outlived its place in the header: Steam's verify
        // puts the header back and leaves files it does not know.
        var strays = new Dictionary<ulong, (string Tag, AppliedEntry Entry)>();
        foreach (var r in removals)
        {
            foreach (var e in r.Entries)
            {
                int slot;
                if (IsNewDest(e.DestKey))
                {
                    if (!TryParseNewDest(e.DestKey, out ulong hash) || HashPathOf(hash) != (e.FolderHash.ToLowerInvariant(), e.FileHash.ToLowerInvariant()))
                        throw new InvalidDataException("Extra Cover's record of an added game file is damaged.");
                    slot = table.Find(hash);
                    if (slot < 0 && File.Exists(GameFileFor(e.FolderHash, e.FileHash))) { strays[hash] = (r.Tag, e); continue; }
                    // Gone, or an update brought a file of this name: it is the game's now.
                    if (slot < table.Stock) { plan.Skipped++; continue; }
                    if (!removedBySlot.TryAdd(slot, (r.Tag, e)))
                        throw new InvalidDataException("Extra Cover's record of applied packs lists one added game file twice.");
                    continue;
                }
                try { slot = headerIdx.Resolve(e.Index, e.FolderHash, e.FileHash); }
                catch (InvalidOperationException)
                {
                    // The game no longer has this file at all (an update removed
                    // it), so there is nothing of ours left to take out.
                    plan.Skipped++;
                    continue;
                }
                if (!removedBySlot.TryAdd(slot, (r.Tag, e)))
                    throw new InvalidDataException(
                        $"Extra Cover's record of applied packs lists one game file twice (\"{r.Tag}\" and " +
                        $"\"{removedBySlot[slot].Tag}\"). Verify the game files in Steam to repair it.");
            }
        }

        // ── Applies: every slot claimed by exactly one entering pack ────────
        var claimedBy = new Dictionary<int, string>();
        var claimedNew = new Dictionary<ulong, (string Tag, JournalStep Step)>();
        foreach (var a in applies)
        {
            if (a.Mods.Count == 0)
            {
                plan.Refusals.Add(new SwitchRefusal(a.Tag, "pack_invalid", "This pack has no files to apply."));
                continue;
            }
            foreach (var mod in a.Mods)
            {
                if (IsNewDest(mod.DestKey)) { PlanNew(a.Tag, mod); continue; }
                FileMappingEntry? entry;
                if (IsEntryDest(mod.DestKey))
                {
                    int own = TryParseEntryDest(mod.DestKey, out ulong hash) ? table.Find(hash) : -1;
                    if (own < 0 || own >= table.Stock)
                    {
                        plan.Refusals.Add(new SwitchRefusal(a.Tag, "missing_entry", EntryGone));
                        continue;
                    }
                    var (folder, file) = HashPathOf(hash);
                    entry = new FileMappingEntry(own, mod.DestKey, folder, file);
                }
                else if (!byPath.TryGetValue(NormalizeSep(mod.DestKey), out entry))
                {
                    plan.Refusals.Add(new SwitchRefusal(a.Tag, "missing_entry", MissingEntryMessage(mod.DestKey)));
                    continue;
                }
                int slot;
                try { slot = headerIdx.Resolve(entry.Index, entry.FolderHash, entry.FileHash); }
                catch (InvalidOperationException ex)
                {
                    plan.Refusals.Add(new SwitchRefusal(a.Tag, "needs_update", ex.Message));
                    continue;
                }

                string where = entry.FilePath.Replace('\\', '/');
                if (keepPaths.Contains(HashPath(entry.FolderHash, entry.FileHash)))
                {
                    plan.Refusals.Add(new SwitchRefusal(a.Tag, "overlap",
                        $"This pack changes {where}, which a pack staying in the game already uses."));
                    continue;
                }
                if (claimedBy.TryGetValue(slot, out string? other))
                {
                    plan.Refusals.Add(other == a.Tag
                        ? new SwitchRefusal(a.Tag, "pack_invalid", $"This pack replaces {where} more than once.")
                        : new SwitchRefusal(a.Tag, "overlap", $"This pack changes {where}, which \"{other}\" also changes."));
                    continue;
                }
                claimedBy[slot] = a.Tag;

                if (!dryRun && !File.Exists(mod.SrcFile))
                {
                    plan.Refusals.Add(new SwitchRefusal(a.Tag, "pack_invalid", $"Mod source file not found: {mod.SrcFile}"));
                    continue;
                }

                string gameFile   = GameFileFor(entry.FolderHash, entry.FileHash);
                string backupFile = Path.Combine(backupPath, entry.FolderHash, entry.FileHash);
                if (!File.Exists(gameFile) || File.Exists(backupFile)) throw new IOException($"Missing game file or unexpected backup at {where}.");
                bool gameExisted  = File.Exists(gameFile);
                var before        = ReadHeaderEntry(blobsetPath, slot, filesCount);
                bool replacing    = removedBySlot.TryGetValue(slot, out var leaving);

                // A replaced slot keeps the backup the leaving pack made: the file
                // on disk is that pack's, not an original worth backing up.
                bool createsBackup = !replacing && gameExisted && !File.Exists(backupFile);
                if (!replacing && File.Exists(backupFile) && StaleBackup(backupFile, before))
                {
                    plan.Refusals.Add(new SwitchRefusal(a.Tag, "stale_backup", StaleBackupMessage(entry.FilePath)));
                    continue;
                }
                if (createsBackup && LeftoverFile(gameFile, before))
                {
                    plan.Refusals.Add(new SwitchRefusal(a.Tag, "leftover_mod", LeftoverModMessage(entry.FilePath)));
                    continue;
                }

                HeaderSizes? target = mod.Sizes;
                if (target is null && !dryRun)
                {
                    int len = checked((int)new FileInfo(mod.SrcFile).Length);
                    target = new HeaderSizes(len, len, 0, 0);
                }

                if (!dryRun)
                {
                    plan.StageBytes += new FileInfo(mod.SrcFile).Length;
                    if (createsBackup) plan.BackupBytes += new FileInfo(gameFile).Length;
                }

                plan.Steps.Add(new PlannedStep
                {
                    Source     = mod.SrcFile,
                    VerifyFile = true,
                    Step = new JournalStep
                    {
                        Kind          = replacing ? StepReplace : StepApply,
                        Tag           = a.Tag,
                        HeaderIndex   = slot,
                        DestKey       = entry.FilePath,
                        FolderHash    = entry.FolderHash,
                        FileHash      = entry.FileHash,
                        Original      = before,
                        Stock         = replacing ? leaving.Entry.Original : before,
                        Target        = target,
                        GameFile      = gameFile,
                        GameExisted   = gameExisted,
                        BackupFile    = backupFile,
                        CreatesBackup = createsBackup,
                        Staged        = gameFile + ".ec-stage",
                        Prev          = gameFile + ".ec-prev",
                    },
                });
            }
        }

        // ── Restores: slots leaving the game that nothing enters ────────────
        foreach (var (slot, (tag, e)) in removedBySlot.OrderBy(kv => kv.Key))
        {
            if (claimedBy.ContainsKey(slot)) continue;
            if (slot >= table.Stock)
            {
                if (TryHashOf(e.FolderHash, e.FileHash, out ulong hash) && !claimedNew.ContainsKey(hash))
                    plan.Steps.Add(new PlannedStep { Step = RemoveNewStep(tag, slot, e, table.SizesAt(slot)) });
                continue;
            }

            string hashPath   = HashPath(e.FolderHash, e.FileHash);
            string gameFile   = GameFileFor(e.FolderHash, e.FileHash);
            string backupFile = Path.Combine(backupPath, e.FolderHash, e.FileHash);
            bool ownedElsewhere = keepPaths.Contains(hashPath);

            if (File.Exists(backupFile))
            {
                // Same rule as RestoreEntriesAsync: a backup that no longer matches
                // the bytes recorded beside it is from before a game update, and
                // the file Steam wrote is the real original. Leave both alone.
                long expected = (long)e.Original.MainComp + e.Original.VramComp;
                long actual   = new FileInfo(backupFile).Length;
                if (actual != expected)
                {
                    plan.Skipped++;
                    if (!ownedElsewhere) plan.DropBackups.Add(hashPath);
                    continue;
                }
                plan.StageBytes += actual;
                plan.Steps.Add(new PlannedStep
                {
                    Source     = backupFile,
                    VerifyFile = true,
                    Step       = RestoreStep(StepRestore, tag, slot, e, gameFile, backupFile),
                });
                if (!ownedElsewhere) plan.DropBackups.Add(hashPath);
            }
            else
            {
                // No backup. Header bytes only, and only when the file on disk is
                // already the original (a co-owner put it back). A modded file with
                // its backup lost (folder deleted, quarantined) or a file the apply
                // created is left alone with the header that describes it: writing
                // the stock sizes over it is the header ≠ file state that crashes
                // the game at start (entry 83670). CodeRabbit, PR #52.
                long expected = (long)e.Original.MainComp + e.Original.VramComp;
                bool exists   = File.Exists(gameFile);
                if (exists && new FileInfo(gameFile).Length != expected)
                {
                    plan.Skipped++;
                    continue;
                }
                plan.Steps.Add(new PlannedStep
                {
                    Source     = null,
                    VerifyFile = exists,
                    Step       = RestoreStep(StepRestoreHeader, tag, slot, e, gameFile, backupFile),
                });
            }
        }

        foreach (var (hash, (tag, e)) in strays)
            if (!claimedNew.ContainsKey(hash))
                plan.Steps.Add(new PlannedStep { Step = RemoveNewStep(tag, -1, e, NoSizes) });

        PlanAppended();

        string blobsetBackup = Path.Combine(backupPath, Path.GetFileName(blobsetPath));
        plan.CreatesHeaderBackup = claimedBy.Count + claimedNew.Count > 0 && !File.Exists(blobsetBackup);
        if (plan.CreatesHeaderBackup && !dryRun) plan.BackupBytes += new FileInfo(blobsetPath).Length;
        return plan;

        // An entry the game does not have. Nothing to back up: what it replaces,
        // if anything, is an earlier one of ours.
        void PlanNew(string tag, ModFile mod)
        {
            void Refuse(string code, string why) => plan.Refusals.Add(new SwitchRefusal(tag, code, why));
            if (!TryParseNewDest(mod.DestKey, out ulong hash)) { Refuse("pack_invalid", "This pack adds a game file under a name Extra Cover cannot use."); return; }
            var (folder, file) = HashPathOf(hash);
            int slot = table.Find(hash);
            if (slot >= 0 && slot < table.Stock) { Refuse("name_taken", "This pack adds a file Cricket 26 already has. It needs an update for this game version."); return; }
            if (keepPaths.Contains(HashPath(folder, file))) { Refuse("overlap", "This pack adds a file that a pack staying in the game already added."); return; }
            if (claimedNew.TryGetValue(hash, out var other))
            {
                if (other.Tag == tag) Refuse("pack_invalid", "This pack adds one game file more than once.");
                else Refuse("overlap", $"This pack adds a file that \"{other.Tag}\" also adds.");
                return;
            }
            if (!dryRun && !File.Exists(mod.SrcFile)) { Refuse("pack_invalid", $"Mod source file not found: {mod.SrcFile}"); return; }

            HeaderSizes? target = mod.Sizes;
            if (!dryRun)
            {
                int len = checked((int)new FileInfo(mod.SrcFile).Length);
                target ??= new HeaderSizes(len, len, 0, 0);
                plan.StageBytes += len;
            }
            string gameFile = GameFileFor(folder, file);
            var step = new JournalStep
            {
                Kind        = StepNew,
                Tag         = tag,
                HeaderIndex = slot,
                DestKey     = mod.DestKey.Replace('\\', '/'),
                FolderHash  = folder,
                FileHash    = file,
                Original    = slot >= 0 ? table.SizesAt(slot) : NoSizes,
                Stock       = NoSizes,
                Target      = target,
                GameFile    = gameFile,
                GameExisted = File.Exists(gameFile),
                Staged      = gameFile + ".ec-stage",
                Prev        = gameFile + ".ec-prev",
            };
            claimedNew[hash] = (tag, step);
            plan.Steps.Add(new PlannedStep { Source = mod.SrcFile, VerifyFile = true, Step = step });
        }

        JournalStep RemoveNewStep(string tag, int slot, AppliedEntry e, HeaderSizes live)
        {
            string gameFile = GameFileFor(e.FolderHash, e.FileHash);
            return new JournalStep
            {
                Kind        = StepRemoveNew,
                Tag         = tag,
                HeaderIndex = slot,
                DestKey     = e.DestKey,
                FolderHash  = e.FolderHash,
                FileHash    = e.FileHash,
                Original    = live,
                Target      = NoSizes,
                GameFile    = gameFile,
                GameExisted = File.Exists(gameFile),
                Prev        = gameFile + ".ec-prev",
            };
        }

        // The added entries as they will be: kept ones in their order, new ones last.
        void PlanAppended()
        {
            var leaving = plan.Steps.Where(p => p.Step.Kind == StepRemoveNew && p.Step.HeaderIndex >= 0).Select(p => p.Step.HeaderIndex).ToHashSet();
            if (claimedNew.Count == 0 && leaving.Count == 0) return;

            var after = new List<(ulong Hash, HeaderSizes Sizes)>();
            foreach (var (hash, sizes) in table.Appended())
                if (!leaving.Contains(table.Find(hash)))
                    after.Add((hash, claimedNew.TryGetValue(hash, out var c) ? c.Step.Target ?? NoSizes : sizes));
            var held = after.Select(x => x.Hash).ToHashSet();
            foreach (var (hash, c) in claimedNew) if (held.Add(hash)) after.Add((hash, c.Step.Target ?? NoSizes));

            if (after.Count > MaxAppended)
                foreach (string tag in claimedNew.Values.Select(c => c.Tag).Distinct())
                    plan.Refusals.Add(new SwitchRefusal(tag, "pack_invalid", $"The packs together add more than {MaxAppended} game files."));
            for (int i = 0; i < after.Count; i++)
                if (claimedNew.TryGetValue(after[i].Hash, out var c)) c.Step.HeaderIndex = table.Stock + 1 + i;
            plan.Appended = after;
            if (!dryRun) plan.StageBytes += 2 * new FileInfo(blobsetPath).Length + 24L * (after.Count + 1);
        }

        JournalStep RestoreStep(string kind, string tag, int slot, AppliedEntry e, string gameFile, string backupFile) => new()
        {
            Kind          = kind,
            Tag           = tag,
            HeaderIndex   = slot,
            DestKey       = e.DestKey,
            FolderHash    = e.FolderHash,
            FileHash      = e.FileHash,
            Original      = ReadHeaderEntry(blobsetPath, slot, filesCount),
            Stock         = e.Original,
            Target        = e.Original,
            GameFile      = gameFile,
            GameExisted   = File.Exists(gameFile),
            BackupFile    = backupFile,
            CreatesBackup = false,
            Staged        = kind == StepRestore ? gameFile + ".ec-stage" : "",
            Prev          = kind == StepRestore ? gameFile + ".ec-prev" : "",
        };
    }

    /// <summary>Writes many header slots on one handle and forces them to disk.</summary>
    private static void WriteHeaderSlots(string blobsetPath, int filesCount, IEnumerable<(int Index, HeaderSizes Sizes)> slots)
    {
        long dataOffset = 8L + ((long)filesCount * 8L);
        using var fs = new FileStream(blobsetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var bw = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: true);
        int k = 0;
        foreach (var (index, s) in slots)
        {
            Fault("header", k++);
            fs.Position = dataOffset + ((long)index * 16L);
            bw.Write(s.MainComp);
            bw.Write(s.MainUncomp);
            bw.Write(s.VramComp);
            bw.Write(s.VramUncomp);
            bw.Flush();
        }
        fs.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Every slot reads back as written, and every file put in place is as long
    /// as its header says (main + vram). That second check is what would have
    /// caught entry 83670: a header and a file from different states.
    /// </summary>
    private static void VerifySwitch(string blobsetPath, int filesCount, List<PlannedStep> steps)
    {
        var table = new HeaderTable(blobsetPath);
        foreach (var p in steps)
        {
            var s = p.Step;
            if (s.Kind == StepRemoveNew)
            {
                if (File.Exists(s.GameFile) || (TryHashOf(s.FolderHash, s.FileHash, out ulong gone) && table.Find(gone) >= 0))
                    throw new InvalidDataException("An added game file did not come out.");
                continue;
            }
            if (s.Kind == StepNew && ReadHashAt(blobsetPath, s.HeaderIndex) != (s.FolderHash, s.FileHash))
                throw new InvalidDataException("The game's file table did not take an added file.");
            var now = ReadHeaderEntry(blobsetPath, s.HeaderIndex, filesCount);
            if (now != s.Target)
                throw new InvalidDataException($"The game's file table did not take the change for {s.DestKey}.");
            if (!p.VerifyFile) continue;

            long onDisk   = File.Exists(s.GameFile) ? new FileInfo(s.GameFile).Length : -1;
            long expected = (long)s.Target!.MainComp + s.Target.VramComp;
            if (onDisk != expected)
                throw new InvalidDataException(
                    $"{s.DestKey.Replace('\\', '/')} is {onDisk} bytes on disk but the file table says {expected}. " +
                    "Nothing was changed.");
        }
    }

    /// <summary>
    /// After commit: parked files go, and so do backups a switch made unowned.
    /// Idempotent, so <see cref="RecoverInterruptedApply"/> runs it again for a
    /// committed journal whose process died before getting this far.
    /// </summary>
    internal static void FinishCommitted(ApplyJournal journal, string backupPath)
    {
        foreach (var s in journal.Steps)
            if (!string.IsNullOrEmpty(s.Prev))
                try { File.Delete(s.Prev); } catch { /* inert */ }
        DeleteHeaderFiles(journal);

        foreach (string hashPath in journal.DropBackups ?? new List<string>())
        {
            if (hashPath.Contains("..") || Path.IsPathRooted(hashPath)) continue;   // never outside the backup folder
            string file = Path.Combine(backupPath, hashPath.Replace('/', Path.DirectorySeparatorChar));
            try { File.Delete(file); } catch { /* the original either way */ }
        }
        PruneEmptyDirs(backupPath);
    }

    // Test hook (Debug builds only): C26_TEST_FAULT="<point>[:<n>][:throw]"
    // kills the process at that point — or throws, to exercise in-process
    // rollback — so tools/switch-test.js can crash a switch at every boundary.
    [System.Diagnostics.Conditional("DEBUG")]
    private static void Fault(string point, int n = -1)
    {
        string? spec = Environment.GetEnvironmentVariable("C26_TEST_FAULT");
        if (string.IsNullOrEmpty(spec)) return;
        var parts = spec.Split(':');
        if (!string.Equals(parts[0], point, StringComparison.Ordinal)) return;
        if (parts.Length > 1 && int.TryParse(parts[1], out int at) && at != n) return;
        if (parts.Contains("throw")) throw new IOException($"Simulated failure at {spec}.");
        Environment.Exit(97);
    }
}
