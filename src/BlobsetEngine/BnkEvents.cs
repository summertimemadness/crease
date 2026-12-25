using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace C26Customizer.BlobsetEngine;

/// <summary>
/// Adds new sound events to a Wwise soundbank (.bnk). Each is modelled on an
/// event the bank already has ("like"): copies of its event, its one Play action
/// and its one Sound, under new ids, with a recording of their own. Everything
/// the bank held before stays byte for byte, except the list of sounds in the
/// parent they join.
/// </summary>
public static class BnkEvents
{
    private const uint SupportedVersion = 154;
    private const byte TypeSound = 2, TypeAction = 3, TypeEvent = 4, TypeParent = 7;
    private const ushort ActionPlay = 0x0403;
    private const long MaxAddedBytes = 128L << 20;

    /// <summary>Wwise's id of an event: FNV-1 32 of the lowercase name.</summary>
    public static uint IdOf(string name)
    {
        uint h = 0x811C9DC5;
        foreach (byte b in Encoding.UTF8.GetBytes(name.ToLowerInvariant())) h = unchecked(h * 0x01000193) ^ b;
        return h;
    }

    /// <summary>Whether the bank holds that event. Reads its object list only.</summary>
    public static bool Holds(string bankFile, string eventName)
    {
        uint id = IdOf(eventName);
        using var fs = new FileStream(bankFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> head = stackalloc byte[8];
        while (fs.Position + 8 <= fs.Length)
        {
            fs.ReadExactly(head);
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
            if (fs.Position + len > fs.Length) return false;
            if (!head[..4].SequenceEqual("HIRC"u8)) { fs.Seek(len, SeekOrigin.Current); continue; }
            byte[] hirc = new byte[len];
            fs.ReadExactly(hirc);
            try { return Objects(hirc).Any(o => o.Type == TypeEvent && o.Id == id); }
            catch (InvalidDataException) { return false; }
        }
        return false;
    }

    public static byte[] Add(byte[] bnk, string like, IReadOnlyList<(string Event, byte[] Wem)> sounds)
    {
        if (sounds.Sum(s => (long)s.Wem.Length) > MaxAddedBytes) throw new InvalidDataException("The added sounds are too large together.");

        var bank = Parse(bnk);
        if (bank.Version != SupportedVersion) throw Unknown("another kind of sound bank");

        // The event to copy: one Play action on one sound whose recording is in this bank.
        var ev = Single(bank, TypeEvent, IdOf(like), "the event to copy");
        if (ev.Data.Length != 9 || ev.Data[4] != 1) throw Unknown("the event to copy does more than one thing");
        var action = Single(bank, TypeAction, U32(ev.Data, 5), "its action");
        if (action.Data.Length < 18 || BinaryPrimitives.ReadUInt16LittleEndian(action.Data.AsSpan(4)) != ActionPlay
            || U32(action.Data, action.Data.Length - 8) != bank.Id) throw Unknown("its action is not a plain play");
        var sound = Single(bank, TypeSound, U32(action.Data, 6), "its sound");
        if (sound.Data.Length < 21 || sound.Data[8] != 0 || bank.Media.All(m => m.Id != U32(sound.Data, 9))) throw Unknown("its recording is not in the bank");

        // The parent that lists the sound: the list ends the object, [count][ids].
        var parents = bank.Objects.Where(o => o.Type == TypeParent && ChildList(o.Data, sound.Id) >= 0).ToList();
        if (parents.Count != 1) throw Unknown("its sound is not in exactly one list");
        var parent = parents[0];
        int listAt = ChildList(parent.Data, sound.Id);
        var children = new List<uint>();
        for (int at = listAt + 4; at < parent.Data.Length; at += 4) children.Add(U32(parent.Data, at));
        bool childrenSorted = Ascending(children), mediaSorted = Ascending(bank.Media.Select(m => m.Id).ToList());

        // ── New objects ──────────────────────────────────────────────────
        var used = bank.Objects.Select(o => o.Id).Concat(bank.Media.Select(m => m.Id)).ToHashSet();
        uint Fresh(string seed)
        {
            uint id = IdOf(seed);
            while (id == 0 || !used.Add(id)) id++;
            return id;
        }
        foreach (var (name, _) in sounds)   // these ids are fixed by the names, so they go first
            if (!used.Add(IdOf(name))) throw new InvalidOperationException($"The game already has a sound event called {name}.");

        var data = new MemoryStream();
        data.Write(bank.Data);
        var media = new List<Medium>(bank.Media);
        List<HircObject> newSounds = new(), newActions = new(), newEvents = new();
        foreach (var (name, wem) in sounds)
        {
            if (!IsWem(wem)) throw new InvalidDataException($"The sound for {name} is not a .wem recording.");
            data.Write(new byte[(16 - data.Length % 16) % 16]);
            var medium = new Medium(Fresh(name + "_wem"), checked((uint)data.Length), (uint)wem.Length);
            data.Write(wem);
            media.Add(medium);

            byte[] s = (byte[])sound.Data.Clone(), a = (byte[])action.Data.Clone(), e = (byte[])ev.Data.Clone();
            uint soundId = Fresh(name + "_snd"), actionId = Fresh(name + "_act");
            Put(s, 0, soundId); Put(s, 9, medium.Id); Put(s, 13, U32(MD5.HashData(wem), 0)); Put(s, 17, medium.Size);
            Put(a, 0, actionId); Put(a, 6, soundId);
            Put(e, 0, IdOf(name)); Put(e, 5, actionId);
            newSounds.Add(new(TypeSound, s)); newActions.Add(new(TypeAction, a)); newEvents.Add(new(TypeEvent, e));
            children.Add(soundId);
        }
        if (childrenSorted) children.Sort();
        if (mediaSorted) media.Sort((x, y) => x.Id.CompareTo(y.Id));

        byte[] grown = new byte[listAt + 4 + children.Count * 4];
        parent.Data.AsSpan(0, listAt).CopyTo(grown);
        Put(grown, listAt, (uint)children.Count);
        for (int i = 0; i < children.Count; i++) Put(grown, listAt + 4 + i * 4, children[i]);

        // Each sound beside the one it copies; actions and events at the end, as
        // an event names actions and an action names a sound already read.
        var objects = new List<HircObject>(bank.Objects.Count + sounds.Count * 3);
        foreach (var o in bank.Objects)
        {
            objects.Add(ReferenceEquals(o, parent) ? new(TypeParent, grown) : o);
            if (ReferenceEquals(o, sound)) objects.AddRange(newSounds);
        }
        objects.AddRange(newActions);
        objects.AddRange(newEvents);

        byte[] built = Write(bnk, bank, media, data.ToArray(), objects);
        Verify(bank, parent, built, sounds);
        return built;
    }

    // ── The bank ─────────────────────────────────────────────────────────

    private sealed record Medium(uint Id, uint Offset, uint Size);
    private sealed record HircObject(byte Type, byte[] Data) { public uint Id => U32(Data, 0); }
    private sealed record Bank(uint Version, uint Id, List<(string Tag, int At, int Length)> Chunks, List<Medium> Media, byte[] Data, List<HircObject> Objects);

    private static Bank Parse(byte[] b)
    {
        var chunks = new List<(string Tag, int At, int Length)>();
        int at = 0;
        while (at < b.Length)
        {
            if (b.Length - at < 8) throw Corrupt();
            uint len = U32(b, at + 4);
            if (len > (uint)(b.Length - at - 8)) throw Corrupt();
            chunks.Add((Encoding.Latin1.GetString(b, at, 4), at + 8, (int)len));
            at += 8 + (int)len;
        }
        byte[] Chunk(string tag)
        {
            var found = chunks.Where(c => c.Tag == tag).ToList();
            if (found.Count != 1) throw Unknown($"{found.Count} {tag} sections");
            return b.AsSpan(found[0].At, found[0].Length).ToArray();
        }
        byte[] head = Chunk("BKHD"), didx = Chunk("DIDX"), data = Chunk("DATA");
        if (head.Length < 8 || didx.Length % 12 != 0) throw Corrupt();
        var media = new List<Medium>();
        for (int i = 0; i < didx.Length; i += 12)
        {
            var m = new Medium(U32(didx, i), U32(didx, i + 4), U32(didx, i + 8));
            if ((long)m.Offset + m.Size > data.Length) throw Corrupt();
            media.Add(m);
        }
        return new Bank(U32(head, 0), U32(head, 4), chunks, media, data, Objects(Chunk("HIRC")));
    }

    private static List<HircObject> Objects(byte[] hirc)
    {
        if (hirc.Length < 4) throw Corrupt();
        uint count = U32(hirc, 0);
        var list = new List<HircObject>();
        int at = 4;
        for (uint i = 0; i < count; i++)
        {
            if (hirc.Length - at < 9) throw Corrupt();
            uint len = U32(hirc, at + 1);
            if (len < 4 || len > (uint)(hirc.Length - at - 5)) throw Corrupt();
            list.Add(new(hirc[at], hirc.AsSpan(at + 5, (int)len).ToArray()));
            at += 5 + (int)len;
        }
        return at == hirc.Length ? list : throw Corrupt();
    }

    private static byte[] Write(byte[] bnk, Bank bank, List<Medium> media, byte[] data, List<HircObject> objects)
    {
        using var ms = new MemoryStream(checked(bnk.Length + data.Length - bank.Data.Length + 65536));
        using var w = new BinaryWriter(ms);
        foreach (var (tag, at, length) in bank.Chunks)
        {
            w.Write(Encoding.Latin1.GetBytes(tag));
            switch (tag)
            {
                case "DIDX":
                    w.Write(media.Count * 12);
                    foreach (var m in media) { w.Write(m.Id); w.Write(m.Offset); w.Write(m.Size); }
                    break;
                case "DATA":
                    w.Write(data.Length);
                    w.Write(data);
                    break;
                case "HIRC":
                    w.Write(checked(4 + objects.Sum(o => 5 + o.Data.Length)));
                    w.Write(objects.Count);
                    foreach (var o in objects) { w.Write(o.Type); w.Write(o.Data.Length); w.Write(o.Data); }
                    break;
                default:
                    w.Write(length);
                    w.Write(bnk, at, length);
                    break;
            }
        }
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>The built bank read again: every old part as it was, every new event reaching its own recording.</summary>
    private static void Verify(Bank before, HircObject parent, byte[] built, IReadOnlyList<(string Event, byte[] Wem)> sounds)
    {
        var after = Parse(built);
        var byId = after.Objects.ToLookup(o => (o.Type, o.Id));
        bool same = after.Data.AsSpan(0, before.Data.Length).SequenceEqual(before.Data)
            && before.Media.All(after.Media.Contains)
            && before.Objects.All(o => ReferenceEquals(o, parent) || byId[(o.Type, o.Id)].Any(x => x.Data.AsSpan().SequenceEqual(o.Data)));
        foreach (var (name, wem) in sounds)
        {
            if (!same) break;
            var ev = byId[(TypeEvent, IdOf(name))].Single();
            var sound = byId[(TypeSound, U32(byId[(TypeAction, U32(ev.Data, 5))].Single().Data, 6))].Single();
            var m = after.Media.Single(x => x.Id == U32(sound.Data, 9));
            same = m.Offset % 16 == 0 && after.Data.AsSpan((int)m.Offset, (int)m.Size).SequenceEqual(wem);
        }
        if (!same) throw new InvalidDataException("The rebuilt sound bank does not read back as it should. Nothing was changed.");
    }

    // ── Small parts ──────────────────────────────────────────────────────

    private static HircObject Single(Bank bank, byte type, uint id, string what)
    {
        var found = bank.Objects.Where(o => o.Type == type && o.Id == id).ToList();
        return found.Count == 1 ? found[0] : throw Unknown($"{what} is there {found.Count} times");
    }

    private static int ChildList(byte[] data, uint child)
    {
        for (int at = data.Length - 8; at > 4; at -= 4)
        {
            if (U32(data, at) != (uint)(data.Length - at - 4) / 4) continue;
            for (int k = at + 4; k < data.Length; k += 4)
                if (U32(data, k) == child) return at;
            return -1;
        }
        return -1;
    }

    private static bool Ascending(List<uint> ids)
    {
        for (int i = 1; i < ids.Count; i++) if (ids[i] <= ids[i - 1]) return false;
        return true;
    }

    private static bool IsWem(byte[] b) =>
        b.Length > 44 && b.AsSpan(0, 4).SequenceEqual("RIFF"u8) && b.AsSpan(8, 4).SequenceEqual("WAVE"u8) && U32(b, 4) == b.Length - 8;

    private static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at, 4));
    private static void Put(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at, 4), v);
    private static InvalidDataException Corrupt() => new("The game's sound bank is damaged. Verify the game files in Steam, then try again.");
    private static InvalidDataException Unknown(string why) => new($"Adding sounds needs an update for this version of Cricket 26 ({why}).");
}
