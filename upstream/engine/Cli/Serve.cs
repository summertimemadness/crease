using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using C26Customizer.BlobsetEngine;

namespace C26Customizer.Cli;

/// <summary>
/// <c>serve</c>: a long-lived, read-mostly session for authoring tools (Pack
/// Studio). The one-shot commands start a process per operation, which is fine
/// for the app's apply/remove but far too slow for browsing tens of thousands
/// of textures. This keeps the blobset header in memory and answers requests
/// until stdin closes, so it can never outlive the tool that started it.
///
/// <para>
/// Protocol — one JSON object per line in each direction:
/// <code>
///   → {"id":7,"cmd":"read-texture","index":82057}
///   ← {"id":7,"type":"progress","pct":40,"msg":"…"}      (long commands only)
///   ← {"id":7,"type":"result","ok":true, …}
///   ← {"id":7,"type":"result","ok":false,"error":"…"}
/// </code>
/// Requests run concurrently and replies may arrive out of order; <c>id</c>
/// pairs them. Texture bytes are written to a file the caller names (<c>out</c>)
/// rather than sent inline — see <see cref="ReadTexture"/>.
/// </para>
///
/// <para>
/// Every command is a pure read of the game. Game files are only ever named by
/// blobset index — resolved through the header, inside the game folder — never
/// by a path the caller supplies. Caller paths are used only for files outside
/// the game: the mapping this engine writes, texture reads' <c>out</c> files,
/// and <c>encode</c>'s input and output.
/// </para>
/// </summary>
internal static class Serve
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly object WriteLock = new();
    private static StreamWriter _out = null!;

    private static readonly object StateLock = new();
    private static Library? _lib;

    private sealed class Library
    {
        public required string BlobsetPath;
        public required string GameDir;
        public required long Length;
        public required DateTime WriteTimeUtc;
        public required int Count;
        public required (string Folder, string File)[] Hashes;
        public required (uint MainComp, uint MainUncomp, uint VramComp, uint VramUncomp)[] Sizes;

        /// <summary>Indexes of the M3MP UI archives, found once per header read.</summary>
        public int[]? M3mp;

        public string FileOf(int index)
        {
            if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index), $"No entry {index}.");
            return Path.Combine(GameDir, Hashes[index].Folder, Hashes[index].File);
        }
    }

    public static async Task<int> RunAsync()
    {
        _out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 1 << 16) { AutoFlush = false };
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

        var running = new ConcurrentDictionary<long, Task>();
        long seq = 0;
        // Requests are read on this thread, synchronously, not with ReadLineAsync:
        // its continuation needed a pool thread, and the pool is exactly what a
        // burst of reads fills, so intake stalled behind the work it should be
        // feeding, and Pack Studio's writes backed up into the stdin pipe.
        // The workers get headroom too: they block on file
        // IO, and the pool adds threads past the core count only slowly.
        ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
        ThreadPool.SetMinThreads(Math.Max(minWorkers, Environment.ProcessorCount * 4), minIo);
        while (input.ReadLine() is { } line)
        {
            // A fresh variable per request. This was once a `for` loop, whose
            // single loop variable the lambda captured: the next read replaced
            // it before the queued task ran, so under concurrent requests one was
            // handled twice and another never — its caller waited forever.
            if (line.Length == 0) continue;
            string request = line;
            long key = Interlocked.Increment(ref seq);
            var task = Task.Run(() => Handle(request));
            running[key] = task;
            _ = task.ContinueWith(_ => running.TryRemove(key, out Task? _), TaskScheduler.Default);
        }
        // stdin closed: the tool is gone. Finish what is in flight, then exit.
        await Task.WhenAll(running.Values);
        return 0;
    }

    private static void Handle(string line)
    {
        JsonNode? id = null;
        try
        {
            var req = JsonNode.Parse(line) as JsonObject
                      ?? throw new InvalidDataException("A request must be a JSON object.");
            id = req["id"]?.DeepClone();
            string cmd = (string?)req["cmd"] ?? throw new InvalidDataException("A request needs \"cmd\".");

            object result = cmd switch
            {
                "open"         => Open(req),
                "index"        => Index(req, id),
                "mapping"      => Mapping(req),
                "asset-paths"  => AssetPaths(req, id),
                "kpxt-scan"    => KpxtScan(req, id),
                "read-texture" => ReadTexture(req),
                "read-kpxt"    => ReadKpxt(req),
                "bnk-embedded" => BnkEmbedded(req),
                "encode"       => Encode(req),
                "m3mp-find"    => M3mpFind(req),
                "read-m3mp"    => ReadM3mp(req),
                _ => throw new ArgumentException($"Unknown command: {cmd}"),
            };

            var reply = JsonSerializer.SerializeToNode(result, JsonOpts)!.AsObject();
            reply["id"] = id;
            reply["type"] = "result";
            reply["ok"] = true;
            Emit(reply);
        }
        catch (Exception ex)
        {
            Emit(new JsonObject { ["id"] = id, ["type"] = "result", ["ok"] = false, ["error"] = ex.Message });
        }
    }

    private static void Emit(JsonObject o)
    {
        string text = o.ToJsonString(JsonOpts);
        lock (WriteLock)
        {
            _out.Write(text);
            _out.Write('\n');
            _out.Flush();
        }
    }

    private static void Progress(JsonNode? id, int pct, string msg) =>
        Emit(new JsonObject { ["id"] = id?.DeepClone(), ["type"] = "progress", ["pct"] = pct, ["msg"] = msg });

    // ── Session ──────────────────────────────────────────────────────────────

    private static object Open(JsonObject req)
    {
        string blobset = AbsFile(req, "blobset");
        var lib = Load(blobset);
        lock (StateLock) _lib = lib;
        return new { count = lib.Count, fingerprint = BlobsetEngineV4.HashTableIdentity(blobset) };
    }

    private static Library Load(string blobset)
    {
        var info = new FileInfo(blobset);
        var (count, hashes, sizes) = LibraryReader.ReadHeader(blobset);
        return new Library
        {
            BlobsetPath = blobset,
            GameDir = Path.GetFullPath(Path.GetDirectoryName(blobset)!),
            Length = info.Length,
            WriteTimeUtc = info.LastWriteTimeUtc,
            Count = count, Hashes = hashes, Sizes = sizes,
        };
    }

    /// <summary>
    /// The open library, re-read if the blobset changed underneath us. Applying a
    /// pack in Extra Cover rewrites the header's size table while the tool is
    /// open, and the sizes say how to read each entry.
    /// </summary>
    private static Library Lib()
    {
        lock (StateLock)
        {
            if (_lib is null) throw new InvalidOperationException("No game is open. Send \"open\" first.");
            var info = new FileInfo(_lib.BlobsetPath);
            if (info.Exists && (info.Length != _lib.Length || info.LastWriteTimeUtc != _lib.WriteTimeUtc))
                _lib = Load(_lib.BlobsetPath);
            return _lib;
        }
    }

    // ── Index ────────────────────────────────────────────────────────────────

    private static object Index(JsonObject req, JsonNode? id)
    {
        var lib = Lib();
        string mapping = AbsPath(req, "mapping");
        Directory.CreateDirectory(Path.GetDirectoryName(mapping)!);
        int last = -1;
        var progress = new InlineProgress(p =>
        {
            if (p.Percent == last) return;
            last = p.Percent;
            Progress(id, p.Percent, "Indexing the game…");
        });
        var counters = BlobsetEngineV4.WriteFileMappingAsync(lib.BlobsetPath, mapping, progress)
                                      .GetAwaiter().GetResult();
        return new
        {
            fileCount = BlobsetEngineV4.ReadFileMapping(mapping).Count,
            unreadable = counters.UnreadableCount,
            mismatched = counters.MismatchedCount,
            missing = counters.MissingCount,
        };
    }

    private sealed class InlineProgress(Action<(int Percent, string File, int Done, int Total)> report)
        : IProgress<(int Percent, string File, int Done, int Total)>
    {
        public void Report((int Percent, string File, int Done, int Total) value) => report(value);
    }

    /// <summary>
    /// Mapping rows as <c>[index, destKey, folderHash, fileHash]</c>, optionally
    /// limited to keys starting with one of <c>prefixes</c> (compared after
    /// normalising separators to '/').
    /// </summary>
    private static object Mapping(JsonObject req)
    {
        string mapping = AbsFile(req, "mapping");
        var prefixes = (req["prefixes"] as JsonArray)?.Select(p => (string?)p ?? "").Where(p => p.Length > 0).ToArray()
                       ?? Array.Empty<string>();
        var rows = new List<object[]>();
        foreach (var m in BlobsetEngineV4.ReadFileMapping(mapping))
        {
            string key = m.FilePath.Replace('\\', '/');
            if (prefixes.Length > 0 && !prefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            rows.Add(new object[] { m.Index, key, m.FolderHash, m.FileHash });
        }
        return new { rows };
    }

    // ── Textures ─────────────────────────────────────────────────────────────

    /// <summary>Asset paths of the given mini-TXPK entries, read in parallel.</summary>
    private static object AssetPaths(JsonObject req, JsonNode? id)
    {
        var lib = Lib();
        int[] indexes = Ints(req, "indexes");
        var paths = new ConcurrentDictionary<int, string>();
        int done = 0, lastPct = -1;

        Parallel.ForEach(indexes, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
        {
            if (i >= 0 && i < lib.Count)
            {
                var s = lib.Sizes[i];
                string? p = LibraryReader.TryReadAssetPath(lib.FileOf(i), s.MainComp != s.MainUncomp);
                if (p is not null) paths[i] = p;
            }
            int n = Interlocked.Increment(ref done);
            if (n % 2048 == 0)
            {
                int pct = (int)(100L * n / Math.Max(1, indexes.Length));
                if (pct != Volatile.Read(ref lastPct)) { Volatile.Write(ref lastPct, pct); Progress(id, pct, "Reading the texture library…"); }
            }
        });

        return new { paths = paths.OrderBy(kv => kv.Key).Select(kv => new object[] { kv.Key, kv.Value }).ToList() };
    }

    /// <summary>
    /// Every KPXT container: entries that carry vram data and are not in
    /// <c>exclude</c> (the caller's mini-TXPK indexes — those are textures on
    /// their own, never containers).
    /// </summary>
    private static object KpxtScan(JsonObject req, JsonNode? id)
    {
        var lib = Lib();
        var exclude = new HashSet<int>(Ints(req, "exclude"));
        var candidates = new List<int>();
        for (int i = 0; i < lib.Count; i++)
            if (lib.Sizes[i].VramUncomp != 0 && !exclude.Contains(i)) candidates.Add(i);

        Progress(id, 0, "Reading texture packs…");
        var found = new ConcurrentBag<object>();
        Parallel.ForEach(candidates, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
        {
            var c = LibraryReader.TryReadContainer(lib.FileOf(i), lib.Sizes[i]);
            if (c is null) return;
            found.Add(new
            {
                index = i,
                folder = lib.Hashes[i].Folder,
                file = lib.Hashes[i].File,
                contentId = c.Value.ContentId,
                bytes = (long)lib.Sizes[i].MainComp + lib.Sizes[i].VramComp,
                subs = c.Value.Subs.Select(s => new object[]
                    { s.Slot, s.AssetPath, s.Width, s.Height, s.ImageType, s.VramOffset, s.VramSize }).ToList(),
            });
        });
        return new { containers = found.ToList() };
    }

    // Texture bytes go to the file the caller names in "out", not into the
    // reply: an uncompressed 2048px texture is 16 MB, and as base64 in a JSON
    // line it cost 1–3 s per thumbnail where the bytes themselves take ~30 ms.

    private static object ReadTexture(JsonObject req)
    {
        var lib = Lib();
        int index = Int(req, "index");
        string output = AbsPath(req, "out");
        var t = LibraryReader.ReadTexture(lib.FileOf(index), lib.Sizes[index]);
        if (t is null) return new { found = false };
        WriteOut(output, t.Value.Dds);
        return new { found = true, assetPath = t.Value.AssetPath, bytes = t.Value.Dds.Length };
    }

    private static object ReadKpxt(JsonObject req)
    {
        var lib = Lib();
        int index = Int(req, "index");
        uint offset = (uint)Long(req, "offset");
        uint size = (uint)Long(req, "size");
        string output = AbsPath(req, "out");
        // Optional "base": read this copy of the entry instead of the game's, i.e.
        // the original Extra Cover backed up before a pack replaced it. A stadium
        // edit never changes a container's main part or uncompressed vram size
        // (KpxtPacker.Repack), so the live header's values still describe the
        // backup; only its compressed vram length differs, and that is the
        // backup's file length past the main part.
        string file = lib.FileOf(index);
        var sizes = lib.Sizes[index];
        if (!string.IsNullOrEmpty((string?)req["base"]))
        {
            file = AbsFile(req, "base");
            long vramComp = new FileInfo(file).Length - sizes.MainComp;
            if (vramComp <= 0 || vramComp > uint.MaxValue) return new { found = false };
            sizes = (sizes.MainComp, sizes.MainUncomp, (uint)vramComp, sizes.VramUncomp);
        }
        byte[]? dds = LibraryReader.ReadSubTexture(file, sizes, offset, size);
        if (dds is null) return new { found = false };
        WriteOut(output, dds);
        return new { found = true, bytes = dds.Length };
    }

    /// <summary>Written whole before the reply is sent, so the caller never sees a partial file.</summary>
    private static void WriteOut(string output, byte[] bytes)
    {
        string tmp = output + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, output, overwrite: true);
    }

    // ── Sound ────────────────────────────────────────────────────────────────

    private static object BnkEmbedded(JsonObject req)
    {
        var lib = Lib();
        int index = Int(req, "index");
        byte[] bytes = File.ReadAllBytes(lib.FileOf(index));
        return new { wems = LibraryReader.ReadBnkEmbedded(bytes).Select(w => new object[] { w.Id, w.Offset, w.Size }).ToList() };
    }

    // ── UI archives (HUD) ────────────────────────────────────────────────────

    /// <summary>
    /// The M3MP UI archive holding a file named <c>anchor</c> (e.g.
    /// lcdscreen.xaml): its index and hashes, so the caller can tell whether
    /// Extra Cover has replaced it and pass the backed-up original as <c>base</c>.
    /// Independent of any mapping, so an index cached before UI archives were
    /// indexed still works.
    /// </summary>
    private static object M3mpFind(JsonObject req)
    {
        var lib = Lib();
        string anchor = Anchor(req);
        var hits = new List<int>();
        foreach (int i in M3mpIndexes(lib))
        {
            var names = M3mpArchive.TryReadNames(lib.FileOf(i));
            if (names is not null && names.Any(n => string.Equals(n, anchor, StringComparison.OrdinalIgnoreCase)
                                                 || n.EndsWith("/" + anchor, StringComparison.OrdinalIgnoreCase)))
                hits.Add(i);
        }
        if (hits.Count != 1) return new { found = false, matches = hits.Count };
        int index = hits[0];
        return new { found = true, index, folder = lib.Hashes[index].Folder, file = lib.Hashes[index].File };
    }

    /// <summary>
    /// Files from one UI archive (by blobset index) written under <c>out</c>, a
    /// directory: exact archive paths, or prefixes ending in '/'. Optional
    /// <c>base</c> reads Extra Cover's backed-up original instead of the game's
    /// copy — the HUD designer must always compile against the game's own XAML.
    /// </summary>
    private static object ReadM3mp(JsonObject req)
    {
        var lib = Lib();
        int index = Int(req, "index");
        if (!M3mpIndexes(lib).Contains(index)) throw new ArgumentException($"Entry {index} is not a UI archive.");
        string outDir = AbsPath(req, "out");
        string file = string.IsNullOrEmpty((string?)req["base"]) ? lib.FileOf(index) : AbsFile(req, "base");
        var wanted = (req["files"] as JsonArray)?.Select(n => (string?)n ?? "").Where(n => n.Length > 0).ToArray()
                     ?? throw new ArgumentException("\"files\" must be an array of archive paths.");

        var archive = M3mpArchive.Read(File.ReadAllBytes(file));
        string root = Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar);
        var written = new List<object[]>();
        for (int i = 0; i < archive.Count; i++)
        {
            string name = archive.Names[i];
            bool want = wanted.Any(w => w.EndsWith('/')
                ? name.StartsWith(w, StringComparison.OrdinalIgnoreCase)
                : string.Equals(name, w, StringComparison.OrdinalIgnoreCase));
            if (!want || !M3mpArchive.IsSafeName(name)) continue;
            string dest = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            byte[] bytes = archive.Slice(i);
            WriteOut(dest, bytes);
            written.Add(new object[] { name, bytes.Length });
        }
        return new { files = written };
    }

    private static string Anchor(JsonObject req)
    {
        string? a = (string?)req["anchor"];
        if (string.IsNullOrEmpty(a) || a.Contains('/') || !M3mpArchive.IsSafeName(a))
            throw new ArgumentException("\"anchor\" must name a file a UI archive holds, e.g. lcdscreen.xaml.");
        return a;
    }

    // Raw, vram-free entries that start with "M3MP". ~60k candidates qualify on
    // sizes alone (all the raw audio), so the magic check runs in parallel, once
    // per header read.
    private static int[] M3mpIndexes(Library lib)
    {
        if (lib.M3mp is { } known) return known;
        var found = new ConcurrentBag<int>();
        Parallel.For(0, lib.Count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
        {
            var s = lib.Sizes[i];
            if (s.MainComp != s.MainUncomp || s.VramComp != 0 || s.VramUncomp != 0 || s.MainComp < 16) return;
            Span<byte> magic = stackalloc byte[4];
            try
            {
                using var fs = new FileStream(lib.FileOf(i), FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Read(magic) != 4) return;
            }
            catch { return; }
            if (M3mpArchive.HasMagic(magic)) found.Add(i);
        });
        return lib.M3mp = found.OrderBy(i => i).ToArray();
    }

    // ── Encoding ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Raw RGBA (width × height × 4 bytes, no header) → a BC1 or BC7 DDS with
    /// mips. Both paths must be absolute; the output is written atomically.
    /// </summary>
    private static object Encode(JsonObject req)
    {
        string input = AbsFile(req, "in");
        string output = AbsPath(req, "out");
        int width = Int(req, "width"), height = Int(req, "height");
        string format = ((string?)req["format"] ?? "").ToLowerInvariant();
        if (format is not ("bc1" or "bc7")) throw new ArgumentException($"Unknown format '{format}'. Expected bc1 or bc7.");
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
            throw new ArgumentException($"Implausible size {width}×{height}.");

        byte[] rgba = File.ReadAllBytes(input);
        if (rgba.LongLength != (long)width * height * 4)
            throw new InvalidDataException($"Expected {(long)width * height * 4} RGBA bytes, got {rgba.LongLength}.");

        byte[] dds = format == "bc7" ? Bc7Encoder.EncodeDds(rgba, width, height) : Bc1Encoder.EncodeDds(rgba, width, height);
        string tmp = output + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tmp, dds);
        File.Move(tmp, output, overwrite: true);
        return new { bytes = dds.Length };
    }

    // ── Argument helpers ─────────────────────────────────────────────────────

    private static string AbsPath(JsonObject req, string name)
    {
        string? v = (string?)req[name];
        if (string.IsNullOrWhiteSpace(v)) throw new ArgumentException($"Missing \"{name}\".");
        if (!Path.IsPathFullyQualified(v)) throw new ArgumentException($"\"{name}\" must be an absolute path.");
        return Path.GetFullPath(v);
    }

    private static string AbsFile(JsonObject req, string name)
    {
        string p = AbsPath(req, name);
        if (!File.Exists(p)) throw new FileNotFoundException($"\"{name}\" not found: {p}");
        return p;
    }

    private static int Int(JsonObject req, string name) =>
        req[name] is JsonValue v && v.TryGetValue(out int n) ? n : throw new ArgumentException($"\"{name}\" must be an integer.");

    private static long Long(JsonObject req, string name) =>
        req[name] is JsonValue v && v.TryGetValue(out long n) && n >= 0 ? n : throw new ArgumentException($"\"{name}\" must be a non-negative integer.");

    private static int[] Ints(JsonObject req, string name) =>
        (req[name] as JsonArray)?.Select(n => n is JsonValue v && v.TryGetValue(out int i) ? i : -1).ToArray()
        ?? throw new ArgumentException($"\"{name}\" must be an array of integers.");
}
