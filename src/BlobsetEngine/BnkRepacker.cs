using System.Text;

namespace C26Customizer.BlobsetEngine;

/// <summary>
/// Rebuilds Wwise soundbanks (.bnk) with replacement embedded WEMs.
/// Bank layout is a flat chunk list ([4cc][u32 len][payload]); the DIDX chunk
/// holds 12-byte records (id, offset, size) pointing into the DATA chunk.
/// Only DIDX and DATA are regenerated — every other chunk (BKHD, HIRC, …)
/// is copied through untouched, since they reference WEMs by id, not offset.
/// </summary>
public static class BnkRepacker
{
    public static byte[] ReplaceEmbeddedWems(byte[] bnk, IReadOnlyDictionary<uint, byte[]> replacements)
    {
        // ── Parse the chunk table ────────────────────────────────────────
        var chunks = new List<(string Tag, int PayloadStart, int Length)>();
        int pos = 0;
        while (pos + 8 <= bnk.Length)
        {
            string tag = Encoding.ASCII.GetString(bnk, pos, 4);
            int len    = BitConverter.ToInt32(bnk, pos + 4);
            if (len < 0 || pos + 8 + len > bnk.Length)
                throw new InvalidDataException($"Corrupt BNK chunk at offset {pos}");
            chunks.Add((tag, pos + 8, len));
            pos += 8 + len;
        }

        int didxIdx = chunks.FindIndex(c => c.Tag == "DIDX");
        int dataIdx = chunks.FindIndex(c => c.Tag == "DATA");
        if (didxIdx < 0 || dataIdx < 0)
            throw new InvalidDataException("BNK has no DIDX/DATA chunks — it contains no embedded audio");

        var didx = chunks[didxIdx];
        var data = chunks[dataIdx];

        var records = new List<(uint Id, int Offset, int Size)>();
        for (int rec = didx.PayloadStart; rec + 12 <= didx.PayloadStart + didx.Length; rec += 12)
        {
            records.Add((
                BitConverter.ToUInt32(bnk, rec),
                BitConverter.ToInt32(bnk, rec + 4),
                BitConverter.ToInt32(bnk, rec + 8)));
        }

        var missing = replacements.Keys.Where(id => records.All(r => r.Id != id)).ToList();
        if (missing.Count > 0)
            throw new KeyNotFoundException($"WEM id(s) not found in bank: {string.Join(", ", missing)}");

        // ── Rebuild DATA payload (original record order, 16-byte aligned) ─
        using var dataMs = new MemoryStream();
        var newRecords = new List<(uint Id, int Offset, int Size)>(records.Count);
        foreach (var r in records)
        {
            if (r.Offset < 0 || r.Size < 0 || r.Offset + r.Size > data.Length)
                throw new InvalidDataException($"DIDX record {r.Id} points outside DATA");

            int aligned = (int)((dataMs.Length + 15) & ~15L);
            dataMs.Write(new byte[aligned - (int)dataMs.Length]);

            byte[] payload = replacements.TryGetValue(r.Id, out var replacement)
                ? replacement
                : bnk.AsSpan(data.PayloadStart + r.Offset, r.Size).ToArray();

            newRecords.Add((r.Id, aligned, payload.Length));
            dataMs.Write(payload);
        }

        // ── Reassemble the bank ──────────────────────────────────────────
        using var outMs = new MemoryStream(bnk.Length);
        using var bw    = new BinaryWriter(outMs, Encoding.ASCII, leaveOpen: true);
        foreach (var c in chunks)
        {
            bw.Write(Encoding.ASCII.GetBytes(c.Tag));
            if (c.Tag == "DIDX")
            {
                bw.Write(newRecords.Count * 12);
                foreach (var r in newRecords)
                {
                    bw.Write(r.Id);
                    bw.Write(r.Offset);
                    bw.Write(r.Size);
                }
            }
            else if (c.Tag == "DATA")
            {
                bw.Write((int)dataMs.Length);
                bw.Write(dataMs.GetBuffer(), 0, (int)dataMs.Length);
            }
            else
            {
                bw.Write(c.Length);
                bw.Write(bnk, c.PayloadStart, c.Length);
            }
        }
        return outMs.ToArray();
    }
}
