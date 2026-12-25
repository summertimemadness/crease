using System.Text.Json;
using System.Text.Json.Serialization;

namespace C26Customizer.BlobsetEngine;

/// <summary>
/// The recovery record for one apply, written to the backup folder BEFORE the
/// first byte of game data changes.
/// </summary>
/// <remarks>
/// An apply touches several game files and the blobset header one entry at a
/// time. Without this, a failure after the first entry (a later destination the
/// index does not have, a full disk, the process being killed) left game data
/// modified with no ledger entry anywhere, so nothing in the app could take it
/// back out. The journal names every file the apply will create, rename or
/// patch, and every step is undone by looking at which of those files exist —
/// so rollback is idempotent and can be re-run after a crash mid-rollback.
///
/// Two states:
///   in-progress — any process that finds this rolls it back before doing
///                 anything else to the game.
///   committed   — every entry landed. The journal then holds the entries the
///                 app must record in its ledger, and the app deletes it once
///                 that ledger write has happened. A crash between the engine
///                 finishing and the app saving its ledger is therefore
///                 recoverable too: the app adopts the committed entries.
/// </remarks>
public sealed class ApplyJournal
{
    public const string FileName = "apply-journal.json";
    public const string InProgress = "in-progress";
    public const string Committed  = "committed";

    public int Version { get; set; } = 1;
    public string State { get; set; } = InProgress;
    public string Blobset { get; set; } = "";
    /// <summary>Caller-supplied label (the preset folder) so a committed journal can be adopted.</summary>
    public string? Tag { get; set; }
    /// <summary>Identity of the blobset's hash table when the journal was written.</summary>
    public string HashTable { get; set; } = "";
    public bool CreatedBlobsetBackup { get; set; }
    public List<JournalStep> Steps { get; set; } = new();

    /// <summary>
    /// "switch" for a <see cref="BlobsetEngineV4.SwitchAsync"/> transaction
    /// (version 2); null for a single apply. A committed switch is adopted as a
    /// whole: the <see cref="Removed"/> records leave the ledger, and each
    /// step's tag gains its entries.
    /// </summary>
    public string? Kind { get; set; }
    /// <summary>Tags of the ledger records a switch takes out of the game.</summary>
    public List<string>? Removed { get; set; }
    /// <summary>
    /// Hash paths whose backup a committed switch deletes. Kept in the journal so
    /// recovery can finish that cleanup if the process died right after commit:
    /// a backup left behind for a slot that is stock again turns stale at the
    /// next game update, and the next apply would trust it as the original.
    /// </summary>
    public List<string>? DropBackups { get; set; }
    /// <summary>
    /// Set by a switch that adds or removes entries: the header is replaced whole,
    /// so the new one is written to <see cref="HeaderStaged"/> and the old one kept
    /// in <see cref="HeaderPrev"/> until commit.
    /// </summary>
    public string? HeaderStaged { get; set; }
    public string? HeaderPrev { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static string PathFor(string backupPath) => Path.Combine(backupPath, FileName);

    public static ApplyJournal? TryRead(string backupPath)
    {
        string path = PathFor(backupPath);
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<ApplyJournal>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("The apply recovery journal is empty.");
    }

    /// <summary>Writes the journal durably: temp file, flushed to disk, then renamed over.</summary>
    public void Write(string backupPath)
    {
        Directory.CreateDirectory(backupPath);
        string path = PathFor(backupPath);
        string tmp  = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, this, Json);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static void Delete(string backupPath)
    {
        try { File.Delete(PathFor(backupPath)); } catch { /* best-effort */ }
        try { File.Delete(PathFor(backupPath) + ".tmp"); } catch { /* best-effort */ }
    }
}

public sealed class JournalStep
{
    public int HeaderIndex { get; set; }
    /// <summary>
    /// Switch steps only: "apply", "replace" (a slot leaving one pack and
    /// entering another), "restore" (the backup goes back in place) or
    /// "restore-header" (no backup, header bytes only). Null = a single apply.
    /// </summary>
    public string? Kind { get; set; }
    /// <summary>Switch steps only: the ledger record the step belongs to.</summary>
    public string? Tag { get; set; }
    public string DestKey { get; set; } = "";
    public string FolderHash { get; set; } = "";
    public string FileHash { get; set; } = "";
    /// <summary>
    /// The slot's header bytes before this transaction, which rollback writes
    /// back. For a single apply that is also the stock value it records.
    /// </summary>
    public HeaderSizes Original { get; set; } = new(0, 0, 0, 0);
    /// <summary>
    /// Switch steps only: the slot's STOCK header bytes, recorded in the ledger
    /// for an apply or replace. A replace takes them from the record being
    /// removed, never from the header as it stands (that holds the other pack's).
    /// </summary>
    public HeaderSizes? Stock { get; set; }
    /// <summary>Switch steps only: the header bytes the step writes.</summary>
    public HeaderSizes? Target { get; set; }
    public string GameFile { get; set; } = "";
    public bool GameExisted { get; set; }
    public string BackupFile { get; set; } = "";
    /// <summary>True when this apply creates the backup (none existed beforehand).</summary>
    public bool CreatesBackup { get; set; }
    /// <summary>Replacement staged beside the game file, on the same volume, so installing it is a rename.</summary>
    public string Staged { get; set; } = "";
    /// <summary>Where the pre-apply game file is parked until commit, so rollback can put it back exactly.</summary>
    public string Prev { get; set; } = "";
}
