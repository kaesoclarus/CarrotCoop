using System;
using System.Collections.Generic;
using System.IO;

namespace CarrotCoop;

/// <summary>A loose carrot lying somewhere: its permanent ID (the planted carrot it was dug from), field and pose.</summary>
internal struct LooseRec
{
    public int Id;
    public short Field;
    public float X, Y, Z;
    public float Qx, Qy, Qz, Qw;
    public float Scale;
}

/// <summary>
/// Wire format for shared loose carrots (game-free, so it can be unit tested).
/// Landed: [int manager key][ushort n] then n x (int id, short field, 3 floats position, 4 shorts rotation, ushort scale).
/// Gone:   [int manager key][ushort n] then n x int id.
/// </summary>
internal static class LooseWire
{
    public const int RecSize = 4 + 2 + 12 + 8 + 2;
    public const int MaxBytes = 900;
    private const int Header = 4 + 2;

    private static short Q(float v) => (short)Math.Round(Math.Clamp(v, -1f, 1f) * 32767f);
    private static float Uq(short v) => v / 32767f;

    public static List<byte[]> EncodeLanded(int key, IReadOnlyList<LooseRec> recs)
    {
        var packets = new List<byte[]>();
        int per = (MaxBytes - Header) / RecSize;
        for (int start = 0; start < recs.Count; start += per)
        {
            int n = Math.Min(per, recs.Count - start);
            using var ms = new MemoryStream(Header + n * RecSize);
            using var w = new BinaryWriter(ms);
            w.Write(key);
            w.Write((ushort)n);
            for (int i = start; i < start + n; i++)
            {
                var r = recs[i];
                w.Write(r.Id); w.Write(r.Field);
                w.Write(r.X); w.Write(r.Y); w.Write(r.Z);
                w.Write(Q(r.Qx)); w.Write(Q(r.Qy)); w.Write(Q(r.Qz)); w.Write(Q(r.Qw));
                w.Write((ushort)Math.Clamp(Math.Round(r.Scale * 1000f), 0, ushort.MaxValue));
            }
            packets.Add(ms.ToArray());
        }
        return packets;
    }

    public static bool TryDecodeLanded(byte[] p, out int key, out List<LooseRec> recs)
    {
        key = 0; recs = null;
        if (p == null || p.Length < Header) return false;
        using var r = new BinaryReader(new MemoryStream(p));
        key = r.ReadInt32();
        int n = r.ReadUInt16();
        if (p.Length != Header + n * RecSize) return false;
        recs = new List<LooseRec>(n);
        for (int i = 0; i < n; i++)
        {
            var c = new LooseRec { Id = r.ReadInt32(), Field = r.ReadInt16(), X = r.ReadSingle(), Y = r.ReadSingle(), Z = r.ReadSingle() };
            c.Qx = Uq(r.ReadInt16()); c.Qy = Uq(r.ReadInt16()); c.Qz = Uq(r.ReadInt16()); c.Qw = Uq(r.ReadInt16());
            c.Scale = r.ReadUInt16() / 1000f;
            if (c.Id < 0 || float.IsNaN(c.X) || float.IsNaN(c.Y) || float.IsNaN(c.Z)) continue;
            recs.Add(c);
        }
        return true;
    }

    // Loose carrots in flight: sent ~15 times a second without guaranteed delivery (a lost one is replaced by the next).
    // "QCL1" then a landed packet. A record with scale 0 means "gone mid-flight" (collected, or out of the world).
    private const uint FlightMagic = 0x314C4351; // "QCL1"

    public static List<byte[]> EncodeFlight(int key, IReadOnlyList<LooseRec> recs)
    {
        var packets = EncodeLanded(key, recs);
        for (int i = 0; i < packets.Count; i++)
        {
            var b = new byte[4 + packets[i].Length];
            BitConverter.TryWriteBytes(b.AsSpan(0, 4), FlightMagic);
            packets[i].CopyTo(b, 4);
            packets[i] = b;
        }
        return packets;
    }

    public static bool IsFlight(ReadOnlySpan<byte> b) => b.Length >= 4 + Header && BitConverter.ToUInt32(b[..4]) == FlightMagic;

    public static bool TryDecodeFlight(byte[] p, out int key, out List<LooseRec> recs)
    {
        key = 0; recs = null;
        return p != null && IsFlight(p) && TryDecodeLanded(p.AsSpan(4).ToArray(), out key, out recs);
    }

    public static List<byte[]> EncodeIds(int key, IReadOnlyList<int> ids)
    {
        var packets = new List<byte[]>();
        int per = (MaxBytes - Header) / 4;
        for (int start = 0; start < ids.Count; start += per)
        {
            int n = Math.Min(per, ids.Count - start);
            var b = new byte[Header + n * 4];
            BitConverter.TryWriteBytes(b.AsSpan(0, 4), key);
            BitConverter.TryWriteBytes(b.AsSpan(4, 2), (ushort)n);
            for (int i = 0; i < n; i++) BitConverter.TryWriteBytes(b.AsSpan(Header + i * 4, 4), ids[start + i]);
            packets.Add(b);
        }
        return packets;
    }

    /// <summary>Loose carrots one player took: [int key][uint session][ushort n] then n x int id.</summary>
    public static List<byte[]> EncodeTakenBy(int key, uint session, IReadOnlyList<int> ids)
    {
        var packets = new List<byte[]>();
        const int head = 4 + 4 + 2;
        int per = (MaxBytes - head) / 4;
        for (int start = 0; start < ids.Count; start += per)
        {
            int n = Math.Min(per, ids.Count - start);
            var b = new byte[head + n * 4];
            BitConverter.TryWriteBytes(b.AsSpan(0, 4), key);
            BitConverter.TryWriteBytes(b.AsSpan(4, 4), session);
            BitConverter.TryWriteBytes(b.AsSpan(8, 2), (ushort)n);
            for (int i = 0; i < n; i++) BitConverter.TryWriteBytes(b.AsSpan(head + i * 4, 4), ids[start + i]);
            packets.Add(b);
        }
        return packets;
    }

    public static bool TryDecodeTakenBy(byte[] p, out int key, out uint session, out List<int> ids)
    {
        const int head = 4 + 4 + 2;
        key = 0; session = 0; ids = null;
        if (p == null || p.Length < head) return false;
        key = BitConverter.ToInt32(p, 0);
        session = BitConverter.ToUInt32(p, 4);
        int n = BitConverter.ToUInt16(p, 8);
        if (p.Length != head + n * 4) return false;
        ids = new List<int>(n);
        for (int i = 0; i < n; i++) ids.Add(BitConverter.ToInt32(p, head + i * 4));
        return true;
    }

    public static bool TryDecodeIds(byte[] p, out int key, out List<int> ids)
    {
        key = 0; ids = null;
        if (p == null || p.Length < Header) return false;
        key = BitConverter.ToInt32(p, 0);
        int n = BitConverter.ToUInt16(p, 4);
        if (p.Length != Header + n * 4) return false;
        ids = new List<int>(n);
        for (int i = 0; i < n; i++) ids.Add(BitConverter.ToInt32(p, Header + i * 4));
        return true;
    }
}

/// <summary>How far a planted carrot has been pulled, as one player sees it.</summary>
internal struct PullRec
{
    public int Id;
    public short ChunkX, ChunkY; // where it is, so the others find it quickly
    public float Left;           // health left, 0..1 (1 = untouched again)
}

/// <summary>Pull progress: [int manager key][ushort n] then n x (int id, short chunk x, short chunk y, ushort left).</summary>
internal static class PullWire
{
    public const int RecSize = 4 + 2 + 2 + 2;
    private const int Header = 4 + 2;

    public static List<byte[]> Encode(int key, IReadOnlyList<PullRec> recs)
    {
        var packets = new List<byte[]>();
        int per = (LooseWire.MaxBytes - Header) / RecSize;
        for (int start = 0; start < recs.Count; start += per)
        {
            int n = Math.Min(per, recs.Count - start);
            using var ms = new MemoryStream(Header + n * RecSize);
            using var w = new BinaryWriter(ms);
            w.Write(key);
            w.Write((ushort)n);
            for (int i = start; i < start + n; i++)
            {
                var r = recs[i];
                w.Write(r.Id); w.Write(r.ChunkX); w.Write(r.ChunkY);
                w.Write((ushort)Math.Round(Math.Clamp(r.Left, 0f, 1f) * 65535f));
            }
            packets.Add(ms.ToArray());
        }
        return packets;
    }

    public static bool TryDecode(byte[] p, out int key, out List<PullRec> recs)
    {
        key = 0; recs = null;
        if (p == null || p.Length < Header) return false;
        using var r = new BinaryReader(new MemoryStream(p));
        key = r.ReadInt32();
        int n = r.ReadUInt16();
        if (p.Length != Header + n * RecSize) return false;
        recs = new List<PullRec>(n);
        for (int i = 0; i < n; i++)
            recs.Add(new PullRec { Id = r.ReadInt32(), ChunkX = r.ReadInt16(), ChunkY = r.ReadInt16(), Left = r.ReadUInt16() / 65535f });
        return true;
    }
}

/// <summary>
/// The host's record of who took each shared loose carrot. Picking up is instant in every game, so two players can
/// grab the same carrot before they hear of each other: the first one the host hears of keeps it, the other is
/// refunded (one carrot taken back out of their inventory).
/// </summary>
internal sealed class LooseClaims
{
    private readonly Dictionary<(int Key, int Id), uint> _by = new();

    public int Count => _by.Count;

    /// <returns>true if this player keeps it (first to take it, or the same player again).</returns>
    public bool Claim(int key, int id, uint session)
    {
        if (_by.TryGetValue((key, id), out var s)) return s == session;
        _by[(key, id)] = session;
        return true;
    }

    public bool IsTaken(int key, int id) => _by.ContainsKey((key, id));

    public bool IsBy(int key, int id, uint session) => _by.TryGetValue((key, id), out var s) && s == session;

    /// <summary>Planted again (the replant lever): it can be dug and taken afresh.</summary>
    public void Release(int key, int id) => _by.Remove((key, id));

    public void Clear() => _by.Clear();
}
