// Crease, GPL-3.0-or-later. Linux manager for the GPL engine.
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using C26Customizer.BlobsetEngine;
using static C26Customizer.BlobsetEngine.BlobsetEngineV4;
using static System.IO.Path;

namespace C26Customizer.Cli;

internal static partial class Program
{
    const string Header = "data-0.blobset.pc";
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string? Vdf(string text, string key) =>
        Regex.Match(text, "\"" + key + "\"\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase).Groups[1].Value;
    static IEnumerable<string> Detect()
    {
        var roots = new HashSet<string>{Home+"/.steam/steam", Home+"/.local/share/Steam",
            Home+"/.steam/root", Home+"/.var/app/com.valvesoftware.Steam/.local/share/Steam"};
        foreach (var root in roots.ToArray())
            foreach (var sub in new[] { "steamapps", "config" })
            {
                string file = Combine(root, sub, "libraryfolders.vdf");
                if (!File.Exists(file)) continue;
                foreach (Match m in Regex.Matches(File.ReadAllText(file), @"""(?:path|\d+)""\s*""(/[^""]+)""", RegexOptions.IgnoreCase))
                    roots.Add(m.Groups[1].Value);
            }
        foreach (var media in new[] { "/run/media", "/run/media/" + Environment.UserName, "/media/" + Environment.UserName })
            if (Directory.Exists(media))
                foreach (var card in Directory.GetDirectories(media, "*", new EnumerationOptions { IgnoreInaccessible = true }))
                { roots.Add(card); roots.Add(Combine(card, "SteamLibrary")); }
        foreach (string root in roots)
        {
            var apps = Combine(root, "steamapps");
            string acf = Combine(apps, "appmanifest_3468650.acf");
            if (!File.Exists(acf)) continue;
            string? dir = Vdf(File.ReadAllText(acf), "installdir");
            if (string.IsNullOrEmpty(dir) || dir.Contains('/') || dir is "." or "..") continue;
            var game = Combine(apps, "common", dir);
            if (File.Exists(Combine(game, "data", Header))) yield return Canon(game);
        }
    }
    [System.Runtime.InteropServices.DllImport("libc")] static extern IntPtr realpath(string name, IntPtr buffer);
    static string Canon(string dir)
    {
        var p = realpath(dir, IntPtr.Zero);
        if (p == IntPtr.Zero) throw new IOException("Cannot open " + dir);
        try { return System.Runtime.InteropServices.Marshal.PtrToStringUTF8(p)!; }
        finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p); }
    }

    static string SafeId(string id) => Regex.IsMatch(id, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,79}\z")
        ? id : throw new InvalidDataException("Invalid pack ID");
    static string Validate(string root)
    {
        var manifest = ReadManifest(root);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Combine(root, "manifest.json")));
        var j = doc.RootElement;
        if (manifest.Files.Count == 0 || j.TryGetProperty("feature", out _) || File.Exists(Combine(root, "feature.dat")))
            throw new InvalidDataException("Unsupported pack. Choose a DDS texture or Wwise audio mod. Features and HUD designs need the Windows app.");
        foreach (var f in manifest.Files)
        {
            var src = ResolvePackSource(root, f.Src);
            var dest = f.Dest ?? "";
            if (dest.Contains("..") || dest.Any(char.IsControl) || dest.Contains('\\') || f.MainSize != null)
                throw new InvalidDataException("Invalid destination");
            var ext = GetExtension(src).ToLowerInvariant();
            bool bank = Regex.IsMatch(dest, @"\Asound/bnk/\d+\.bnk\z");
            bool wem = Regex.IsMatch(dest, @"\Asound/wem/\d+\.wem\z");
            bool texture = dest.StartsWith("textures/", StringComparison.OrdinalIgnoreCase) || TryParseKpxtDest(dest, out _, out _);
            bool valid = ext switch
            {
                ".dds" => texture && f.WemId == null,
                ".bnk" => bank && f.WemId == null,
                ".wem" => (bank && f.WemId is >= 0 and <= uint.MaxValue) ||
                    (f.WemId == null && (wem || TryParseSoundEventDest(dest, out _, out _))),
                _ => false
            };
            if (!valid) throw new InvalidDataException("Unsupported target: " + dest);
            using var file = File.OpenRead(src);
            byte[] magic = new byte[4]; file.ReadExactly(magic);
            if (System.Text.Encoding.ASCII.GetString(magic) != (ext == ".dds" ? "DDS " : ext == ".bnk" ? "BKHD" : "RIFF"))
                throw new InvalidDataException("Bad asset signature: " + f.Src);
        }
        return SafeId(j.GetProperty("id").GetString()!);
    }

    static string Unpack(string archive, string root)
    {
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 12000) throw new InvalidDataException("Too many files");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long left = 4L << 30;
        foreach (var e in zip.Entries)
        {
            var path = e.FullName.TrimEnd('/');
            if (path.Length > 300 || path.Split('/').Any(x => x is "" or "." or "..") ||
               path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl) || !seen.Add(path)
               || ((e.ExternalAttributes >> 16) & 0xf000) == 0xa000 || (left -= e.Length) < 0)
                throw new InvalidDataException("Unsafe, duplicate or oversized archive entry");
            if (e.Name == "") continue;
            if (!new[] { ".dds", ".bnk", ".wem", ".json", ".jpg", ".jpeg", ".png", ".webp", ".txt", ".md" }.Contains(GetExtension(path).ToLowerInvariant()))
                throw new InvalidDataException("Unsupported file " + e.Name + ". Choose a texture or audio pack.");
            var target = Combine(root, path);
            Directory.CreateDirectory(GetDirectoryName(target)!);
            using var input = e.Open();
            using var output = new FileStream(target, FileMode.CreateNew);
            byte[] buf = new byte[81920]; long remaining = e.Length;
            while (remaining > 0)
            {
                int n = input.Read(buf, 0, (int)Math.Min(remaining, buf.Length));
                if (n == 0) throw new EndOfStreamException();
                output.Write(buf, 0, n); remaining -= n;
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("Archive length mismatch");
        }
        var manifests = Directory.GetFiles(root, "manifest.json", SearchOption.AllDirectories);
        if (manifests.Length != 1) throw new InvalidDataException("Expected exactly one manifest.json.");
        return GetDirectoryName(manifests[0])!;
    }
    static string Hash(string path) { using var f = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(f)); }
    record Ledger(Dictionary<string, List<AppliedEntry>> Active, Dictionary<string, string> Checks);
    sealed class Game : IDisposable
    {
        public readonly string Root, Data, Blob, Store, Packs, Backup, Map, State;
        readonly FileStream gate;
        Ledger ledger = new(new(), new());
        public bool On(string id) => ledger.Active.ContainsKey(id);
        public IEnumerable<string> Installed() => Directory.GetDirectories(Packs).Select(x => GetFileName(x)).Union(ledger.Active.Keys).Order();
        static string Rel(AppliedEntry e) => Combine(e.FolderHash, e.FileHash);
        static void CheckIdle()
        {
            foreach (var proc in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(GetFileName(proc), out _)) continue;
                try
                {
                    string name = File.ReadAllText(Combine(proc, "comm")).Trim().Replace(" ", "");
                    if (name.StartsWith("cricket26", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Close Cricket 26 before managing mods.");
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        // Recovery uses paths from local state. Constrain every journal step
        // to a stock hash slot before the upstream engine can move files.
        void CheckJournal(ApplyJournal journal)
        {
            if (journal.Kind != "switch" || journal.HeaderStaged != null || journal.HeaderPrev != null ||
                journal.State != ApplyJournal.Committed && journal.State != ApplyJournal.InProgress)
                throw new IOException("Unknown recovery journal.");
            foreach (var s in journal.Steps)
            {
                var live = Combine(Data, s.FolderHash, s.FileHash);
                if (!Regex.IsMatch(s.FolderHash, @"\A[a-f0-9]{2}\z") ||
                   !Regex.IsMatch(s.FileHash, @"\A[a-f0-9]{14}\z") ||
                   s.Kind is not ("restore" or "apply") || s.GameFile != live ||
                   s.BackupFile != Combine(Backup, s.FolderHash, s.FileHash) ||
                   s.Staged != live + ".ec-stage" || s.Prev != live + ".ec-prev" ||
                   Canon(GetDirectoryName(live)!) != GetDirectoryName(live))
                    throw new IOException("Unsafe recovery path.");
            }
        }
        public Game(string game)
        {
            Root = Canon(game); Data = Combine(Root, "data"); Blob = Combine(Data, Header);
            if (!File.Exists(Blob) || Canon(Blob) != Blob) throw new IOException("Select the Cricket 26 folder containing data/" + Header);
            Store = Combine(Root, ".crease"); Packs = Combine(Store, "packs"); Backup = Combine(Store, "backup");
            Map = Combine(Store, "index"); State = Combine(Store, "ledger.json");
            foreach (var path in new[] { Store, Packs, Backup })
            {
                Directory.CreateDirectory(path);
                if (Canon(path) != path) throw new IOException("Linked state directory refused");
            }
            gate = new FileStream(Combine(Store, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                if (!File.Exists(State) && File.Exists(Combine(Backup, Header)) && !File.Exists(ApplyJournal.PathFor(Backup))) throw new IOException("Missing ledger. Preserve .crease and verify the game in Steam.");
                if (File.Exists(State)) ledger = JsonSerializer.Deserialize<Ledger>(File.ReadAllBytes(State))!;
                if (ApplyJournal.TryRead(Backup) is { } pending)
                {
                    if (pending.Blobset != Blob || pending.HashTable != HashTableIdentity(Blob))
                        throw new IOException("Pending recovery belongs to another path or build. Restore the original mount and build first.");
                    CheckIdle(); CheckJournal(pending);
                    var journal = RecoverInterruptedApply(Blob, Backup)!;
                    if (journal.State == ApplyJournal.Committed) Adopt(SwitchOutcomeOf(journal));
                }
            }
            catch { gate.Dispose(); throw; }
        }
        public void Dispose() => gate.Dispose();
        public string Install(string archive)
        {
            string tmp = Directory.CreateDirectory(Combine(Store, Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var root = Unpack(archive, tmp);
                string id = Validate(root);
                if (On(id) || Directory.Exists(Combine(Packs, id))) throw new IOException(id + " is installed already. Uninstall it before replacing it.");
                Directory.Move(root, Combine(Packs, id)); return id;
            }
            finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); }
        }
        IEnumerable<string> Protected()
        {
            if (ledger.Active.Count == 0) yield break;
            yield return Blob;
            foreach (var e in ledger.Active.Values.SelectMany(x => x))
            {
                yield return Combine(Data, Rel(e)); yield return Combine(Backup, Rel(e));
            }
        }
        void Adopt(SwitchOutcome outcome)
        {
            foreach (var id in outcome.Removed) ledger.Active.Remove(id);
            foreach (var pair in outcome.Applied) ledger.Active[pair.Key] = pair.Value;
            ledger.Checks.Clear();
            foreach (var path in Protected()) ledger.Checks[GetRelativePath(Root, path)] = Hash(path);
            using (var file = File.Create(State + ".tmp")) { JsonSerializer.Serialize(file, ledger); file.Flush(true); }
            File.Move(State + ".tmp", State, true);
            ApplyJournal.Delete(Backup);
            if (ledger.Active.Count == 0) File.Delete(Combine(Backup, Header));
        }
        public async Task Change(string? enable, string[] remove, bool check = false)
        {
            CheckIdle();
            foreach (var path in Protected())
                if (!File.Exists(path) || Canon(path) != path || Hash(path) != ledger.Checks[GetRelativePath(Root, path)])
                    throw new IOException("Game or backup changed outside Crease. Stopped to protect your files: " + path);
            var leave = remove.Select(id => new SwitchRemoval(id, ledger.Active[id])).ToList();
            var keep = ledger.Active.Where(p => !remove.Contains(p.Key)).SelectMany(p => p.Value).Select(Rel).ToHashSet();
            var enter = new List<SwitchApply>(); var temp = new List<string>();
            try
            {
                if (enable != null)
                {
                    var dir = Combine(Packs, SafeId(enable));
                    if (Validate(dir) != enable || On(enable)) throw new IOException("Already enabled or invalid pack.");
                    var key = HashTableIdentity(Blob) + "-" + (ledger.Active.Count == 0 ? Hash(Blob) : "");
                    if (!File.Exists(Map) || !File.Exists(Map + ".key") || !(ledger.Active.Count == 0 ? File.ReadAllText(Map + ".key") == key : File.ReadAllText(Map + ".key").StartsWith(key)))
                    {
                        if (ledger.Active.Count > 0) throw new IOException("Restore all mods before re-indexing.");
                        Console.WriteLine("Indexing Cricket 26. This can take several minutes.");
                        var scan = await WriteFileMappingAsync(Blob, Map + ".tmp", ScanProgressReporter());
                        if (scan.MismatchedCount > 0 || scan.MissingCount > 0) throw new IOException("Game files missing or inconsistent. Verify in Steam first.");
                        File.Move(Map + ".tmp", Map, true); File.WriteAllText(Map + ".key", key);
                    }
                    var prepared = PreparePreset(dir, Blob, Map, Backup, new MappingIndex(Map), true, temp);
                    enter.Add(new SwitchApply(enable, prepared.Mods));
                }
                if (enter.Count + leave.Count == 0) return;
                string? mapping = enable == null ? null : Map;
                var issues = CheckSwitch(Blob, mapping, Backup, leave, enter, keep);
                if (issues.Count > 0) throw new IOException(issues[0].Message);
                if (!check) { CheckIdle(); Status = "Applying changes and verifying backups…"; Adopt(await SwitchAsync(Blob, mapping, Backup, leave, enter, keep)); }
            }
            finally { foreach (var f in temp) File.Delete(f); }
        }
        public async Task<string> Run(string cmd, string arg)
        {
            if (cmd == "install" || cmd == "apply")
            {
                var id = Install(arg);
                if (cmd == "install") return "Installed (disabled) " + id;
                Console.WriteLine("Installed " + id);
                arg = id; cmd = "enable";
            }
            if (cmd == "restore") { await Change(null, ledger.Active.Keys.ToArray()); return "Restored all managed changes."; }
            if (cmd == "list") return string.Join("\n", Installed().Select(id => (On(id) ? "ON   " : "OFF  ") + id));
            SafeId(arg);
            if (!Installed().Contains(arg)) throw new IOException("Unknown pack " + arg);
            switch (cmd)
            {
                case "check": case "enable": await Change(arg, [], cmd == "check"); break;
                case "disable":
                case "uninstall":
                    if (On(arg)) await Change(null, [arg]);
                    if (cmd == "uninstall" && Directory.Exists(Combine(Packs, arg))) Directory.Delete(Combine(Packs, arg), true);
                    break;
                default: throw new ArgumentException(Help);
            }
            return cmd + " OK • " + arg;
        }
    }
}
