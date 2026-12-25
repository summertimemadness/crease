// Modified for Crease Linux, 2026-12-25. See README.md. GPL-3.0-or-later.
using System.Text;
using ZstdSharp;

namespace C26Customizer.BlobsetEngine;

public record TextureInfo(int Index, string Name, uint Width, uint Height, string DdsFile);

/// <summary>
/// Extracts DDS textures stored as "mini-TXPK" files in a V4 blobset.
///
/// Mini-TXPK layout (PC): [width u32][height u32][imageType u32]
/// [pathOffset u32 = 20][ddsDataSize u32][null-terminated asset path],
/// detected by the string "conv" at offset 20 (paths start with
/// "convant2-temp-intermediate/"). The DDS payload follows the header,
/// either raw or as ZSTD chunks ([u32 totalSize][frame], repeating —
/// a frame without the ZSTD magic is stored raw). When the main part is
/// compressed too, the header itself is the first such chunk.
///
/// Multi-texture TXPK containers are counted but skipped for now.
/// </summary>
public static class TextureExtractor
{
    internal const uint ZstdMagic = 0xFD2FB528;
    internal const int  MagicConv = 0x766E6F63; // "conv"
    internal const int  MagicTxpk = 1415073867; // "TXPK"

    /// <summary>
    /// Cheap probe used by the file-mapping scanner: reads just enough of a
    /// game file to tell whether it's a single-texture mini-TXPK, and if so
    /// returns its sanitized asset name (e.g. "boundary_ind_ipl_edengardens_01_col.pc").
    /// Returns null for anything else (TXPK containers, non-textures).
    /// </summary>
    internal static string? TryReadName(string filePath, bool mainIsCompressed)
    {
        string? assetPath = TryReadAssetPath(filePath, mainIsCompressed);
        return assetPath is null ? null : SafeName(assetPath);
    }

    /// <summary>Header-only read of a mini-TXPK's embedded asset path (null if not a texture).</summary>
    /// <remarks>
    /// <paramref name="mainIsCompressed"/> comes from the blobset header, but the
    /// header and the payload on disk CAN disagree, and did in practice: applying
    /// a texture pack writes an uncompressed mini-TXPK and patches the header to
    /// match, then a Steam game update restores <c>data-0.blobset.pc</c> (so the
    /// header says ZSTD again) WITHOUT restoring the loose chunk files the pack
    /// overwrote. Reading with only the declared interpretation returns null for
    /// those, the scanner drops them from the mapping without a word, and the
    /// user's first hint is "No mapping entry for ..." at apply time — long after
    /// the scan that caused it. So try what the header claims, then the other way.
    /// </remarks>
    internal static string? TryReadAssetPath(string filePath, bool mainIsCompressed)
        => ReadAssetPathAs(filePath, mainIsCompressed)
           ?? ReadAssetPathAs(filePath, !mainIsCompressed);

    private static string? ReadAssetPathAs(string filePath, bool mainIsCompressed)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] header;

            if (mainIsCompressed)
            {
                // First [u32 totalSize][frame] chunk holds the header
                byte[] lenBuf = new byte[4];
                if (fs.Read(lenBuf, 0, 4) < 4) return null;
                int total = BitConverter.ToInt32(lenBuf, 0);
                if (total < 8 || total - 4 > 1 << 20 || total > fs.Length) return null;
                byte[] chunk = new byte[total - 4];
                if (fs.Read(chunk, 0, chunk.Length) < chunk.Length) return null;
                header = MaybeDecompress(chunk);
            }
            else
            {
                header = new byte[Math.Min(fs.Length, 4096)];
                if (fs.Read(header, 0, header.Length) < 24) return null;
            }

            if (header.Length < 24 || BitConverter.ToInt32(header, 20) != MagicConv) return null;
            int pathEnd = Array.IndexOf(header, (byte)0, 20);
            if (pathEnd < 0) return null;

            return Encoding.ASCII.GetString(header, 20, pathEnd - 20);
        }
        catch
        {
            return null;
        }
    }

    /// <param name="namesOnly">Scan headers and build the catalog without writing DDS payloads.</param>
    /// <param name="onlyNameContains">When set, only textures whose asset path contains this string are written.</param>
    public static async Task<(int Textures, int SkippedTxpk, List<TextureInfo> Catalog)> ExtractAsync(
        string blobsetPath,
        string outDir,
        int limit = 0,
        bool namesOnly = false,
        string? onlyNameContains = null,
        IProgress<(int Percent, string File)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string gameDir = Path.GetFullPath(Path.GetDirectoryName(blobsetPath)!);
        var (_, hashes, sizes) = BlobsetEngineV4.ReadBlobsetHeader(blobsetPath);
        int filesCount = BlobsetEngineV4.StockShape(blobsetPath).FilesCount;

        return await Task.Run(() =>
        {
            Directory.CreateDirectory(outDir);
            var catalog = new List<TextureInfo>();
            int skippedTxpk = 0;

            for (int i = 0; i < filesCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (limit > 0 && catalog.Count >= limit) break;

                var (mainComp, mainUncomp, vramComp, vramUncomp) = sizes[i];

                // Textures carry vram data; audio and flat data files don't.
                if (vramUncomp == 0) continue;

                string filePath = Path.Combine(gameDir, hashes[i].Folder, hashes[i].File);
                if (!File.Exists(filePath)) continue;

                try
                {
                    // Cheap header-only probe first when filtering — avoids
                    // reading multi-MB payloads for textures we'll skip.
                    if (onlyNameContains is not null)
                    {
                        string? probePath = TryReadAssetPath(filePath, sizes[i].MainComp != sizes[i].MainUncomp);
                        if (probePath is null ||
                            !probePath.Contains(onlyNameContains, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }

                    byte[] raw = File.ReadAllBytes(filePath);
                    if (raw.Length < 24) continue;

                    byte[] header;
                    int    ddsStart;          // offset of DDS payload in `raw` (plain layouts)
                    bool   mainIsCompressed = mainComp != mainUncomp;

                    if (mainIsCompressed)
                    {
                        // First chunk = compressed mini-TXPK header
                        (header, ddsStart) = ReadFirstChunk(raw);
                    }
                    else
                    {
                        header   = raw;
                        ddsStart = -1; // computed after parsing the path below
                    }

                    if (header.Length < 24 || BitConverter.ToInt32(header, 20) != MagicConv)
                    {
                        if (!mainIsCompressed && BitConverter.ToInt32(header, 0) == MagicTxpk) skippedTxpk++;
                        else if (mainIsCompressed && BitConverter.ToInt32(header, 0) == MagicTxpk) skippedTxpk++;
                        continue;
                    }

                    uint width  = BitConverter.ToUInt32(header, 0);
                    uint height = BitConverter.ToUInt32(header, 4);

                    // Null-terminated asset path starting at offset 20
                    int pathEnd = Array.IndexOf(header, (byte)0, 20);
                    if (pathEnd < 0) continue;
                    string assetPath = Encoding.ASCII.GetString(header, 20, pathEnd - 20);
                    if (!mainIsCompressed) ddsStart = pathEnd + 1;

                    if (onlyNameContains is not null &&
                        !assetPath.Contains(onlyNameContains, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string name    = SafeName(assetPath);
                    string ddsFile = $"{i}_{name}.dds";

                    if (!namesOnly)
                    {
                        using var writer = new FileStream(Path.Combine(outDir, ddsFile), FileMode.Create, FileAccess.Write);
                        bool vramIsCompressed = vramComp != vramUncomp;
                        if (!mainIsCompressed && !vramIsCompressed)
                            writer.Write(raw, ddsStart, raw.Length - ddsStart);
                        else
                            DecompressChunks(raw, ddsStart, writer);
                    }

                    catalog.Add(new TextureInfo(i, assetPath, width, height, ddsFile));

                    if ((catalog.Count & 0x3F) == 0)
                        progress?.Report((i * 100 / filesCount, ddsFile));
                }
                catch { /* unreadable/corrupt entry — skip */ }
            }

            progress?.Report((100, $"Extracted {catalog.Count} textures"));
            return (catalog.Count, skippedTxpk, catalog);
        }, cancellationToken);
    }

    /// <summary>Writes the catalog CSV next to the extracted DDS files.</summary>
    public static void WriteCatalogCsv(string outDir, List<TextureInfo> catalog)
    {
        var sb = new StringBuilder("index,width,height,dds_file,asset_path\n");
        foreach (var t in catalog)
            sb.Append($"{t.Index},{t.Width},{t.Height},{t.DdsFile},\"{t.Name}\"\n");
        File.WriteAllText(Path.Combine(outDir, "textures.csv"), sb.ToString());
    }

    // ── Chunked-ZSTD helpers ────────────────────────────────────────────

    // Reads the first [u32 totalSize][payload] chunk, decompressing if it has
    // the ZSTD magic. Returns the payload and the offset of the next chunk.
    private static (byte[] Payload, int NextOffset) ReadFirstChunk(byte[] raw)
    {
        int total = BitConverter.ToInt32(raw, 0);
        if (total < 8 || total > raw.Length)
            throw new InvalidDataException("Bad chunk size");
        byte[] chunk = raw.AsSpan(4, total - 4).ToArray();
        return (MaybeDecompress(chunk), total);
    }

    // Decompresses consecutive chunks from `offset` to the end into `writer`.
    private static void DecompressChunks(byte[] raw, int offset, Stream writer)
    {
        while (offset + 4 <= raw.Length)
        {
            int total = BitConverter.ToInt32(raw, offset);
            if (total < 8 || offset + total > raw.Length) break; // trailing garbage — stop
            byte[] chunk = MaybeDecompress(raw.AsSpan(offset + 4, total - 4).ToArray());
            writer.Write(chunk, 0, chunk.Length);
            offset += total;
        }
    }

    internal static byte[] MaybeDecompress(byte[] chunk)
    {
        if (chunk.Length >= 4 && BitConverter.ToUInt32(chunk, 0) == ZstdMagic)
        {
            using var decompressor = new Decompressor();
            return decompressor.Unwrap(chunk).ToArray();
        }
        return chunk;
    }

    internal static string SafeName(string assetPath)
    {
        string name = Path.GetFileNameWithoutExtension(assetPath.Replace('\\', '/'));
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        string safe = sb.ToString();
        return safe.Length > 100 ? safe[..100] : safe;
    }
}
