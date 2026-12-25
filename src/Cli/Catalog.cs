// Crease • GPL-3.0-or-later
using System.Text.Json;
using System.Security.Cryptography;
namespace C26Customizer.Cli;

internal static partial class Program
{
    const string Help = """
    Crease  |  Close Cricket 26 and pause updates first
    Crease [--game "/path/to/Cricket 26"] COMMAND
      detect | list | restore | gui
      browse [page] | files MOD_ID | get MOD_ID [FILE_ID]
      inspect ZIP | install ZIP | apply ZIP
      check PACK_ID | enable PACK_ID | disable PACK_ID | uninstall PACK_ID
    get and install store a disabled copy. apply installs and enables.
    """;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10), MaxResponseContentBufferSize = 8 << 20 };
    const string Api = "https://gamebanana.com/apiv11/Mod/";
    record Listing(int Id, string Name) { public override string ToString() => $"{Id}   {Name}"; }
    record Download(int Id, string Name, long Bytes, string Digest) { public override string ToString() => $"{Id}   {Name}   ({Bytes / 1048576.0:F1} MiB)"; }
    static async Task<List<Listing>> Browse(int page)
    {
        using var doc = JsonDocument.Parse(await Http.GetByteArrayAsync(Api + "Index?_aFilters%5BGeneric_Category%5D=49896&_nPerpage=50&_nPage=" + page));
        return doc.RootElement.GetProperty("_aRecords").EnumerateArray().Where(x => x.GetProperty("_bHasFiles").GetBoolean())
            .Select(x => new Listing(x.GetProperty("_idRow").GetInt32(), x.GetProperty("_sName").GetString()!)).ToList();
    }
    static async Task<List<Download>> Files(int mod)
    {
        using var doc = JsonDocument.Parse(await Http.GetByteArrayAsync(Api + mod + "/ProfilePage"));
        var j = doc.RootElement;
        if (j.GetProperty("_aGame").GetProperty("_idRow").GetInt32() != 25674 ||
           j.GetProperty("_aCategory").GetProperty("_idRow").GetInt32() != 49896)
            throw new IOException("Outside Cricket 26 Extra Cover Mods.");
        var files = new List<Download>();
        foreach (var f in j.GetProperty("_aFiles").EnumerateArray())
        {
            if (f.GetProperty("_bIsArchived").GetBoolean() || !f.TryGetProperty("_sAvResult", out var result) || result.GetString() != "clean") continue;
            string name = f.GetProperty("_sFile").GetString()!;
            if (Path.GetExtension(name).ToLowerInvariant() is ".zip" or ".c26pack")
                files.Add(new(f.GetProperty("_idRow").GetInt32(), name, f.GetProperty("_nFilesize").GetInt64(), f.GetProperty("_sMd5Checksum").GetString()!));
        }
        if (files.Count == 0) throw new IOException("No current ZIP or .c26pack marked clean by GameBanana.");
        return files;
    }
    static async Task<string> Fetch(Game game, Download d)
    {
        if (d.Bytes <= 0 || d.Bytes > 2L << 30) throw new IOException("Invalid download size.");
        string tmp = Path.Combine(game.Store, Guid.NewGuid().ToString("N") + ".download");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            var token = timeout.Token;
            using var stream = await Http.GetStreamAsync("https://gamebanana.com/dl/" + d.Id, token);
            using (var file = File.Create(tmp))
            {
                byte[] buf = new byte[131072];
                int n;
                while ((n = await stream.ReadAsync(buf, token)) > 0)
                {
                    if (file.Position + n > d.Bytes) throw new IOException("Unexpected download length");
                    await file.WriteAsync(buf.AsMemory(0, n), token);
                    Status = $"Downloading {file.Position * 100 / d.Bytes}%";
                }
                file.Position = 0;
                if (file.Length != d.Bytes || !Convert.ToHexString(await MD5.HashDataAsync(file, token)).Equals(d.Digest, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("GameBanana checksum mismatch.");
            }
            return await game.Run("install", tmp);
        }
        finally { File.Delete(tmp); }
    }
    static volatile string Status = "";
    static async Task<int> Main(string[] args)
    {
        try
        {
            Http.DefaultRequestHeaders.UserAgent.ParseAdd("Crease/0.1 (Linux; Cricket26)");
            string? game = null;
            if (args.Length >= 2 && args[0] == "--game") { game = args[1]; args = args[2..]; }
            string cmd = args.FirstOrDefault() ?? "gui", arg = args.ElementAtOrDefault(1) ?? "";
            if (cmd == "gui") return Gui(game);
            if (cmd is "-h" or "--help" or "help") Console.WriteLine(Help);
            else if (cmd == "detect") Console.WriteLine(string.Join("\n", Detect().Distinct()));
            else if (cmd == "browse") foreach (var item in await Browse(arg == "" ? 1 : int.Parse(arg))) Console.WriteLine(item);
            else if (cmd == "files") foreach (var file in await Files(int.Parse(arg))) Console.WriteLine(file);
            else if (cmd == "inspect")
            {
                var dir = Directory.CreateTempSubdirectory();
                try { var root = Unpack(arg, dir.FullName); Console.WriteLine($"{Validate(root)} • {ReadManifest(root).Files.Count} assets"); }
                finally { dir.Delete(true); }
            }
            else
            {
                game ??= Detect().Distinct().SingleOrDefault() ?? throw new IOException("No installation detected. Use --game PATH.");
                using var g = new Game(game);
                if (cmd == "get")
                {
                    var files = await Files(int.Parse(arg));
                    var file = args.Length > 2 ? files.Single(f => f.Id == int.Parse(args[2])) : files.Count == 1 ? files[0] : throw new IOException("Choose a file ID with files " + arg);
                    Console.WriteLine(await Fetch(g, file));
                }
                else Console.WriteLine(await g.Run(cmd, arg));
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message + " " + e.InnerException?.Message); return 1; }
    }
}
