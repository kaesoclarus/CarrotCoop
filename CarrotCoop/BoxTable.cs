using System;
using System.Collections.Generic;
using System.IO;

namespace CarrotCoop;

/// <summary>Who has a box: lying or flying free, carried by a player, or tucked away inside a robot.</summary>
internal enum BoxHold : byte { Free = 0, Player = 1, Hidden = 2 }

/// <summary>What a joiner tells the host it did with a box it owns.</summary>
internal enum BoxAct : byte { Carry = 1, Throw = 2, Release = 3, Gone = 4 }

/// <summary>One carrot box as every game knows it.</summary>
internal sealed class BoxEntry
{
    public ulong Id;        // creator's session and its own counter
    public uint Rev;        // the host's change counter for this box; positions from an older one are ignored
    public uint Owner;      // session of the joiner simulating it, 0 = the host
    public BoxHold Hold;
    public int Amount;
    public int[] Fields = Array.Empty<int>();
    public float Px, Py, Pz, Qx, Qy, Qz, Qw = 1;

    public void SetPose(in BoxPose p)
    {
        Px = p.Px; Py = p.Py; Pz = p.Pz;
        Qx = p.Qx; Qy = p.Qy; Qz = p.Qz; Qw = p.Qw;
    }

    public BoxPose Pose => new() { Id = Id, Rev = Rev, Px = Px, Py = Py, Pz = Pz, Qx = Qx, Qy = Qy, Qz = Qz, Qw = Qw };
}

/// <summary>
/// The host's list of boxes and the rules for who may do what. Only the host decides who owns a box, one message at a
/// time, so two players grabbing the same box can't both get it, and a box is sold exactly once. No game code here.
/// </summary>
internal sealed class BoxTable
{
    public readonly Dictionary<ulong, BoxEntry> Boxes = new();
    private readonly HashSet<ulong> _gone = new(); // sold already: a late message can't bring them back

    public void Clear() { Boxes.Clear(); _gone.Clear(); }

    public BoxEntry Find(ulong id) => Boxes.TryGetValue(id, out var e) ? e : null;

    /// <summary>A box the host's own game made (or loaded).</summary>
    public void Add(BoxEntry e) { e.Rev = 1; Boxes[e.Id] = e; }

    /// <summary>A box a joiner's game made. False if we know it already (a repeat) or it's been sold since.</summary>
    public bool New(uint sender, BoxEntry e)
    {
        if (sender == 0 || e.Amount <= 0 || Boxes.ContainsKey(e.Id) || _gone.Contains(e.Id)) return false;
        e.Owner = sender;
        if (e.Hold == BoxHold.Hidden) e.Hold = BoxHold.Free;
        Add(e);
        return true;
    }

    /// <summary>A joiner wants to pick a box up. Only a free box of the host's can be handed over.</summary>
    public bool Claim(uint sender, ulong id)
    {
        var e = Find(id);
        if (sender == 0 || e == null || e.Owner != 0 || e.Hold != BoxHold.Free) return false;
        e.Owner = sender;
        e.Hold = BoxHold.Player;
        e.Rev++;
        return true;
    }

    /// <summary>A joiner did something with a box. False (and nothing changes) if it isn't theirs.</summary>
    public bool Act(uint sender, BoxAct act, in BoxPose pose)
    {
        var e = Find(pose.Id);
        if (sender == 0 || e == null) return false;
        if (act == BoxAct.Gone)
        {
            // Sold. Also accepted for a box we took back while they were cut off, as long as nobody has it now:
            // they've been paid for it, so it must not be sold again.
            if (e.Owner != sender && !(e.Owner == 0 && e.Hold == BoxHold.Free)) return false;
            return Remove(pose.Id);
        }
        if (e.Owner != sender) return false;
        switch (act)
        {
            case BoxAct.Carry: e.Hold = BoxHold.Player; break;
            case BoxAct.Throw: e.Hold = BoxHold.Free; break;
            case BoxAct.Release: e.Hold = BoxHold.Free; e.Owner = 0; break;
            default: return false;
        }
        e.SetPose(pose);
        e.Rev++;
        return true;
    }

    /// <summary>The host's own game changed one of its boxes (picked up, dropped, taken by a robot, came to rest).</summary>
    public void HostChanged(BoxEntry e, BoxHold hold, in BoxPose pose)
    {
        e.Hold = hold;
        e.SetPose(pose);
        e.Rev++;
    }

    public bool Remove(ulong id)
    {
        if (!Boxes.Remove(id)) return false;
        _gone.Add(id);
        return true;
    }

    /// <summary>A joiner left or started over: the host takes back everything they had.</summary>
    public List<BoxEntry> ReleaseAll(uint session)
    {
        var freed = new List<BoxEntry>();
        if (session == 0) return freed;
        foreach (var e in Boxes.Values)
        {
            if (e.Owner != session) continue;
            e.Owner = 0;
            e.Hold = BoxHold.Free;
            e.Rev++;
            freed.Add(e);
        }
        return freed;
    }

    /// <summary>A position update for a box a joiner is simulating.</summary>
    public bool Moved(uint sender, in BoxPose p)
    {
        var e = Find(p.Id);
        if (sender == 0 || e == null || e.Owner != sender || e.Hold != BoxHold.Free) return false;
        e.SetPose(p);
        return true;
    }
}

/// <summary>Wire format for the reliable box messages.</summary>
internal static class BoxWire
{
    public const byte First = 1, Last = 2;  // State flags: the first / last packet of the host's full list
    private const int MaxBytes = 900;

    /// <summary>A push: the box, the pusher's flat velocity and where the pusher is.</summary>
    public static byte[] EncodePush(ulong id, float vx, float vz, float px, float py, float pz)
    {
        var b = new byte[8 + 5 * 4];
        BitConverter.TryWriteBytes(b.AsSpan(0), id);
        BitConverter.TryWriteBytes(b.AsSpan(8), vx);
        BitConverter.TryWriteBytes(b.AsSpan(12), vz);
        BitConverter.TryWriteBytes(b.AsSpan(16), px);
        BitConverter.TryWriteBytes(b.AsSpan(20), py);
        BitConverter.TryWriteBytes(b.AsSpan(24), pz);
        return b;
    }

    public static bool TryDecodePush(byte[] b, out ulong id, out float vx, out float vz, out float px, out float py, out float pz)
    {
        id = 0; vx = vz = px = py = pz = 0;
        if (b == null || b.Length < 28) return false;
        id = BitConverter.ToUInt64(b, 0);
        vx = BitConverter.ToSingle(b, 8); vz = BitConverter.ToSingle(b, 12);
        px = BitConverter.ToSingle(b, 16); py = BitConverter.ToSingle(b, 20); pz = BitConverter.ToSingle(b, 24);
        return float.IsFinite(vx + vz + px + py + pz);
    }
    private const int MaxFields = 64;       // sanity limits for data from other players
    private const int MaxAmount = 1_000_000_000;

    private static void Write(BinaryWriter w, BoxEntry e)
    {
        w.Write(e.Id); w.Write(e.Rev); w.Write(e.Owner); w.Write((byte)e.Hold); w.Write(e.Amount);
        int n = Math.Min(e.Fields?.Length ?? 0, MaxFields);
        w.Write((byte)n);
        for (int i = 0; i < n; i++) w.Write(e.Fields[i]);
        w.Write(e.Px); w.Write(e.Py); w.Write(e.Pz);
        w.Write(e.Qx); w.Write(e.Qy); w.Write(e.Qz); w.Write(e.Qw);
    }

    private static BoxEntry Read(BinaryReader r)
    {
        var e = new BoxEntry { Id = r.ReadUInt64(), Rev = r.ReadUInt32(), Owner = r.ReadUInt32(), Hold = (BoxHold)r.ReadByte(), Amount = r.ReadInt32() };
        int n = r.ReadByte();
        if (n > MaxFields || e.Hold > BoxHold.Hidden || e.Amount < 0 || e.Amount > MaxAmount) throw new InvalidDataException("bad box");
        e.Fields = new int[n];
        for (int i = 0; i < n; i++) e.Fields[i] = r.ReadInt32();
        e.Px = r.ReadSingle(); e.Py = r.ReadSingle(); e.Pz = r.ReadSingle();
        e.Qx = r.ReadSingle(); e.Qy = r.ReadSingle(); e.Qz = r.ReadSingle(); e.Qw = r.ReadSingle();
        if (!e.Pose.IsValid) throw new InvalidDataException("bad box position");
        return e;
    }

    public static byte[] EncodeOne(BoxEntry e)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        Write(w, e);
        return ms.ToArray();
    }

    public static BoxEntry DecodeOne(byte[] p) => Read(new BinaryReader(new MemoryStream(p)));

    /// <summary>One changed box, not part of a full list.</summary>
    public static byte[] EncodeState(BoxEntry e)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((byte)0); w.Write((ushort)1);
        Write(w, e);
        return ms.ToArray();
    }

    /// <summary>The full list, split into packets. There's always at least one, so an empty list arrives too.</summary>
    public static List<byte[]> EncodeFull(IEnumerable<BoxEntry> boxes)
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
        foreach (var e in boxes)
        {
            var b = EncodeOne(e);
            if (size > 0 && size + b.Length > MaxBytes) Flush(false);
            chunk.Add(b); size += b.Length;
        }
        Flush(true);
        return packets;
    }

    public static (byte Flags, List<BoxEntry> Boxes) DecodeState(byte[] p)
    {
        using var r = new BinaryReader(new MemoryStream(p));
        byte flags = r.ReadByte();
        int n = r.ReadUInt16();
        var list = new List<BoxEntry>();
        for (int i = 0; i < n; i++) list.Add(Read(r));
        return (flags, list);
    }

    public static byte[] EncodeAct(BoxAct act, in BoxPose pose)
    {
        var b = new byte[1 + BoxPose.Size];
        b[0] = (byte)act;
        pose.Write(b.AsSpan(1));
        return b;
    }

    public static bool TryDecodeAct(byte[] p, out BoxAct act, out BoxPose pose)
    {
        act = 0; pose = default;
        if (p.Length < 1 + BoxPose.Size) return false;
        act = (BoxAct)p[0];
        pose = BoxPose.Read(p.AsSpan(1));
        return pose.IsValid;
    }
}
