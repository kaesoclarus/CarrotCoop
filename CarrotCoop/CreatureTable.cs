using System;
using System.Collections.Generic;
using System.IO;

namespace CarrotCoop;

internal enum CreatureKind : byte { Mandragora = 1, Explosive = 2 }

/// <summary>One creature as the host lists it for joiners.</summary>
internal sealed class CreatureEntry
{
    public string Id = "";      // the host game's own save id
    public CreatureKind Kind;
    public string Area = "";    // mandragoras: the field area it belongs to
    public uint Owner;          // session of the player whose game runs it; 0 = asleep, nobody needs to
    public float Px, Py, Pz, Yaw, Health;
}

/// <summary>
/// The host's rules for who runs a creature: whoever wakes it first, until someone else hits it or it calms down.
/// No game code here.
/// </summary>
internal sealed class CreatureTable
{
    private readonly Dictionary<string, uint> _owner = new();

    public void Clear() => _owner.Clear();
    public void Add(string id) => _owner[id] = 0;
    public bool Remove(string id) => _owner.Remove(id);
    public bool Has(string id) => _owner.ContainsKey(id);
    public uint OwnerOf(string id) => _owner.TryGetValue(id, out var o) ? o : 0;

    /// <param name="hit">They hit it, so it's theirs now even if someone else was running it.</param>
    public bool Claim(uint session, string id, bool hit)
    {
        if (session == 0 || !_owner.TryGetValue(id, out var owner) || owner == session || (owner != 0 && !hit)) return false;
        _owner[id] = session;
        return true;
    }

    /// <summary>Hand it to this player (the nearest one now).</summary>
    public bool Give(uint session, string id)
    {
        if (session == 0 || !_owner.TryGetValue(id, out var owner) || owner == 0 || owner == session) return false;
        _owner[id] = session;
        return true;
    }

    public bool Release(uint session, string id)
    {
        if (session == 0 || OwnerOf(id) != session) return false;
        _owner[id] = 0;
        return true;
    }

    public List<string> ReleaseAll(uint session)
    {
        var ids = new List<string>();
        if (session == 0) return ids;
        foreach (var (id, owner) in _owner) if (owner == session) ids.Add(id);
        foreach (var id in ids) _owner[id] = 0;
        return ids;
    }
}

internal static class CreatureWire
{
    public const byte First = 1, Last = 2;
    private const int MaxBytes = 900;

    public static int Hash(string s)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return (int)h;
        }
    }

    public static List<byte[]> EncodeList(IEnumerable<CreatureEntry> list)
    {
        var packets = new List<byte[]>();
        var chunk = new List<byte[]>();
        int size = 0;
        void Flush(bool last)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write((byte)((packets.Count == 0 ? First : 0) | (last ? Last : 0)));
            w.Write((ushort)chunk.Count);
            foreach (var b in chunk) w.Write(b);
            packets.Add(ms.ToArray());
            chunk.Clear(); size = 0;
        }
        foreach (var e in list)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write(e.Id); w.Write((byte)e.Kind); w.Write(e.Area ?? ""); w.Write(e.Owner);
            w.Write(e.Px); w.Write(e.Py); w.Write(e.Pz); w.Write(e.Yaw); w.Write(e.Health);
            var b = ms.ToArray();
            if (size > 0 && size + b.Length > MaxBytes) Flush(false);
            chunk.Add(b); size += b.Length;
        }
        Flush(true);
        return packets;
    }

    public static (byte Flags, List<CreatureEntry> List) DecodeList(byte[] p)
    {
        using var r = new BinaryReader(new MemoryStream(p));
        byte flags = r.ReadByte();
        int n = r.ReadUInt16();
        var list = new List<CreatureEntry>();
        for (int i = 0; i < n; i++)
        {
            var e = new CreatureEntry { Id = r.ReadString(), Kind = (CreatureKind)r.ReadByte(), Area = r.ReadString(), Owner = r.ReadUInt32() };
            e.Px = r.ReadSingle(); e.Py = r.ReadSingle(); e.Pz = r.ReadSingle(); e.Yaw = r.ReadSingle(); e.Health = r.ReadSingle();
            if (!float.IsFinite(e.Px + e.Py + e.Pz + e.Yaw + e.Health) || e.Kind is not (CreatureKind.Mandragora or CreatureKind.Explosive))
                throw new InvalidDataException("bad creature");
            list.Add(e);
        }
        return (flags, list);
    }

    /// <summary>A short message about one creature: a number (session or flag), where it is, and its id.</summary>
    public static byte[] Encode(string id, uint value, float x = 0, float y = 0, float z = 0, float yaw = 0)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(id); w.Write(value); w.Write(x); w.Write(y); w.Write(z); w.Write(yaw);
        return ms.ToArray();
    }

    public static (string Id, uint Value, float X, float Y, float Z, float Yaw) Decode(byte[] p)
    {
        using var r = new BinaryReader(new MemoryStream(p));
        var m = (r.ReadString(), r.ReadUInt32(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        if (!float.IsFinite(m.Item3 + m.Item4 + m.Item5 + m.Item6)) throw new InvalidDataException("bad creature message");
        return m;
    }
}
