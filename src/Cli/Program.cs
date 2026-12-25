// Modified for Crease Linux, 2026-12-25. See README.md. GPL-3.0-or-later.
using System.Text.Json;
using System.Text.Json.Serialization;
using C26Customizer.BlobsetEngine;

namespace C26Customizer.Cli;

/// <summary>
/// Sidecar CLI called by the Electron main process.
/// Protocol: one JSON object per stdout line.
///   {"type":"progress","pct":42,"file":"..."}      — streamed while working
///   {"type":"result","ok":true, ...}               — final line, exit 0
///   {"type":"result","ok":false,"error":"..."}     — final line, exit 1
///
/// Commands:
///   index   --blobset &lt;path&gt; --mapping &lt;path&gt;
///   apply   --blobset &lt;path&gt; --mapping &lt;path&gt; --backup &lt;dir&gt; --preset &lt;dir&gt;
///   restore --blobset &lt;path&gt; --backup &lt;dir&gt;
///   restore-preset --blobset &lt;path&gt; --backup &lt;dir&gt; --ledger &lt;json&gt;
///       reverts one preset's entries only (multi-preset removal)
///   switch  --blobset &lt;path&gt; --mapping &lt;path&gt; --backup &lt;dir&gt; --plan &lt;json&gt; [--dry-run]
///       one journaled transaction from one applied set to another (profiles, remove-all)
///   extract --blobset &lt;path&gt; --mapping &lt;path&gt; --out &lt;dir&gt;
///   extract-tex --blobset &lt;path&gt; --out &lt;dir&gt; [--limit N]
///   fingerprint --blobset &lt;path&gt; --mapping &lt;path&gt; --preset &lt;dir&gt;
///   identity --blobset &lt;path&gt;
///   recover  --blobset &lt;path&gt; --backup &lt;dir&gt;
///       rolls back an interrupted apply; reports a committed one for adoption
///   mkdds --in &lt;uncompressed.dds&gt; --out &lt;packed.dds&gt; [--format bc1|bc7]
///   m3mp-read --blobset &lt;path&gt; --mapping &lt;path&gt; --backup &lt;dir&gt; --archive &lt;anchor&gt;
///             --out &lt;dir&gt; [--files a,b,prefix/]
///       extracts files from the game's ORIGINAL UI archive (the backup when a
///       HUD is applied) — what a HUD design is compiled against
///   serve
///       long-lived read session for authoring tools; JSON requests on stdin,
///       one reply per line on stdout — see Serve.cs
/// </summary>
internal static partial class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static async Task<int> EngineMain(string[] args)
    {
        try
        {
            if (args.Length == 0)
                throw new ArgumentException("No command. Expected: index | apply | restore");

            string command = args[0].ToLowerInvariant();
            if (command == "serve") return await Serve.RunAsync();
            var opts = ParseOptions(args.Skip(1));

            switch (command)
            {
                case "index":   await RunIndexAsync(opts);   break;
                case "apply":   await RunApplyAsync(opts);   break;
                case "restore": await RunRestoreAsync(opts); break;
                case "restore-preset": await RunRestorePresetAsync(opts); break;
                case "switch": return await RunSwitchAsync(opts);
                case "extract": await RunExtractAsync(opts); break;
                case "extract-tex": await RunExtractTexAsync(opts); break;
                case "fingerprint": RunFingerprint(opts); break;
                case "identity": RunIdentity(opts); break;
                case "recover": RunRecover(opts); break;
                case "mkdds": RunMkDds(opts); break;
                case "m3mp-read": RunM3mpRead(opts); break;
                case "entry-read": RunEntryRead(opts); break;
                default:
                    throw new ArgumentException($"Unknown command: {command}");
            }
            return 0;
        }
        catch (ArtDiffersException ex)
        {
            // Same message as before; the code and list let the app ask the
            // player whether to install anyway (--accept-different-art).
            EmitLine(new { type = "result", ok = false, error = ex.Message, code = "ART_DIFFERS", textures = ex.Textures });
            return 1;
        }
        catch (Exception ex)
        {
            EmitLine(new { type = "result", ok = false, error = ex.Message });
            return 1;
        }
    }

    // ── Commands ────────────────────────────────────────────────────────

    private static void RunIdentity(Dictionary<string, string> opts)
    {
        string blobset = RequireFile(opts, "blobset");
        var (filesCount, length) = BlobsetEngineV4.StockShape(blobset);
        EmitLine(new
        {
            type = "result",
            ok = true,
            filesCount,
            blobsetSize = length,
            // Count and length alone cannot tell two builds apart when a patch
            // reorders entries; the hash table can.
            hashTable = BlobsetEngineV4.HashTableIdentity(blobset),
        });
    }

    /// <summary>
    /// Finishes whatever an interrupted apply left. In-progress → rolled back.
    /// Committed → reported with its entries so the app can record them in its
    /// ledger (it deletes the journal once it has). Nothing → ok, no-op.
    /// </summary>
    private static void RunRecover(Dictionary<string, string> opts)
    {
        string blobset = RequireFile(opts, "blobset");
        string backup  = RequireAbsPath(opts, "backup");

        var journal = BlobsetEngineV4.RecoverInterruptedApply(blobset, backup);
        if (journal is null)
        {
            EmitLine(new { type = "result", ok = true, found = false });
            return;
        }
        if (journal.State == ApplyJournal.InProgress)
        {
            EmitLine(new { type = "result", ok = true, found = true, rolledBack = true, tag = journal.Tag, kind = journal.Kind });
            return;
        }
        if (journal.Kind == "switch")
        {
            // A committed switch is adopted as a whole: these records leave the
            // ledger and these enter it, with their STOCK header bytes.
            var outcome = BlobsetEngineV4.SwitchOutcomeOf(journal);
            EmitLine(new
            {
                type = "result",
                ok = true,
                found = true,
                committed = true,
                kind = "switch",
                tag = journal.Tag,
                removed = outcome.Removed,
                applied = outcome.Applied.ToDictionary(kv => kv.Key, kv => kv.Value.Select(EntryJson).ToList()),
            });
            return;
        }
        EmitLine(new
        {
            type = "result",
            ok = true,
            found = true,
            committed = true,
            tag = journal.Tag,
            entries = journal.Steps.Select(e => new
            {
                index      = e.HeaderIndex,
                destKey    = e.DestKey.Replace('\\', '/'),
                folderHash = e.FolderHash,
                fileHash   = e.FileHash,
                original   = new
                {
                    mainComp   = e.Original.MainComp,
                    mainUncomp = e.Original.MainUncomp,
                    vramComp   = e.Original.VramComp,
                    vramUncomp = e.Original.VramUncomp,
                },
            }).ToList(),
        });
    }

    private static async Task RunIndexAsync(Dictionary<string, string> opts)
    {
        string blobset = RequireFile(opts, "blobset");
        string mapping = RequireAbsPath(opts, "mapping");

        var counters = await BlobsetEngineV4.WriteFileMappingAsync(blobset, mapping, ScanProgressReporter());

        var rows = BlobsetEngineV4.ReadFileMapping(mapping);
        int fileCount = rows.Count;
        var containerRows = rows.Where(e => ContentIdOf(e) is not null).ToList();
        EmitLine(new
        {
            type = "result",
            ok = true,
            fileCount,
            // Diagnostics for stadium art across game builds: how many container
            // files, and how many distinct contents among them.
            containers = containerRows.Count,
            containerContents = containerRows.Select(e => ContentIdOf(e)).Distinct().Count(),
            m3mp = rows.Count(e => e.FilePath.Replace('\\', '/').StartsWith("m3mp/", StringComparison.OrdinalIgnoreCase)),
            // Diagnostics, not failures — the index is usable either way. But a
            // non-zero mismatched count is the signal that the game files and the
            // blobset header came from different game versions, which is exactly
            // what makes a later apply fail with "No mapping entry for ...".
            unreadable = counters.UnreadableCount,
            mismatched = counters.MismatchedCount,
            missing    = counters.MissingCount,
        });
    }

    /// <summary>The mapping read once, with a dictionary for exact dest-key lookups.</summary>
    private sealed class MappingIndex
    {
        public List<FileMappingEntry> List { get; }
        private readonly Dictionary<string, FileMappingEntry> _byPath =
            new(StringComparer.OrdinalIgnoreCase);

        public MappingIndex(string mappingPath)
        {
            List = BlobsetEngineV4.ReadFileMapping(mappingPath);
            foreach (var e in List) _byPath.TryAdd(e.FilePath.Replace('/', Path.DirectorySeparatorChar), e);
        }

        public FileMappingEntry? Find(string destKey) =>
            _byPath.TryGetValue(destKey.Replace('/', Path.DirectorySeparatorChar), out var e) ? e : null;

        // Relocation after a game update (ResolveDest). One pass over the folder's
        // files, once per run, grouped by size; then an MD5 per file at most once.
        // It used to stat every file of the folder for EACH pack entry: after the
        // 2026-10-29 update moved 154,256 of 155,157 entries that was ~1.3 s an
        // entry, about 20 minutes for a 986-line commentary pack, run twice.
        private readonly Dictionary<string, Dictionary<long, List<(FileMappingEntry Entry, string File)>>> _bySize =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _md5 = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<(FileMappingEntry Entry, string File)> SameSize(
            string kindPrefix, long size, Func<FileMappingEntry, string> originalFor)
        {
            if (!_bySize.TryGetValue(kindPrefix, out var groups))
            {
                groups = new Dictionary<long, List<(FileMappingEntry, string)>>();
                foreach (var e in List)
                {
                    if (!e.FilePath.StartsWith(kindPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string file = originalFor(e);
                    var info = new FileInfo(file);
                    if (!info.Exists) continue;
                    if (!groups.TryGetValue(info.Length, out var list)) groups[info.Length] = list = new();
                    list.Add((e, file));
                }
                _bySize[kindPrefix] = groups;
            }
            return groups.TryGetValue(size, out var hits) ? hits : Array.Empty<(FileMappingEntry, string)>();
        }

        // How many files of a folder are mods left behind by an update, counted
        // once per run (several packs can fail relocation in one switch).
        private readonly Dictionary<string, int> _leftovers = new(StringComparer.OrdinalIgnoreCase);

        public int LeftoversIn(string kindPrefix, string blobsetPath)
        {
            if (_leftovers.TryGetValue(kindPrefix, out int n)) return n;
            return _leftovers[kindPrefix] = BlobsetEngineV4.CountLeftovers(blobsetPath, List
                .Where(e => e.FilePath.StartsWith(kindPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(e => (e.FolderHash, e.FileHash)));
        }

        public string Md5Of(string file)
        {
            if (_md5.TryGetValue(file, out string? known)) return known;
            using var md5 = System.Security.Cryptography.MD5.Create();
            using var fs  = File.OpenRead(file);
            return _md5[file] = Convert.ToHexString(md5.ComputeHash(fs));
        }
    }

    /// <summary>
    /// A pack read from its manifest: the dest keys it claims and, once built,
    /// the files to inject (repacked banks, textures, containers and UI archives
    /// sit in <c>tempFiles</c>, which the caller deletes).
    /// </summary>
    private sealed record PreparedPreset(List<ModFile> Mods, List<string> Keys, List<string> Relocations, int FileCount);

    /// <summary>
    /// Reads one pack folder into what the engine writes. With <paramref name="build"/>
    /// false it only resolves the dest keys (a dry run): no bank, texture,
    /// container or archive is rebuilt.
    /// </summary>
    private static PreparedPreset PreparePreset(
        string presetDir, string blobset, string mapping, string backup,
        MappingIndex map, bool build, List<string> tempFiles, bool acceptDifferentArt = false)
    {
        var manifest = ReadManifest(presetDir);
        if (manifest.Files.Count == 0)
            throw new InvalidOperationException("Preset manifest has no files to apply.");

        // Entry kinds:
        //  - plain {src,dest}                    → whole-file replacement
        //  - {src,dest,wemId}                    → WEM inside a .bnk; grouped per bank and repacked
        //  - {src,dest} with dest "textures/..." → DDS repacked into a mini-TXPK (chunk-compressed)
        //  - {src,dest,origMd5} with dest "kpxt/<contentId>/<assetPath>"
        //                                        → DDS replacing one texture inside a KPXT
        //                                          container, in EVERY copy of that container
        //  - {src,dest} with dest "m3mp/<anchor>/<archivePath>"
        //                                        → XAML replacing one file inside the M3MP UI
        //                                          archive that holds <anchor> (a HUD). Only
        //                                          Extra Cover writes these, from a HUD design
        //                                          it compiled; app/packs.js refuses them in
        //                                          an imported pack.
        //  - {src,dest,mainSize?} with dest "new/<name hash>"
        //                                        → a file the game does not have, added to its
        //                                          table. mainSize is where its second part
        //                                          starts, when it has one. Only Extra Cover
        //                                          writes these.
        //  - {src,dest,origMd5} with dest "entry/<name hash>"
        //                                        → a finished main part for one of the game's own
        //                                          files, built from the original whose MD5 is
        //                                          given. Only Extra Cover writes these.
        //  - {src,dest} with dest "sound-event/<like>/<name>"
        //                                        → a NEW sound event <name> playing the .wem,
        //                                          added to the bank that holds the event <like>
        //                                          (BnkEvents). Only Extra Cover writes these too.
        var mods        = new List<ModFile>();
        var bankGroups  = new Dictionary<string, List<(uint WemId, string SrcFile)>>(StringComparer.OrdinalIgnoreCase);
        var bankEvents  = new Dictionary<string, List<(string Like, string Event, string SrcFile)>>(StringComparer.OrdinalIgnoreCase);
        var eventBanks  = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var textures    = new List<(string SrcFile, string DestKey)>();
        var kpxtGroups  = new Dictionary<string, List<(string AssetPath, string SrcFile, string? OrigMd5)>>(StringComparer.OrdinalIgnoreCase);
        var m3mpGroups  = new Dictionary<string, List<(string ArchivePath, string SrcFile)>>(StringComparer.OrdinalIgnoreCase);
        var relocations = new List<string>();
        var mappingList = map.List;

        foreach (var f in manifest.Files)
        {
            // The installed library is writable, so a source that was checked at
            // import is checked again here, by the process that actually reads it.
            if (f.Dest is null) throw new InvalidOperationException("Manifest file entry missing 'dest'");

            // A file inside an M3MP archive is code the game executes: XAML (a HUD)
            // or LuaJIT bytecode (a camera), or a particle effect (.efk). They are
            // admitted for an m3mp/ dest and nowhere else, each only for its own
            // kind of archive path, and an m3mp/ dest takes nothing else.
            if (TryParseM3mpDest(f.Dest, out string anchor, out string archivePath))
            {
                bool lua = archivePath.EndsWith(".lua", StringComparison.OrdinalIgnoreCase);
                bool font = M3mpArchive.IsAddableFont(archivePath);
                bool effect = archivePath.EndsWith(".efk", StringComparison.OrdinalIgnoreCase);
                string xaml = ResolvePackSource(presetDir, f.Src, lua ? LuaBytecodeExtensions : font ? FontExtensions : effect ? EffectExtensions : XamlExtensions);
                if (font && !string.Equals(Path.GetExtension(xaml), Path.GetExtension(archivePath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Preset manifest entry for {f.Dest} must be a {Path.GetExtension(archivePath)} file.");
                if (f.WemId is not null)
                    throw new InvalidDataException($"Preset manifest entry for {f.Dest} must be a {(lua ? ".luac" : font ? "font" : effect ? ".efk" : ".xaml")} file.");
                if (!m3mpGroups.TryGetValue(anchor, out var ui))
                    m3mpGroups[anchor] = ui = new();
                if (ui.Any(g => string.Equals(g.ArchivePath, archivePath, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"This pack replaces {archivePath} more than once.");
                ui.Add((archivePath, xaml));
                continue;
            }

            if (BlobsetEngineV4.IsNewDest(f.Dest))
            {
                string added = ResolvePackSource(presetDir, f.Src, NewEntryExtensions);
                if (f.WemId is not null || f.OrigMd5 is not null || f.OrigSize is not null || !BlobsetEngineV4.TryParseNewDest(f.Dest, out _))
                    throw new InvalidDataException("Preset manifest adds a game file it cannot name.");
                int whole = checked((int)new FileInfo(added).Length);
                if (f.MainSize > whole) throw new InvalidDataException("Preset manifest entry's mainSize is larger than its file.");
                int main = f.MainSize is long m ? (int)m : whole;
                mods.Add(new ModFile(added, f.Dest, new HeaderSizes(main, main, whole - main, whole - main)));
                continue;
            }
            if (BlobsetEngineV4.IsEntryDest(f.Dest))
            {
                string main = ResolvePackSource(presetDir, f.Src, NewEntryExtensions);
                if (f.WemId is not null || f.MainSize is not null || f.OrigSize is not null || f.OrigMd5 is null
                    || !BlobsetEngineV4.TryParseEntryDest(f.Dest, out ulong entryHash))
                    throw new InvalidDataException("Preset manifest changes a game file it cannot name.");
                if (!build) { mods.Add(new ModFile(main, f.Dest)); continue; }
                string whole = Path.Combine(Path.GetTempPath(), $"c26_entry_{Guid.NewGuid():N}.tmp");
                tempFiles.Add(whole);
                mods.Add(new ModFile(whole, f.Dest,
                    BlobsetEngineV4.BuildGameEntry(blobset, backup, entryHash, main, f.OrigMd5, whole)));
                continue;
            }
            if (f.MainSize is not null) throw new InvalidDataException("Preset manifest entry has a mainSize it cannot use.");

            string src = ResolvePackSource(presetDir, f.Src);

            if (TryParseSoundEventDest(f.Dest, out string like, out string soundEvent))
            {
                if (f.WemId is not null || !src.EndsWith(".wem", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Preset manifest entry for {f.Dest} must be a .wem recording.");
                if (!eventBanks.TryGetValue(like, out var bank))
                    eventBanks[like] = bank = FindBankOf(blobset, map, backup, like);
                if (!bankEvents.TryGetValue(bank, out var added))
                    bankEvents[bank] = added = new();
                added.Add((like, soundEvent, src));
                continue;
            }

            if (TryParseKpxtDest(f.Dest, out string contentId, out string assetPath))
            {
                if (f.WemId is not null || !src.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Preset manifest entry for {f.Dest} must be a .dds texture.");
                if (!kpxtGroups.TryGetValue(contentId, out var group))
                    kpxtGroups[contentId] = group = new();
                if (group.Any(g => string.Equals(g.AssetPath, assetPath, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"This pack replaces {assetPath} more than once.");
                group.Add((assetPath, src, f.OrigMd5));
                continue;
            }

            // Fingerprint check + relocation (audio entries; textures are name-keyed)
            string dest = f.Dest.Replace('\\', '/').StartsWith("textures/", StringComparison.OrdinalIgnoreCase)
                ? f.Dest
                : ResolveDest(map, blobset, backup, f, relocations);

            if (f.WemId is not null)
            {
                dest = dest.Replace('\\', '/');   // one spelling a bank, so it is rebuilt once
                if (!bankGroups.TryGetValue(dest, out var group))
                    bankGroups[dest] = group = new List<(uint, string)>();
                group.Add(((uint)f.WemId.Value, src));
            }
            else if (dest.Replace('\\', '/').StartsWith("textures/", StringComparison.OrdinalIgnoreCase))
            {
                textures.Add((src, dest));
            }
            else
            {
                mods.Add(new ModFile(src, dest));
            }
        }

        // Every copy of every container this pack edits. Resolved up front so a
        // dry run reports all of them: two packs touching the same container
        // collide at every copy, and the overlap check must see that.
        var kpxtTargets = ResolveKpxtTargets(blobset, mapping, mappingList, kpxtGroups);

        // The archive each UI group rewrites, found by a file it holds rather than
        // by index — indexes move when the game is patched. Resolved up front so a
        // dry run reports it; one HUD collides with another here.
        var m3mpTargets = m3mpGroups.ToDictionary(
            g => g.Key,
            g => BlobsetEngineV4.FindM3mpArchive(mappingList, blobset, backup, g.Key, load: false),
            StringComparer.OrdinalIgnoreCase);

        // Two anchors can name files in the SAME archive. Each archive is rebuilt
        // once, from its original, with every group aimed at it: rebuilding per
        // anchor made two competing copies of one archive, and one group's files
        // were lost (Codex review of PR #31). The same file twice is refused.
        var m3mpArchives = new Dictionary<string, (string BaseFile, string EntryPath, List<(string ArchivePath, string SrcFile)> Files)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (anchor, group) in m3mpGroups)
        {
            var target = m3mpTargets[anchor];
            if (!m3mpArchives.TryGetValue(target.Entry.FilePath, out var merged))
                m3mpArchives[target.Entry.FilePath] = merged = (target.BaseFile, target.Entry.FilePath, new());
            foreach (var item in group)
            {
                if (merged.Files.Any(g => string.Equals(g.ArchivePath, item.ArchivePath, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"This pack replaces {item.ArchivePath} more than once.");
                merged.Files.Add(item);
            }
        }

        foreach (string bank in bankEvents.Keys) bankGroups.TryAdd(bank, new());

        var keys = bankGroups.Keys.Concat(textures.Select(t => t.DestKey))
                                  .Concat(mods.Select(m => m.DestKey))
                                  .Concat(kpxtTargets.SelectMany(t => t.Copies).Select(c => c.FilePath))
                                  .Concat(m3mpArchives.Keys)
                                  .ToList();
        if (!build) return new PreparedPreset(mods, keys, relocations, manifest.Files.Count);

        foreach (var (destKey, group) in bankGroups)
        {
            tempFiles.Add(RepackBank(blobset, map, backup, destKey, group, bankEvents.GetValueOrDefault(destKey)));
            mods.Add(new ModFile(tempFiles[^1], destKey));
        }

        foreach (var (srcFile, destKey) in textures)
        {
            string baseFile = ResolveBaseFile(blobset, map, backup, destKey);
            var (fileBytes, sizes) = TexturePacker.Repack(File.ReadAllBytes(baseFile), File.ReadAllBytes(srcFile));

            string tmp = Path.Combine(Path.GetTempPath(), $"c26_tex_{Guid.NewGuid():N}.bin");
            File.WriteAllBytes(tmp, fileBytes);
            tempFiles.Add(tmp);
            mods.Add(new ModFile(tmp, destKey, sizes));
        }

        foreach (var target in kpxtTargets)
            mods.AddRange(RepackContainers(blobset, map, backup, target, tempFiles, acceptDifferentArt));

        foreach (var archive in m3mpArchives.Values)
        {
            tempFiles.Add(RepackUiArchive(archive.BaseFile, archive.Files));
            mods.Add(new ModFile(tempFiles[^1], archive.EntryPath));
        }
        return new PreparedPreset(mods, keys, relocations, manifest.Files.Count);
    }

    private static async Task RunApplyAsync(Dictionary<string, string> opts)
    {
        string blobset   = RequireFile(opts, "blobset");
        string mapping   = RequireFile(opts, "mapping");
        string backup    = RequireAbsPath(opts, "backup");
        string presetDir = RequireAbsPath(opts, "preset");
        bool dryRun      = opts.ContainsKey("dry-run");
        // The app replaces a set it already holds (the Lua set) in place:
        // `--replacing folderHash/fileHash,...` names the slots that set holds.
        // Only those trust their saved backups; any other slot is checked.
        var ownSlots = ParseOwnSlots(opts.GetValueOrDefault("replacing"));

        // Recover before resolving anything: an interrupted apply leaves backups
        // and header bytes that fingerprint relocation would otherwise read as
        // the originals. A dry run changes nothing, so it only looks.
        if (!dryRun)
            BlobsetEngineV4.RecoverInterruptedApply(blobset, backup);

        var tempFiles = new List<string>();
        try
        {
            var prepared = PreparePreset(presetDir, blobset, mapping, backup, new MappingIndex(mapping), build: !dryRun, tempFiles,
                acceptDifferentArt: opts.ContainsKey("accept-different-art"));

            // --dry-run: report the entries this preset would claim and stop. Lets the
            // app refuse an apply that would collide with an already-applied preset
            // before anything on disk changes. Runs after fingerprint relocation, so
            // the keys reported are the ones apply would really use.
            if (dryRun)
            {
                var wouldTouch = BlobsetEngineV4.ResolveEntries(blobset, mapping, prepared.Keys);
                EmitLine(new
                {
                    type = "result",
                    ok = true,
                    dryRun = true,
                    entries = wouldTouch.Select(e => new
                    {
                        index      = e.Index,
                        destKey    = e.DestKey.Replace('\\', '/'),
                        folderHash = e.FolderHash,
                        fileHash   = e.FileHash,
                    }).ToList(),
                });
                return;
            }

            var touched = await BlobsetEngineV4.ApplyModsAsync(
                blobset, mapping, backup, prepared.Mods, ProgressReporter(), tag: presetDir, ownSlots: ownSlots);

            // `entries` is the per-preset ledger the app persists so this preset can
            // later be removed on its own, leaving other applied presets in place.
            EmitLine(new
            {
                type = "result",
                ok = true,
                applied = prepared.FileCount,
                relocated = prepared.Relocations.Count > 0 ? prepared.Relocations : null,
                entries = touched.Select(EntryJson).ToList(),
            });
        }
        finally
        {
            foreach (string tmp in tempFiles)
                try { File.Delete(tmp); } catch { /* best-effort cleanup */ }
        }
    }

    private static object EntryJson(AppliedEntry e) => new
    {
        index      = e.Index,
        destKey    = e.DestKey.Replace('\\', '/'),
        folderHash = e.FolderHash,
        fileHash   = e.FileHash,
        original   = new
        {
            mainComp   = e.Original.MainComp,
            mainUncomp = e.Original.MainUncomp,
            vramComp   = e.Original.VramComp,
            vramUncomp = e.Original.VramUncomp,
        },
    };

    // A tag is a ledger record's name (a pack id, or the camera set's). It is
    // echoed back and compared, never used as a path.
    private static readonly System.Text.RegularExpressions.Regex TagRe = new(
        @"^[A-Za-z0-9_.\-]{1,100}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private const long PlanMaxBytes = 64L * 1024 * 1024;

    /// <summary>
    /// switch --blobset --mapping --backup --plan &lt;json&gt; [--dry-run]
    ///
    /// One transaction from the applied set the app's ledger records to another
    /// (BlobsetEngineV4.SwitchAsync). The plan:
    ///   { "remove": [ { "tag", "entries": [ledger entries] } ],
    ///     "apply":  [ { "tag", "preset": "&lt;absolute pack or build folder&gt;" } ],
    ///     "keep":   [ "&lt;folder&gt;/&lt;file&gt;" ] }   ← hash paths of packs staying in
    /// A pack that cannot go in is reported, with every other one that cannot,
    /// as { ok:false, code:"PACK_REFUSED", refused:[{tag, code, error}] } before
    /// anything is written. --dry-run stops there.
    /// </summary>
    private static async Task<int> RunSwitchAsync(Dictionary<string, string> opts)
    {
        string blobset  = RequireFile(opts, "blobset");
        string backup   = RequireAbsPath(opts, "backup");
        string planPath = RequireFile(opts, "plan");
        bool dryRun     = opts.ContainsKey("dry-run");

        if (new FileInfo(planPath).Length > PlanMaxBytes)
            throw new InvalidDataException("The switch plan is implausibly large.");

        using var doc = JsonDocument.Parse(File.ReadAllBytes(planPath));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("The switch plan is not a JSON object.");

        string Tag(JsonElement o)
        {
            string tag = o.TryGetProperty("tag", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
            if (!TagRe.IsMatch(tag)) throw new InvalidDataException($"The switch plan names a pack it cannot: \"{tag}\".");
            return tag;
        }

        var removals = new List<SwitchRemoval>();
        if (root.TryGetProperty("remove", out var rem) && rem.ValueKind == JsonValueKind.Array)
            foreach (var r in rem.EnumerateArray())
                removals.Add(new SwitchRemoval(Tag(r), ReadLedgerEntries(r)));

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("keep", out var keepArr) && keepArr.ValueKind == JsonValueKind.Array)
            foreach (var k in keepArr.EnumerateArray())
                if (k.GetString() is string s) keep.Add(s.Replace('\\', '/'));

        var applyDirs = new List<(string Tag, string Dir, bool AcceptDifferentArt)>();
        if (root.TryGetProperty("apply", out var app) && app.ValueKind == JsonValueKind.Array)
            foreach (var a in app.EnumerateArray())
            {
                string dir = a.TryGetProperty("preset", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : "";
                if (!Path.IsPathFullyQualified(dir)) throw new InvalidDataException("The switch plan's preset folders must be absolute paths.");
                // The player's earlier yes to stadium art that differs in their
                // copy of the game (the app remembers it per pack version).
                bool accept = a.TryGetProperty("acceptDifferentArt", out var acc) && acc.ValueKind == JsonValueKind.True;
                applyDirs.Add((Tag(a), Path.GetFullPath(dir), accept));
            }

        // Removing needs only the ledger's entries; the index is for what goes in.
        string? mapping = applyDirs.Count > 0 || opts.ContainsKey("mapping") ? RequireFile(opts, "mapping") : null;

        if (!dryRun) BlobsetEngineV4.RecoverInterruptedApply(blobset, backup);

        var tempFiles = new List<string>();
        try
        {
            var map      = mapping is null ? null : new MappingIndex(mapping);
            var refused  = new List<SwitchRefusal>();
            var applies  = new List<SwitchApply>();
            var reloc    = new List<string>();
            foreach (var (tag, dir, acceptArt) in applyDirs)
            {
                try
                {
                    var prepared = PreparePreset(dir, blobset, mapping!, backup, map!, build: !dryRun, tempFiles, acceptArt);
                    applies.Add(new SwitchApply(tag, dryRun
                        ? prepared.Keys.Select(k => new ModFile("", k)).ToList()
                        : prepared.Mods));
                    reloc.AddRange(prepared.Relocations);
                }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException
                                              or UnauthorizedAccessException or KeyNotFoundException)
                {
                    refused.Add(new SwitchRefusal(tag, RefusalCode(ex), ex.Message));
                }
            }

            if (refused.Count == 0)
            {
                try
                {
                    if (dryRun)
                        refused.AddRange(BlobsetEngineV4.CheckSwitch(blobset, mapping, backup, removals, applies, keep));
                    else
                    {
                        var outcome = await BlobsetEngineV4.SwitchAsync(
                            blobset, mapping, backup, removals, applies, keep, ProgressReporter());
                        EmitLine(new
                        {
                            type = "result",
                            ok = true,
                            applied  = outcome.Applied.ToDictionary(kv => kv.Key, kv => kv.Value.Select(EntryJson).ToList()),
                            removed  = outcome.Removed,
                            restored = outcome.Restored,
                            replaced = outcome.Replaced,
                            skipped  = outcome.Skipped,
                            relocated = reloc.Count > 0 ? reloc : null,
                        });
                        return 0;
                    }
                }
                catch (SwitchRefusedException ex)
                {
                    refused.AddRange(ex.Refusals);
                }
            }
            else if (dryRun)
            {
                // Packs that could not even be read are reported; the rest are
                // still checked, so the player sees every problem at once.
                refused.AddRange(BlobsetEngineV4.CheckSwitch(blobset, mapping, backup, removals, applies, keep));
            }

            if (refused.Count == 0)
            {
                EmitLine(new { type = "result", ok = true, dryRun = true });
                return 0;
            }
            EmitLine(new
            {
                type = "result",
                ok = false,
                code = "PACK_REFUSED",
                dryRun = dryRun ? true : (bool?)null,
                error = refused[0].Message,
                refused = refused.Select(r => new { tag = r.Tag, code = r.Code, error = r.Message }).ToList(),
            });
            return 1;
        }
        finally
        {
            foreach (string tmp in tempFiles)
                try { File.Delete(tmp); } catch { /* best-effort cleanup */ }
        }
    }

    // A fixed category for a pack that cannot go in; the app shows the message
    // and offers to leave the pack out.
    private static string RefusalCode(Exception ex) =>
        ex.Message.Contains("needs an update", StringComparison.OrdinalIgnoreCase) ? "needs_update"
        : ex is KeyNotFoundException ? "missing_entry"
        : "pack_invalid";

    private static List<AppliedEntry> ReadLedgerEntries(JsonElement record)
    {
        var entries = new List<AppliedEntry>();
        if (!record.TryGetProperty("entries", out var arr) || arr.ValueKind != JsonValueKind.Array) return entries;
        foreach (var e in arr.EnumerateArray())
        {
            var o = e.GetProperty("original");
            entries.Add(new AppliedEntry(
                e.GetProperty("index").GetInt32(),
                e.TryGetProperty("destKey", out var dk) ? dk.GetString() ?? "" : "",
                e.GetProperty("folderHash").GetString() ?? throw new InvalidDataException("ledger entry missing folderHash"),
                e.GetProperty("fileHash").GetString() ?? throw new InvalidDataException("ledger entry missing fileHash"),
                new HeaderSizes(
                    o.GetProperty("mainComp").GetInt32(),
                    o.GetProperty("mainUncomp").GetInt32(),
                    o.GetProperty("vramComp").GetInt32(),
                    o.GetProperty("vramUncomp").GetInt32())));
        }
        return entries;
    }

    /// <summary>
    /// Reverts one preset using the ledger the app saved at apply time, leaving
    /// any other applied presets alone. `--keep` optionally lists hash paths
    /// ("&lt;folder&gt;/&lt;file&gt;") still owned by another preset, so the shared
    /// backup copy is preserved rather than moved out.
    /// </summary>
    private static async Task RunRestorePresetAsync(Dictionary<string, string> opts)
    {
        string blobset = RequireFile(opts, "blobset");
        string backup  = RequireAbsPath(opts, "backup");
        string ledger  = RequireFile(opts, "ledger");

        // A removal must never start on top of a half-finished apply.
        BlobsetEngineV4.RecoverInterruptedApply(blobset, backup);

        using var doc = JsonDocument.Parse(File.ReadAllText(ledger));
        var root = doc.RootElement;

        var entries = new List<AppliedEntry>();
        if (root.TryGetProperty("entries", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                var o = e.GetProperty("original");
                entries.Add(new AppliedEntry(
                    e.GetProperty("index").GetInt32(),
                    e.TryGetProperty("destKey", out var dk) ? dk.GetString() ?? "" : "",
                    e.GetProperty("folderHash").GetString() ?? throw new InvalidDataException("ledger entry missing folderHash"),
                    e.GetProperty("fileHash").GetString() ?? throw new InvalidDataException("ledger entry missing fileHash"),
                    new HeaderSizes(
                        o.GetProperty("mainComp").GetInt32(),
                        o.GetProperty("mainUncomp").GetInt32(),
                        o.GetProperty("vramComp").GetInt32(),
                        o.GetProperty("vramUncomp").GetInt32())));
            }
        }
        if (entries.Count == 0)
            throw new InvalidOperationException("Ledger contains no entries to restore.");

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("keep", out var keepArr) && keepArr.ValueKind == JsonValueKind.Array)
            foreach (var k in keepArr.EnumerateArray())
                if (k.GetString() is string s) keep.Add(s.Replace('\\', '/'));

        var (restored, skipped) = await BlobsetEngineV4.RestoreEntriesAsync(
            blobset, backup, entries, keep, ProgressReporter());

        EmitLine(new { type = "result", ok = true, restored, skipped, entries = entries.Count });
    }

    private static async Task RunRestoreAsync(Dictionary<string, string> opts)
    {
        string blobset = RequireFile(opts, "blobset");
        string backup  = RequireAbsPath(opts, "backup");

        BlobsetEngineV4.RecoverInterruptedApply(blobset, backup);
        await BlobsetEngineV4.RestoreAsync(blobset, backup, ProgressReporter());

        EmitLine(new { type = "result", ok = true });
    }

    private static async Task RunExtractAsync(Dictionary<string, string> opts)
    {
        string blobset = RequireFile(opts, "blobset");
        string mapping = RequireFile(opts, "mapping");
        string outDir  = RequireAbsPath(opts, "out");

        var (wems, bnks, embedded) = await BlobsetEngineV4.ExtractAudioAsync(
            blobset, mapping, outDir, ProgressReporter());

        EmitLine(new { type = "result", ok = true, wems, bnks, embeddedWems = embedded });
    }

    /// <summary>
    /// Authoring helper: stamps origSize/origMd5 onto every audio entry of a
    /// preset manifest, fingerprinting the CURRENT original game files (backup-
    /// preferred if the preset is applied). Run once per pack release.
    /// </summary>
    private static void RunFingerprint(Dictionary<string, string> opts)
    {
        string blobset   = RequireFile(opts, "blobset");
        string mapping   = RequireFile(opts, "mapping");
        string presetDir = RequireAbsPath(opts, "preset");
        string backup    = opts.TryGetValue("backup", out string? b) ? b : Path.Combine(Path.GetTempPath(), "_none");

        string manifestPath = Path.Combine(presetDir, "manifest.json");
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!;
        var files = root["files"]?.AsArray()
            ?? throw new InvalidOperationException("Manifest has no files array");

        string gameDir      = Path.GetFullPath(Path.GetDirectoryName(blobset)!);
        var mappingList     = BlobsetEngineV4.ReadFileMapping(mapping);
        using var md5       = System.Security.Cryptography.MD5.Create();
        int stamped = 0;

        foreach (var node in files)
        {
            string? dest = node?["dest"]?.GetValue<string>();
            if (dest is null || dest.Replace('\\', '/').StartsWith("textures/", StringComparison.OrdinalIgnoreCase))
                continue; // textures are name-keyed — no fingerprint needed
            if (dest.Replace('\\', '/').StartsWith("kpxt/", StringComparison.OrdinalIgnoreCase))
                continue; // container textures carry their own origMd5, stamped by Pack Studio
            if (dest.Replace('\\', '/').StartsWith("m3mp/", StringComparison.OrdinalIgnoreCase))
                continue; // UI files are compiled on the player's machine from their own archive

            string normalizedKey = dest.Replace('/', Path.DirectorySeparatorChar);
            var entry = mappingList.Find(e =>
                string.Equals(e.FilePath.Replace('/', Path.DirectorySeparatorChar), normalizedKey,
                    StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"No mapping entry for: {dest}");

            string backupFile = Path.Combine(backup, entry.FolderHash, entry.FileHash);
            string original   = File.Exists(backupFile) ? backupFile : Path.Combine(gameDir, entry.FolderHash, entry.FileHash);
            if (!File.Exists(original))
                throw new FileNotFoundException($"Game file not found for: {dest}");

            using var fs = File.OpenRead(original);
            node!["origSize"] = new FileInfo(original).Length;
            node["origMd5"]   = Convert.ToHexString(md5.ComputeHash(fs));
            stamped++;
        }

        var writeOpts = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(manifestPath, root.ToJsonString(writeOpts));
        EmitLine(new { type = "result", ok = true, stamped });
    }

    /// <summary>
    /// Transcodes a 32-bpp uncompressed DDS (BGRA, as Pillow writes) into a
    /// block-compressed DDS with mips — for authoring the field textures the
    /// game stores compressed. Input carries its own dimensions.
    /// <c>--format bc1</c> (default) for boundary boards and field textures,
    /// <c>bc7</c> for stumps, sponsor boards and anything needing real alpha.
    /// </summary>
    private static void RunMkDds(Dictionary<string, string> opts)
    {
        string inPath  = RequireFile(opts, "in");
        string outPath = RequireAbsPath(opts, "out");
        string format  = (opts.TryGetValue("format", out string? f) ? f : "bc1").ToLowerInvariant();
        if (format is not ("bc1" or "bc7"))
            throw new ArgumentException($"Unknown --format '{format}'. Expected bc1 or bc7.");

        byte[] dds = File.ReadAllBytes(inPath);
        if (dds.Length < 128 || BitConverter.ToUInt32(dds, 0) != 0x20534444)
            throw new InvalidDataException("Input is not a DDS file");
        if (BitConverter.ToUInt32(dds, 84) != 0) // fourCC must be 0 (uncompressed)
            throw new InvalidDataException("Input DDS must be uncompressed 32-bpp (no fourCC)");

        int height = (int)BitConverter.ToUInt32(dds, 12);
        int width  = (int)BitConverter.ToUInt32(dds, 16);
        int bpp    = (int)BitConverter.ToUInt32(dds, 88);
        if (bpp != 32)
            throw new InvalidDataException($"Input DDS must be 32-bpp, got {bpp}");

        // Pixel data follows the 128-byte header. Game masks are BGRA
        // (R=0x00FF0000) → swap B/R into the encoder's RGBA order.
        int need = width * height * 4;
        if (dds.Length < 128 + need)
            throw new InvalidDataException("Input DDS pixel data truncated");
        var rgba = new byte[need];
        for (int i = 0; i < need; i += 4)
        {
            rgba[i]     = dds[128 + i + 2]; // R <- B position
            rgba[i + 1] = dds[128 + i + 1]; // G
            rgba[i + 2] = dds[128 + i];     // B <- R position
            rgba[i + 3] = dds[128 + i + 3]; // A
        }

        byte[] encoded = format == "bc7"
            ? Bc7Encoder.EncodeDds(rgba, width, height)
            : Bc1Encoder.EncodeDds(rgba, width, height);
        File.WriteAllBytes(outPath, encoded);
        EmitLine(new { type = "result", ok = true, format, width, height, bytes = encoded.Length });
    }

    private static async Task RunExtractTexAsync(Dictionary<string, string> opts)
    {
        string blobset = RequireFile(opts, "blobset");
        string outDir  = RequireAbsPath(opts, "out");
        int limit      = opts.TryGetValue("limit", out string? l) ? int.Parse(l) : 0;
        bool namesOnly = opts.ContainsKey("names-only");
        string? only   = opts.TryGetValue("only", out string? o) ? o : null;

        var (textures, skippedTxpk, catalog) = await TextureExtractor.ExtractAsync(
            blobset, outDir, limit, namesOnly, only, ProgressReporter());

        TextureExtractor.WriteCatalogCsv(outDir, catalog);
        EmitLine(new { type = "result", ok = true, textures, skippedTxpk });
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private sealed class Manifest
    {
        public List<ManifestFile> Files { get; } = new();
    }

    private sealed class ManifestFile
    {
        public string? Src      { get; set; }
        public string? Dest     { get; set; }
        public long?   WemId    { get; set; }  // set → replace this WEM inside the .bnk at Dest
        public long?   OrigSize { get; set; }  // fingerprint of the ORIGINAL file at Dest —
        public string? OrigMd5  { get; set; }  // lets apply relocate after a game update
        public long?   MainSize { get; set; }  // new/ dests only: the length of the file's first part
    }

    private const long ManifestMaxBytes = 1024 * 1024;

    /// <summary>
    /// Reads manifest.json with exactly the property names the app's importer
    /// validates, and refuses anything the two could read differently.
    /// </summary>
    /// <remarks>
    /// This used to be a case-insensitive deserialize. JavaScript validated the
    /// lowercase <c>src</c>; a manifest that ALSO carried <c>Src</c> passed that
    /// check and then had its second spelling win here — an absolute path to any
    /// file on the machine, copied into the game. Two parsers of one untrusted
    /// file must agree on what it says, so names are matched ordinally, and an
    /// object holding two keys that differ only by case (or a duplicate key) is
    /// rejected outright rather than resolved one way or the other.
    /// </remarks>
    private static Manifest ReadManifest(string presetDir)
    {
        string manifestPath = Path.Combine(presetDir, "manifest.json");
        var info = new FileInfo(manifestPath);
        if (!info.Exists)
            throw new FileNotFoundException($"Preset manifest not found: {manifestPath}");
        if (info.Length > ManifestMaxBytes)
            throw new InvalidDataException("Preset manifest is implausibly large.");

        using var doc = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Preset manifest is not a JSON object.");
        RequireDistinctKeys(root, "manifest");

        var manifest = new Manifest();
        if (!root.TryGetProperty("files", out var files)) return manifest;
        if (files.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Preset manifest \"files\" must be an array.");

        int i = 0;
        foreach (var f in files.EnumerateArray())
        {
            string at = $"files[{i++}]";
            if (f.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Preset manifest {at} is not an object.");
            RequireDistinctKeys(f, at);
            manifest.Files.Add(new ManifestFile
            {
                Src      = OptString(f, "src", at),
                Dest     = OptString(f, "dest", at),
                WemId    = OptInteger(f, "wemId", at),
                OrigSize = OptInteger(f, "origSize", at),
                OrigMd5  = OptString(f, "origMd5", at),
                MainSize = OptInteger(f, "mainSize", at),
            });
        }
        return manifest;
    }

    private static void RequireDistinctKeys(JsonElement obj, string where)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in obj.EnumerateObject())
            if (!seen.Add(p.Name))
                throw new InvalidDataException(
                    $"Preset manifest {where} names \"{p.Name}\" more than once (ignoring case), " +
                    "so it could be read two ways. Refusing it.");
    }

    private static string? OptString(JsonElement obj, string name, string where)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Preset manifest {where}.{name} must be text.");
        return v.GetString();
    }

    private static long? OptInteger(JsonElement obj, string name, string where)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out long n) || n < 0)
            throw new InvalidDataException($"Preset manifest {where}.{name} must be a non-negative integer.");
        return n;
    }

    // What a pack may feed into the game. The game-asset half of app/packs.js's
    // ALLOWED_EXT; art and text never reach the engine.
    private static readonly HashSet<string> SourceExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".wem", ".bnk", ".dds" };

    // What an m3mp/ (UI archive) dest may take — and only it.
    private static readonly HashSet<string> XamlExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".xaml" };

    // What an m3mp/ dest naming a creator font (M3mpArchive.IsAddableFont) may take.
    private static readonly HashSet<string> FontExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".ttf", ".otf" };

    // What an m3mp/ dest naming a .lua file may take: compiled LuaJIT bytecode.
    private static readonly HashSet<string> LuaBytecodeExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".luac" };

    // What an m3mp/ dest naming a particle effect may take.
    private static readonly HashSet<string> EffectExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".efk" };

    // What a new/ dest may take: a finished game file Extra Cover built.
    private static readonly HashSet<string> NewEntryExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".entry" };

    // LuaJIT 2.1 bytecode as the game's own files carry it: "LJ", version 2,
    // flags 0x0a (stripped, FR2). Anything else would not load, or not as built.
    private static readonly byte[] GameLuaHeader = { 0x1B, 0x4C, 0x4A, 0x02, 0x0A };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly char[] ForbiddenSourceChars = { '\\', ':', '\0', '*', '?', '"', '<', '>', '|' };

    /// <summary>
    /// Turns a manifest <c>src</c> into a path that is provably a regular file
    /// inside the pack folder, or throws before anything outside it is touched.
    /// </summary>
    /// <remarks>
    /// Checked lexically first, so a UNC, drive, stream or device path is refused
    /// before Windows is asked to resolve it (resolving a \\host\share path is
    /// itself an outbound connection). Then containment of the resolved path.
    /// Then on disk: no component from the pack folder down may be a junction or
    /// symlink, because those point a contained-looking path anywhere.
    /// </remarks>
    internal static string ResolvePackSource(string presetDir, string? src, IReadOnlySet<string>? extensions = null)
    {
        extensions ??= SourceExtensions;
        if (string.IsNullOrEmpty(src))
            throw new InvalidDataException("Manifest file entry missing 'src'");
        void Refuse(string why) =>
            throw new UnauthorizedAccessException($"Refused pack source \"{src}\": {why}.");

        if (src.Length > 256) Refuse("the path is too long");
        if (src.IndexOfAny(ForbiddenSourceChars) >= 0 || src.Any(char.IsControl))
            Refuse("it contains a character a pack path may not use");
        if (src.StartsWith('/') || Path.IsPathRooted(src)) Refuse("it is not a path inside the pack");

        foreach (string seg in src.Split('/'))
        {
            if (seg.Length == 0 || seg == "." || seg == "..") Refuse("it leaves the pack folder");
            if (seg.EndsWith('.') || seg.EndsWith(' ')) Refuse("a path segment ends in a dot or space");
            if (ReservedDeviceNames.Contains(seg.Split('.')[0].TrimEnd())) Refuse("it names a Windows device");
        }
        if (!extensions.Contains(Path.GetExtension(src)))
            Refuse(ReferenceEquals(extensions, SourceExtensions)
                ? "only .wem, .bnk and .dds files can be applied to the game"
                : $"only {string.Join(", ", extensions)} files can be applied here");

        string root = Path.GetFullPath(presetDir).TrimEnd(Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(Path.Combine(root, src.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            Refuse("it resolves outside the pack folder");

        // Walk from the pack folder down to the file: every component must
        // exist and be a plain directory or file, never a reparse point.
        string current = root;
        if (!Directory.Exists(current)) throw new DirectoryNotFoundException($"Preset folder not found: {root}");
        if (IsReparsePoint(current)) Refuse("the pack folder is a link");
        foreach (string seg in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, seg);
            if (!File.Exists(current) && !Directory.Exists(current))
                throw new FileNotFoundException($"Preset file not found: {full}");
            if (IsReparsePoint(current)) Refuse("it passes through a link");
        }
        if (!File.Exists(full)) Refuse("it is not a file");
        return full;
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// Resolves a manifest dest key against the mapping, honouring the entry's
    /// fingerprint: if the file at the mapped index no longer matches
    /// origMd5 (game update shuffled indexes), searches same-kind entries by
    /// size + hash to find where the original content moved. Returns the
    /// resolved dest key, or throws when the content is gone from the game.
    /// </summary>
    private static string ResolveDest(
        MappingIndex map,
        string blobsetPath,
        string backupPath,
        ManifestFile f,
        List<string> relocations)
    {
        string dest = f.Dest!;
        if (f.OrigMd5 is null || f.OrigSize is null)
            return dest; // no fingerprint — trust the index (pre-fingerprint packs)

        string gameDir       = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);
        string normalizedKey = dest.Replace('/', Path.DirectorySeparatorChar);

        string OriginalFor(FileMappingEntry e)
        {
            // The pristine original is the backup when this slot is already modded
            string backup = Path.Combine(backupPath, e.FolderHash, e.FileHash);
            return File.Exists(backup) ? backup : Path.Combine(gameDir, e.FolderHash, e.FileHash);
        }

        string Md5Of(string file) => map.Md5Of(file);

        var entry = map.Find(dest);

        // Fast path: mapped file still matches the fingerprint
        if (entry is not null)
        {
            string orig = OriginalFor(entry);
            if (File.Exists(orig) &&
                new FileInfo(orig).Length == f.OrigSize &&
                string.Equals(Md5Of(orig), f.OrigMd5, StringComparison.OrdinalIgnoreCase))
                return dest;
        }

        // Relocate: same kind prefix (sound\wem, sound\bnk), same size, same hash
        string kindPrefix = normalizedKey[..(normalizedKey.LastIndexOf(Path.DirectorySeparatorChar) + 1)];
        // In mapping order, as before, so the same file wins when copies are identical.
        foreach (var (e, orig) in map.SameSize(kindPrefix, f.OrigSize.Value, OriginalFor))
        {
            if (!string.Equals(Md5Of(orig), f.OrigMd5, StringComparison.OrdinalIgnoreCase)) continue;

            relocations.Add($"{dest} -> {e.FilePath.Replace('\\', '/')}");
            return e.FilePath.Replace('\\', '/');
        }

        // Mods left behind by an update (header rewritten, file kept, no backup
        // to say what was there) make every relocation fail. That is not a pack
        // that needs an update, and saying so sent players to the creator.
        // They are a likely cause, not a certain one: the original may also
        // have changed in the update, so the pack-update advice stays.
        int leftovers = map.LeftoversIn(kindPrefix, blobsetPath);
        if (leftovers > 0)
            throw new InvalidOperationException(
                $"This pack cannot find the original of {dest}. Cricket 26 still holds {leftovers} sound file(s) " +
                "modded before the last game update, which Extra Cover did not install or can no longer undo, " +
                "and that may be why. Verify the game files in Steam (Settings → Troubleshooting), then install " +
                "again. If it still fails, this pack needs an update for the current version of Cricket 26.");

        throw new InvalidOperationException(
            $"The game file this preset replaces ({dest}) changed in a game update. " +
            "This preset needs an update for the new game version.");
    }

    // "kpxt/<32 hex>/<asset path>". The asset path is only ever compared with the
    // names in a container's directory, never used as a filesystem path, but it is
    // held to a plain character set anyway so a manifest cannot smuggle anything.
    private static readonly System.Text.RegularExpressions.Regex KpxtDestRe = new(
        @"^kpxt/(?<id>[0-9a-fA-F]{32})/(?<path>[A-Za-z0-9_\-./]{1,200})$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool TryParseKpxtDest(string dest, out string contentId, out string assetPath)
    {
        contentId = assetPath = "";
        string d = dest.Replace('\\', '/');
        if (!d.StartsWith("kpxt/", StringComparison.OrdinalIgnoreCase)) return false;
        var m = KpxtDestRe.Match(d);
        if (!m.Success || m.Groups["path"].Value.Contains(".."))
            throw new InvalidDataException($"Preset manifest names a texture container it cannot address: {dest}");
        contentId = m.Groups["id"].Value.ToLowerInvariant();
        assetPath = m.Groups["path"].Value;
        return true;
    }

    // "m3mp/<anchor>/<archive path>". The anchor is a file name the archive holds
    // (e.g. lcdscreen.xaml) and picks WHICH archive; the path names the file in it.
    private static readonly System.Text.RegularExpressions.Regex M3mpDestRe = new(
        @"^m3mp/(?<anchor>[A-Za-z0-9_\-.]{1,100})/(?<path>[A-Za-z0-9_\-./]{1,240})$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool TryParseM3mpDest(string dest, out string anchor, out string archivePath)
    {
        anchor = archivePath = "";
        string d = dest.Replace('\\', '/');
        if (!d.StartsWith("m3mp/", StringComparison.OrdinalIgnoreCase)) return false;
        var m = M3mpDestRe.Match(d);
        if (!m.Success || !M3mpArchive.IsSafeName(m.Groups["path"].Value) || m.Groups["anchor"].Value.Contains(".."))
            throw new InvalidDataException($"Preset manifest names an interface file it cannot address: {dest}");
        if (!m.Groups["path"].Value.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)
            && !m.Groups["path"].Value.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)
            && !m.Groups["path"].Value.EndsWith(".efk", StringComparison.OrdinalIgnoreCase)
            && !M3mpArchive.IsAddableFont(m.Groups["path"].Value))
            throw new InvalidDataException($"Only .xaml, .lua and .efk files, and a HUD's own font, can be written inside a game archive: {dest}");
        anchor = m.Groups["anchor"].Value;
        archivePath = m.Groups["path"].Value;
        return true;
    }

    /// <summary>
    /// The UI archive rebuilt from its ORIGINAL (<paramref name="baseFile"/>, the
    /// backup once Extra Cover has replaced it) with the group's XAML in place.
    /// Every replacement must name a file the archive already has and parse as
    /// XML; every untouched file is verified byte-identical by the rebuild. The
    /// one exception is a HUD's own font, which is ADDED to the font archive
    /// under a name no game file can have (M3mpArchive.IsAddableFont).
    /// </summary>
    private static string RepackUiArchive(string baseFile, List<(string ArchivePath, string SrcFile)> group)
    {
        const long MaxXaml = 4 << 20;
        var archive = M3mpArchive.Read(File.ReadAllBytes(baseFile));
        var overrides = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var additions = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (archivePath, src) in group)
        {
            if (M3mpArchive.IsAddableFont(archivePath))
            {
                if (!archive.Names.Any(n => n.StartsWith("noesis/workspace/fonts/", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("A HUD's font can only be added to the game's font archive.");
                if (new FileInfo(src).Length > M3mpArchive.MaxFontBytes)
                    throw new InvalidDataException($"{archivePath} is too large for a HUD font.");
                byte[] font = File.ReadAllBytes(src);
                M3mpArchive.RequireFont(font, archivePath);
                // Content-addressed: the name is the first 16 hex of its SHA-256.
                string want = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(font))[..16].ToLowerInvariant();
                if (!archivePath.Contains("zz-ec-" + want + ".", StringComparison.Ordinal))
                    throw new InvalidDataException($"{archivePath} does not match its own contents.");
                // Rebuilt from the original, so the font is not there yet; if it
                // somehow is (the same bytes, by its name), it is replaced.
                if (archive.IndexOf(archivePath) >= 0) overrides[archivePath] = font;
                else additions[archivePath] = font;
                continue;
            }
            int i = archive.IndexOf(archivePath);
            if (i < 0)
                throw new InvalidOperationException(
                    $"The game's interface no longer has {archivePath}. This HUD pack needs an update for the new game version.");
            if (new FileInfo(src).Length > MaxXaml)
                throw new InvalidDataException($"{archivePath} is implausibly large for an interface file.");
            byte[] bytes = File.ReadAllBytes(src);
            if (archivePath.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
            {
                // bytecode replaces bytecode, in the game's exact format
                if (!archive.Slice(i).AsSpan().StartsWith(GameLuaHeader.AsSpan(0, 4)))
                    throw new InvalidDataException($"{archivePath} in the game is not LuaJIT bytecode; refusing to replace it.");
                if (!bytes.AsSpan().StartsWith(GameLuaHeader))
                    throw new InvalidDataException($"{archivePath}: the replacement is not LuaJIT 2.1 bytecode in the game's format.");
            }
            else if (archivePath.EndsWith(".efk", StringComparison.OrdinalIgnoreCase))
            {
                // An Effekseer binary effect: "SKFE", then the format version. The
                // game's archive mixes versions, so any it already holds is one it
                // can read.
                static bool IsEffect(ReadOnlySpan<byte> b) => b.Length > 8 && b.StartsWith("SKFE"u8);
                if (!IsEffect(archive.Slice(i)))
                    throw new InvalidDataException($"{archivePath} in the game is not a particle effect; refusing to replace it.");
                if (!IsEffect(bytes) || !Enumerable.Range(0, archive.Count).Any(n =>
                        IsEffect(archive.Slice(n)) && archive.Slice(n).AsSpan(0, 8).SequenceEqual(bytes.AsSpan(0, 8))))
                    throw new InvalidDataException($"{archivePath}: the replacement is not a particle effect this game can read.");
            }
            else M3mpArchive.RequireWellFormedXml(bytes, archivePath);
            overrides[archive.Names[i]] = bytes;
        }
        string tmp = Path.Combine(Path.GetTempPath(), $"c26_ui_{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(tmp, archive.Build(overrides, additions));
        return tmp;
    }

    /// <summary>
    /// Writes the original main part of one game file, named by its name hash, to
    /// `--out`. The MD5 it reports is what an "entry/" dest must give back.
    /// </summary>
    private static void RunEntryRead(Dictionary<string, string> opts)
    {
        string blobset = RequireFile(opts, "blobset");
        string backup  = RequireAbsPath(opts, "backup");
        string outFile = RequireAbsPath(opts, "out");
        if (!opts.TryGetValue("hash", out string? hex) || !BlobsetEngineV4.TryParseEntryDest(BlobsetEngineV4.GameEntryPrefix + hex, out ulong hash))
            throw new ArgumentException("--hash must be a 16-digit name hash");

        var entry = BlobsetEngineV4.ReadGameEntry(blobset, backup, hash);
        File.WriteAllBytes(outFile, entry.Main);
        EmitLine(new { type = "result", ok = true, md5 = entry.MainMd5, size = entry.Main.Length, vram = entry.Vram.Length });
    }

    /// <summary>
    /// Writes files from the game's ORIGINAL UI archive under <c>--out</c>:
    /// exact archive paths, or prefixes ending in '/'. Without <c>--files</c>,
    /// lists the archive instead. This is what Extra Cover compiles a HUD design
    /// against, on the player's own machine — no game XAML ships in a pack.
    /// </summary>
    private static void RunM3mpRead(Dictionary<string, string> opts)
    {
        string blobset = RequireFile(opts, "blobset");
        string mapping = RequireFile(opts, "mapping");
        string backup  = RequireAbsPath(opts, "backup");
        string outDir  = RequireAbsPath(opts, "out");
        if (!opts.TryGetValue("archive", out string? anchor) || !M3mpArchive.IsSafeName(anchor) || anchor.Contains('/'))
            throw new ArgumentException("--archive must name a file the archive holds, e.g. lcdscreen.xaml");

        var (entry, _, archive) = BlobsetEngineV4.FindM3mpArchive(
            BlobsetEngineV4.ReadFileMapping(mapping), blobset, backup, anchor);
        var wanted = opts.TryGetValue("files", out string? list)
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : Array.Empty<string>();

        string root = Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar);
        var written = new List<string>();
        for (int i = 0; i < archive!.Count; i++)
        {
            string name = archive.Names[i];
            bool want = wanted.Any(w => w.EndsWith('/')
                ? name.StartsWith(w, StringComparison.OrdinalIgnoreCase)
                : string.Equals(name, w, StringComparison.OrdinalIgnoreCase));
            if (!want || !M3mpArchive.IsSafeName(name)) continue;
            string dest = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, archive.Slice(i));
            written.Add(name);
        }
        EmitLine(new
        {
            type = "result",
            ok = true,
            archive = entry.FilePath.Replace('\\', '/'),
            files = wanted.Length > 0 ? written : archive.Names.ToList(),
            listed = wanted.Length == 0,
        });
    }

    /// <summary>
    /// Stadium art whose original in this game is a different picture from the
    /// one the pack was made against (same name, size and format). Refused unless
    /// the player agrees (<c>--accept-different-art</c>); the app asks.
    /// </summary>
    private sealed class ArtDiffersException(string message, List<string> textures) : InvalidOperationException(message)
    {
        public List<string> Textures { get; } = textures;
    }

    /// <summary>One container content to repack, with every copy of it and the edits for it.</summary>
    private sealed record KpxtTarget(
        string ContentId,
        List<FileMappingEntry> Copies,
        List<(string AssetPath, string SrcFile, string? OrigMd5)> Edits,
        bool Relocated);

    /// <summary>
    /// The containers a stadium-art pack writes, with every mapped copy of each.
    ///
    /// <para>
    /// <b>Found as made first, and only that, when it works.</b> Each pack entry
    /// names the container (by content id) of the game build it was made on. When
    /// every container is there, as on that build, this returns exactly what it
    /// always did and searches nothing.
    /// </para>
    ///
    /// <para>
    /// <b>Otherwise the missing ones are searched for.</b> A different build (the
    /// Xbox app's copy, or a game update) can list the same textures in a
    /// container whose directory differs, so its content id differs too. For each
    /// texture of a missing container, every other container in the game is read
    /// (directory only) for the same asset path at the same size; the texture's
    /// original fingerprint is then checked against every one the pack carries for
    /// that path when the container is rebuilt. Nothing is found: refused as
    /// before ("needs an update"), with what was looked for in the log.
    /// </para>
    /// </summary>
    private static List<KpxtTarget> ResolveKpxtTargets(
        string blobset, string mappingPath, List<FileMappingEntry> mapping,
        Dictionary<string, List<(string AssetPath, string SrcFile, string? OrigMd5)>> groups)
    {
        var targets = new List<KpxtTarget>();
        if (groups.Count == 0) return targets;

        var missing = new List<(string ContentId, List<(string AssetPath, string SrcFile, string? OrigMd5)> Group)>();
        foreach (var (contentId, group) in groups)
        {
            var copies = BlobsetEngineV4.ContainerCopies(mapping, contentId);
            if (copies.Count > 0)
            {
                Log("info", $"stadium art: container {ShortId(contentId)} found as made " +
                    $"({copies.Count} {(copies.Count == 1 ? "copy" : "copies")}, {group.Count} texture(s): {Leaves(group.Select(g => g.AssetPath))})");
                targets.Add(new KpxtTarget(contentId, copies, group, Relocated: false));
            }
            else missing.Add((contentId, group));
        }
        if (missing.Count == 0) return targets;

        // Searching finds containers by path and size alone; only the
        // fingerprint proves a found texture is the one the pack replaces. An
        // entry without one goes only into the container it names, never into
        // one found by searching (code review, 2026-12-01).
        var unprinted = missing.SelectMany(m => m.Group).Where(g => string.IsNullOrEmpty(g.OrigMd5)).Select(g => g.AssetPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (unprinted.Count > 0)
            throw new InvalidOperationException(
                $"This pack's stadium art ({Leaves(unprinted)}) was made for a container this game no longer has, " +
                "and carries no fingerprint to find it elsewhere. The pack needs an update.");

        if (!BlobsetEngineV4.IndexesContainers(mapping))
            throw new InvalidOperationException(
                "Extra Cover's game index is from an older version and doesn't include stadium art yet. " +
                "Re-index from Settings, then apply this pack again.");

        var containerRows = mapping.Where(e => ContentIdOf(e) is not null).ToList();
        var byContent = containerRows.GroupBy(e => ContentIdOf(e)!, StringComparer.OrdinalIgnoreCase)
                                     .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Index).ToList(), StringComparer.OrdinalIgnoreCase);
        Log("warn", $"stadium art: {missing.Count} of {groups.Count} container(s) this pack was made against " +
            $"are not in this game (the index lists {containerRows.Count} container files, {byContent.Count} distinct). " +
            "Searching the game's containers by texture name, size and fingerprint.");
        foreach (var (contentId, group) in missing)
            Log("warn", $"stadium art: container {ShortId(contentId)} not in this game; " +
                $"the pack edits {group.Count} texture(s) in it: {Leaves(group.Select(g => g.AssetPath))}");

        // What to look for: each missing texture's path and the size of the
        // replacement (FitDds requires the same size, so nothing else can fit).
        var wanted = new Dictionary<string, (uint W, uint H)?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, group) in missing)
            foreach (var g in group)
                wanted.TryAdd(g.AssetPath, DdsSize(g.SrcFile));
        var wantedLeaves = new HashSet<string>(wanted.Keys.Select(Leaf), StringComparer.OrdinalIgnoreCase);

        // Read every other container's directory once. The main part of a
        // container is never changed by a repack, so the game's file serves even
        // when it is modded right now.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string gameDir = Path.GetFullPath(Path.GetDirectoryName(blobset)!);
        var claimed = new HashSet<string>(targets.Select(t => t.ContentId), StringComparer.OrdinalIgnoreCase);
        var firstCopies = byContent.Where(kv => !claimed.Contains(kv.Key)).Select(kv => kv.Value[0]).ToList();
        // A container's id is the MD5 of its directory, so what a directory says
        // can never go stale: the first search saves them beside the index and
        // every later one reads the game only for containers it has not seen.
        // A wrong row could only nominate a container; the rebuild re-reads its
        // real directory and checks the original before anything is written.
        string cachePath = mappingPath + ".kpxt-dirs";
        var cache = LoadDirCache(cachePath);
        var directories = new System.Collections.Concurrent.ConcurrentDictionary<string, List<(string Path, uint W, uint H)>>(StringComparer.OrdinalIgnoreCase);
        var toRead = new List<FileMappingEntry>();
        foreach (var first in firstCopies)
        {
            string cid = ContentIdOf(first)!;
            if (cache.TryGetValue(cid, out var rows)) directories[cid] = rows;
            else toRead.Add(first);
        }
        int fromCache = directories.Count, unreadable = 0, notInHeader = 0, newlyRead = 0;
        if (toRead.Count > 0)
        {
            var sizes = BlobsetEngineV4.ReadEntrySizesMany(blobset, toRead);
            // Several at once: on the Xbox app's install one directory took ~110 ms,
            // almost all of it waiting on the disk.
            Parallel.ForEach(toRead, new ParallelOptions { MaxDegreeOfParallelism = 6 }, first =>
            {
                if (!sizes.TryGetValue(first, out var s)) { Interlocked.Increment(ref notInHeader); return; }
                string file = Path.Combine(gameDir, first.FolderHash, first.FileHash);
                var main = KpxtPacker.TryReadMain(file, (uint)s.MainComp, (uint)s.MainUncomp);
                var slots = main is null ? null : KpxtPacker.ParseDirectory(main);
                if (slots is null) { Interlocked.Increment(ref unreadable); return; }
                string cid = ContentIdOf(first)!;
                var rows = slots.Select(x => (x.AssetPath, x.Width, x.Height)).ToList();
                directories[cid] = rows;
                // Saved only under the id it really has (a file changed since the
                // index is still searched, never cached under the old id).
                if (string.Equals(KpxtPacker.ContentId(main!), cid, StringComparison.OrdinalIgnoreCase))
                {
                    lock (cache) cache[cid] = rows;
                    Interlocked.Increment(ref newlyRead);
                }
            });
            if (newlyRead > 0) SaveDirCache(cachePath, cache, byContent.Keys);
        }

        var hitsByPath = new Dictionary<string, List<(string ContentId, KpxtSlot Slot)>>(StringComparer.OrdinalIgnoreCase);
        var sameLeaf = new Dictionary<string, List<(string ContentId, KpxtSlot Slot)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cid, rows) in directories.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            foreach (var (path, w, h) in rows)
            {
                var slot = new KpxtSlot(0, path, w, h, 0, 0, 0);
                if (wanted.ContainsKey(path))
                    (hitsByPath.TryGetValue(path, out var l) ? l : hitsByPath[path] = new()).Add((cid, slot));
                else if (wantedLeaves.Contains(Leaf(path)))
                    (sameLeaf.TryGetValue(Leaf(path), out var l) ? l : sameLeaf[Leaf(path)] = new()).Add((cid, slot));
            }
        Log("info", $"stadium art: searched {directories.Count} container(s) in {sw.ElapsedMilliseconds} ms " +
            $"({fromCache} remembered from an earlier search, {toRead.Count} read from the game, " +
            $"{unreadable} unreadable, {notInHeader} no longer in the header)");

        // Every fingerprint the pack carries for a path is an acceptable original
        // for it, from whichever container the pack listed it under.
        var alternatives = groups.Values.SelectMany(g => g)
            .GroupBy(g => g.AssetPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.DistinctBy(e => (e.OrigMd5?.ToLowerInvariant(), e.SrcFile)).ToList(), StringComparer.OrdinalIgnoreCase);

        var relocated = new Dictionary<string, List<(string AssetPath, string SrcFile, string? OrigMd5)>>(StringComparer.OrdinalIgnoreCase);
        var notFound = new List<string>();
        foreach (var (path, size) in wanted)
        {
            string sizeText = size is { } z ? $"{z.W}x{z.H}" : "unknown size";
            var all = hitsByPath.GetValueOrDefault(path) ?? new();
            var fits = all.Where(h => size is { } z && h.Slot.Width == z.W && h.Slot.Height == z.H).ToList();
            if (fits.Count == 0)
            {
                notFound.Add(path);
                string elsewhere = all.Count > 0
                    ? $"same path at other sizes: {string.Join(", ", all.Select(h => $"{h.Slot.Width}x{h.Slot.Height}").Distinct())}"
                    : sameLeaf.TryGetValue(Leaf(path), out var leafHits)
                        ? $"same name under other folders: {string.Join(", ", leafHits.Select(h => $"{h.Slot.AssetPath} {h.Slot.Width}x{h.Slot.Height}").Distinct().Take(6))}"
                        : "no texture of that name in any container";
                Log("warn", $"stadium art: {path} ({sizeText}) NOT FOUND in this game; {elsewhere}");
                continue;
            }
            Log("info", $"stadium art: {path} ({sizeText}) found in {fits.Count} container(s): " +
                string.Join(", ", fits.Select(h => $"{ShortId(h.ContentId)} ({byContent[h.ContentId].Count} {(byContent[h.ContentId].Count == 1 ? "copy" : "copies")})")));
            foreach (var h in fits)
            {
                if (!relocated.TryGetValue(h.ContentId, out var edits)) relocated[h.ContentId] = edits = new();
                edits.AddRange(alternatives[path]);
            }
        }

        if (notFound.Count > 0)
        {
            Log("warn", $"stadium art: {notFound.Count} of {wanted.Count} texture(s) from missing containers were not found; refusing the pack");
            throw new InvalidOperationException(
                $"The game art this pack replaces ({Leaf(notFound[0])}) isn't in your copy of Cricket 26. " +
                "It changed in a game update, or your copy is a different build (the Xbox app's can differ). " +
                "This pack needs an update for your game version.");
        }

        foreach (var (cid, edits) in relocated)
        {
            Log("info", $"stadium art: container {ShortId(cid)} will take {edits.Select(e => e.AssetPath).Distinct(StringComparer.OrdinalIgnoreCase).Count()} texture(s) " +
                $"by search ({byContent[cid].Count} {(byContent[cid].Count == 1 ? "copy" : "copies")})");
            targets.Add(new KpxtTarget(cid, byContent[cid], edits, Relocated: true));
        }
        Log("warn", $"stadium art: every missing texture was found by search ({relocated.Count} container(s)); " +
            "each original is checked against the pack's fingerprints before anything is written");
        return targets;
    }

    // ── Container directory cache (<mapping>.kpxt-dirs) ──────────────────────
    // Text, one container per block:  "C <contentId> <rows>"  then  "<w> <h> <assetPath>"
    // per texture. Written only by a search (never on an install that finds
    // every container as made). Read strictly: anything unexpected discards
    // the whole file, which only costs a slower search.
    private const string DirCacheHeader = "extracover kpxt-dirs 1";
    private const long DirCacheMaxBytes = 64L * 1024 * 1024;
    private static readonly System.Text.RegularExpressions.Regex ContentIdRe = new("^[0-9a-f]{32}$");

    private static Dictionary<string, List<(string Path, uint W, uint H)>> LoadDirCache(string file)
    {
        var result = new Dictionary<string, List<(string, uint, uint)>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists) return result;
            if (info.Length > DirCacheMaxBytes) throw new InvalidDataException("too large");
            using var r = new StreamReader(file, System.Text.Encoding.UTF8);
            if (r.ReadLine() != DirCacheHeader) throw new InvalidDataException("unknown header");
            string? line;
            while ((line = r.ReadLine()) is not null)
            {
                var head = line.Split(' ');
                if (head.Length != 3 || head[0] != "C" || !ContentIdRe.IsMatch(head[1]) ||
                    !int.TryParse(head[2], out int n) || n < 1 || n > 100_000)
                    throw new InvalidDataException("bad container line");
                var rows = new List<(string, uint, uint)>(n);
                for (int i = 0; i < n; i++)
                {
                    var row = r.ReadLine()?.Split(' ', 3);
                    if (row is null || row.Length != 3 || !uint.TryParse(row[0], out uint w) || !uint.TryParse(row[1], out uint h) ||
                        w == 0 || h == 0 || w > 16384 || h > 16384 || row[2].Length is 0 or > 512)
                        throw new InvalidDataException("bad texture line");
                    rows.Add((row[2], w, h));
                }
                result[head[1]] = rows;
            }
        }
        catch (Exception ex)
        {
            Log("info", $"stadium art: saved container list not used ({ex.Message}); reading the game instead");
            result.Clear();
        }
        return result;
    }

    private static void SaveDirCache(string file, Dictionary<string, List<(string Path, uint W, uint H)>> cache, IEnumerable<string> inIndex)
    {
        string tmp = file + ".tmp";
        try
        {
            var keep = new HashSet<string>(inIndex, StringComparer.OrdinalIgnoreCase);
            using (var w = new StreamWriter(tmp, false, new System.Text.UTF8Encoding(false)))
            {
                w.NewLine = "\n";
                w.WriteLine(DirCacheHeader);
                foreach (var (cid, rows) in cache.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    var ok = rows.Where(x => x.Path.Length is > 0 and <= 512 && x.Path.IndexOfAny(new[] { '\n', '\r' }) < 0).ToList();
                    if (!keep.Contains(cid) || !ContentIdRe.IsMatch(cid) || ok.Count == 0) continue;
                    w.WriteLine($"C {cid} {ok.Count}");
                    foreach (var (path, tw, th) in ok) w.WriteLine($"{tw} {th} {path}");
                }
            }
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex)
        {
            Log("info", $"stadium art: could not save the container list ({ex.Message})");
            try { File.Delete(tmp); } catch { /* best effort */ }
        }
    }

    /// <summary>The content id in a <c>containers/&lt;id&gt;/&lt;index&gt;</c> mapping key, else null.</summary>
    private static string? ContentIdOf(FileMappingEntry e)
    {
        string p = e.FilePath.Replace('\\', '/');
        if (!p.StartsWith("containers/", StringComparison.OrdinalIgnoreCase)) return null;
        int end = p.IndexOf('/', 11);
        return end > 11 ? p[11..end].ToLowerInvariant() : null;
    }

    /// <summary>Width and height from a DDS file's header, or null when it is not one.</summary>
    private static (uint W, uint H)? DdsSize(string file)
    {
        try
        {
            using var fs = File.OpenRead(file);
            Span<byte> h = stackalloc byte[20];
            if (fs.Read(h) < 20 || !h[..4].SequenceEqual("DDS "u8)) return null;
            return (BitConverter.ToUInt32(h[16..20]), BitConverter.ToUInt32(h[12..16]));
        }
        catch { return null; }
    }

    private static string Leaf(string assetPath) => assetPath[(assetPath.LastIndexOf('/') + 1)..];
    private static string ShortId(string contentId) => contentId.Length > 8 ? contentId[..8] : contentId;
    private static string Leaves(IEnumerable<string> paths)
    {
        var list = paths.Select(Leaf).ToList();
        return list.Count <= 8 ? string.Join(", ", list) : string.Join(", ", list.Take(8)) + $" and {list.Count - 8} more";
    }

    // ── Engine log lines ─────────────────────────────────────────────────────
    // {"type":"log","level":"info"|"warn","msg":"…"} — the app writes each into
    // its own log, so a player's copied report shows what the engine looked for
    // and found. Never a path on the player's disk (game asset paths and content
    // ids are fine). Bounded per run so a large pack cannot flood the log.
    private const int MaxLogLines = 300;
    private static int _logLines;

    private static void Log(string level, string msg)
    {
        int n = Interlocked.Increment(ref _logLines);
        if (n > MaxLogLines + 1) return;
        EmitLine(n > MaxLogLines
            ? new { type = "log", level = "warn", msg = $"(further engine log lines left out after {MaxLogLines})" }
            : new { type = "log", level, msg = msg.Length > 1000 ? msg[..1000] + "…" : msg });
    }

    /// <summary>
    /// Builds the replacement file for every copy of one container. Copies are
    /// byte-identical in the shipped game, so a repack is done once per distinct
    /// base file and shared — the generic boundary set is 278 copies, and
    /// rebuilding it 278 times would be the whole cost of the apply.
    /// </summary>
    private static List<ModFile> RepackContainers(
        string blobset, MappingIndex map, string backup,
        KpxtTarget target,
        List<string> tempFiles,
        bool acceptDifferentArt)
    {
        var copies = target.Copies;
        var edits = target.Edits.Select(g => new KpxtPacker.Edit(g.AssetPath, File.ReadAllBytes(g.SrcFile), g.OrigMd5)).ToList();
        var built = new Dictionary<string, (string File, HeaderSizes Sizes)>(StringComparer.Ordinal);
        var result = new List<ModFile>();

        foreach (var copy in copies)
        {
            string baseFile = ResolveBaseFile(blobset, map, backup, copy.FilePath);
            // Main sizes and vramUncomp never change when a container is repacked,
            // so the live header describes the backed-up original as well.
            var live = BlobsetEngineV4.ReadEntrySizes(blobset, copy);

            string identity;
            using (var fs = File.OpenRead(baseFile))
                identity = $"{live.MainComp}:{live.MainUncomp}:{live.VramUncomp}:{Convert.ToHexString(System.Security.Cryptography.MD5.HashData(fs))}";

            if (!built.TryGetValue(identity, out var output))
            {
                string tmp = Path.Combine(Path.GetTempPath(), $"c26_kpxt_{Guid.NewGuid():N}.bin");
                tempFiles.Add(tmp);
                bool hasBackup = File.Exists(Path.Combine(backup, copy.FolderHash, copy.FileHash));
                string where = $"container {ShortId(target.ContentId)} " +
                    $"({(target.Relocated ? "found by search" : "found as made")}, entry {copy.Index})";
                string Detail(KpxtMismatchException ex) =>
                    (ex.AssetPath is null ? "" : $" texture={ex.AssetPath}") +
                    (ex.FoundMd5 is null ? "" : $" found={ex.FoundMd5}") +
                    (ex.ExpectedMd5 is null ? "" : $" expected={string.Join("|", ex.ExpectedMd5)}") +
                    (hasBackup ? " base=backup" : " base=game");
                // The container in the game is a mod left behind by an update (it
                // disagrees with its header and no backup says what was there):
                // only Steam can bring the original back. Never written over,
                // not even with the player's yes to different art.
                void RefuseLeftover()
                {
                    if (!hasBackup && BlobsetEngineV4.CountLeftovers(blobset, new[] { (copy.FolderHash, copy.FileHash) }) > 0)
                        throw new InvalidOperationException(BlobsetEngineV4.LeftoverModMessage(copy.FilePath));
                }

                // Without the player's yes (always, on Steam) Repack runs exactly
                // as it always did: it stops at the first original that differs.
                // Only with the yes does it collect them and write anyway.
                var differing = acceptDifferentArt ? new List<KpxtMismatchException>() : null;
                try
                {
                    var sizes = KpxtPacker.Repack(baseFile, live.MainComp, live.MainUncomp, live.VramUncomp, edits, tmp, differing);
                    built[identity] = output = (tmp, sizes);
                }
                catch (KpxtMismatchException ex)
                {
                    Log("warn", $"stadium art: {where} refused: {ex.Message}{Detail(ex)}");
                    RefuseLeftover();
                    string message = $"{ex.Message} This pack needs an update for the current version of Cricket 26.";
                    // A different original (not a missing texture) is the one
                    // refusal the app may ask about: same message, plus a code.
                    if (ex.FoundMd5 is not null && ex.AssetPath is not null)
                        throw new ArtDiffersException(message, new List<string> { ex.AssetPath });
                    throw new InvalidOperationException(message);
                }

                if (differing is { Count: > 0 })
                {
                    foreach (var d in differing)
                        Log("warn", $"stadium art: {where} original differs, replaced anyway (the player agreed): {d.Message}{Detail(d)}");
                    RefuseLeftover();
                }
            }
            result.Add(new ModFile(output.File, copy.FilePath, output.Sizes));
        }
        return result;
    }

    /// <summary>
    /// Builds a repacked copy of the bank at <paramref name="destKey"/> with the
    /// group's embedded WEMs replaced. The base bank is the backed-up original
    /// when one exists (so re-applying is deterministic), else the game's copy.
    /// Returns the temp file holding the repacked bank.
    /// </summary>
    private static string RepackBank(
        string blobsetPath,
        MappingIndex map,
        string backupPath,
        string destKey,
        List<(uint WemId, string SrcFile)> group,
        List<(string Like, string Event, string SrcFile)>? added)
    {
        byte[] repacked = File.ReadAllBytes(ResolveBaseFile(blobsetPath, map, backupPath, destKey));

        var replacements = group.ToDictionary(g => g.WemId, g => File.ReadAllBytes(g.SrcFile));
        if (replacements.Count > 0) repacked = BnkRepacker.ReplaceEmbeddedWems(repacked, replacements);
        foreach (var events in (added ?? new()).GroupBy(a => a.Like, StringComparer.OrdinalIgnoreCase))
            repacked = BnkEvents.Add(repacked, events.Key, events.Select(a => (a.Event, File.ReadAllBytes(a.SrcFile))).ToList());

        string tmp = Path.Combine(Path.GetTempPath(), $"c26_repack_{Guid.NewGuid():N}.bnk");
        File.WriteAllBytes(tmp, repacked);
        return tmp;
    }

    private static readonly System.Text.RegularExpressions.Regex SoundEventDestRe = new(
        "^sound-event/(?<like>[A-Za-z][A-Za-z0-9_]{0,79})/(?<name>[A-Za-z][A-Za-z0-9_-]{0,99})$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>"sound-event/&lt;like&gt;/&lt;name&gt;": a new sound event, added beside the event it is modelled on.</summary>
    internal static bool TryParseSoundEventDest(string dest, out string like, out string name)
    {
        like = name = "";
        string d = dest.Replace('\\', '/');
        if (!d.StartsWith("sound-event/", StringComparison.OrdinalIgnoreCase)) return false;
        var m = SoundEventDestRe.Match(d);
        if (!m.Success) throw new InvalidDataException($"Preset manifest names a sound event it cannot add: {dest}");
        like = m.Groups["like"].Value;
        name = m.Groups["name"].Value;
        return true;
    }

    /// <summary>
    /// The one soundbank that holds an event, found by what is inside: a bank's
    /// number moves when the game is updated, its events keep their names.
    /// </summary>
    private static string FindBankOf(string blobsetPath, MappingIndex map, string backupPath, string eventName)
    {
        string prefix = Path.Combine("sound", "bnk") + Path.DirectorySeparatorChar;
        var found = map.List
            .Select(e => e.FilePath.Replace('/', Path.DirectorySeparatorChar))
            .Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Where(p => BnkEvents.Holds(ResolveBaseFile(blobsetPath, map, backupPath, p), eventName))
            .ToList();
        if (found.Count != 1)
            throw new InvalidOperationException($"Adding sounds needs an update for this version of Cricket 26 ({found.Count} sound banks hold {eventName}).");
        return found[0].Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>
    /// Resolves the file to use as the pristine base when rebuilding a
    /// container (bank/texture): the backed-up original if this slot was
    /// already modded, else the game's current file.
    /// </summary>
    private static string ResolveBaseFile(
        string blobsetPath, MappingIndex map, string backupPath, string destKey)
    {
        string gameDir = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);

        // Reading the mapping here, per call, made a 278-copy container 278 reads of it.
        var entry = map.Find(destKey)
            ?? throw new KeyNotFoundException(BlobsetEngineV4.MissingEntryMessage(destKey));

        string backupFile = Path.Combine(backupPath, entry.FolderHash, entry.FileHash);
        string gameFile   = Path.Combine(gameDir, entry.FolderHash, entry.FileHash);
        string baseFile   = File.Exists(backupFile) ? backupFile : gameFile;
        if (!File.Exists(baseFile))
            throw new FileNotFoundException($"Game file not found for: {destKey}");
        return baseFile;
    }

    // Progress<T> posts callbacks to the thread pool, which lets progress lines
    // race past the final result line — emit synchronously instead.
    private sealed class SyncProgress : IProgress<(int Percent, string File)>
    {
        public void Report((int Percent, string File) p)
            => EmitLine(new { type = "progress", pct = p.Percent, file = p.File });
    }

    private static IProgress<(int Percent, string File)> ProgressReporter() => new SyncProgress();

    // Indexing also reports raw counts, so the UI can show a real file counter
    // and base an ETA on something finer than an integer percent.
    private sealed class SyncScanProgress : IProgress<(int Percent, string File, int Done, int Total)>
    {
        public void Report((int Percent, string File, int Done, int Total) p)
            { Status = $"Indexing {p.Done} of {p.Total} assets"; EmitLine(new { type = "progress", pct = p.Percent, file = p.File, done = p.Done, total = p.Total }); }
    }

    private static IProgress<(int Percent, string File, int Done, int Total)> ScanProgressReporter()
        => new SyncScanProgress();

    private static readonly object EmitLock = new();

    private static void EmitLine(object payload)
    {
        lock (EmitLock)
        {
            Console.WriteLine(JsonSerializer.Serialize(payload, JsonOpts));
            Console.Out.Flush();
        }
    }

    // `--replacing` slots: `folderHash/fileHash` pairs, comma separated.
    // A bare flag (an older app) names no slot, so every slot is checked.
    private static readonly System.Text.RegularExpressions.Regex SlotRe =
        new("^[0-9A-Za-z]{1,64}/[0-9A-Za-z]{1,64}$");
    internal static HashSet<string>? ParseOwnSlots(string? value)
    {
        if (string.IsNullOrEmpty(value) || value == "true") return null;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!SlotRe.IsMatch(part)) throw new ArgumentException($"Invalid --replacing slot: {part}");
            set.Add(part);
        }
        return set;
    }

    private static Dictionary<string, string> ParseOptions(IEnumerable<string> args)
    {
        var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? key = null;
        foreach (string arg in args)
        {
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (key is not null) opts[key] = "true"; // previous key was a value-less flag
                key = arg[2..];
            }
            else if (key is not null)
            {
                opts[key] = arg;
                key = null;
            }
            else
            {
                throw new ArgumentException($"Unexpected argument: {arg}");
            }
        }
        if (key is not null) opts[key] = "true"; // trailing flag
        return opts;
    }

    private static string RequireAbsPath(Dictionary<string, string> opts, string name)
    {
        if (!opts.TryGetValue(name, out string? value) || string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"Missing required option: --{name}");
        if (!Path.IsPathFullyQualified(value))
            throw new ArgumentException($"--{name} must be an absolute path: {value}");
        return Path.GetFullPath(value);
    }

    private static string RequireFile(Dictionary<string, string> opts, string name)
    {
        string path = RequireAbsPath(opts, name);
        if (!File.Exists(path))
            throw new FileNotFoundException($"--{name} file not found: {path}");
        return path;
    }
}
