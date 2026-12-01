using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CarrotCoop;

/// <summary>
/// A joiner's side of the shared "carrots sold per field" counts: what it has sold that the host's totals don't include
/// yet. Same idea as the team wallet, for counters that only go up. No game code here.
/// </summary>
internal sealed class FieldBook
{
    private readonly Dictionary<string, int> _unsent = new();
    private readonly List<(uint Message, Dictionary<string, int> Counts)> _sent = new();

    public bool HasUnsent => _unsent.Count > 0;
    public void Clear() { _unsent.Clear(); _sent.Clear(); }

    public void Local(string field, int sold)
    {
        if (sold > 0) _unsent[field] = (_unsent.TryGetValue(field, out var n) ? n : 0) + sold;
    }

    public Dictionary<string, int> Take()
    {
        var d = new Dictionary<string, int>(_unsent);
        _unsent.Clear();
        return d;
    }

    public void MarkSent(uint message, Dictionary<string, int> counts) => _sent.Add((message, counts));

    /// <summary>The host's totals include our messages up to this one.</summary>
    public void Applied(uint upTo) => _sent.RemoveAll(s => s.Message <= upTo);

    /// <summary>What our game should show: the host's total plus what it hasn't counted yet.</summary>
    public int Show(string field, int hostTotal)
    {
        int n = hostTotal + (_unsent.TryGetValue(field, out var u) ? u : 0);
        foreach (var (_, c) in _sent) if (c.TryGetValue(field, out var s)) n += s;
        return n;
    }
}

internal static class FieldWire
{
    private const int MaxCount = 10_000_000; // sanity limit for data from other players

    /// <param name="appliedUpTo">Host to joiner: the joiner's last message these totals include. Unused the other way.</param>
    public static byte[] Encode(uint appliedUpTo, IReadOnlyDictionary<string, int> counts)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(appliedUpTo);
        w.Write((ushort)counts.Count);
        foreach (var (id, n) in counts) { w.Write(id); w.Write(n); }
        return ms.ToArray();
    }

    /// <summary>Split so each packet stays a safe size.</summary>
    public static List<byte[]> EncodeAll(uint appliedUpTo, IReadOnlyDictionary<string, int> counts)
    {
        var packets = new List<byte[]>();
        var part = new Dictionary<string, int>();
        int size = 0;
        foreach (var (id, n) in counts)
        {
            int len = id.Length + 8;
            if (size > 0 && size + len > 900) { packets.Add(Encode(appliedUpTo, part)); part.Clear(); size = 0; }
            part[id] = n; size += len;
        }
        packets.Add(Encode(appliedUpTo, part));
        return packets;
    }

    public static (uint AppliedUpTo, Dictionary<string, int> Counts) Decode(byte[] p)
    {
        using var r = new BinaryReader(new MemoryStream(p));
        uint upTo = r.ReadUInt32();
        int n = r.ReadUInt16();
        var d = new Dictionary<string, int>();
        for (int i = 0; i < n; i++)
        {
            var id = r.ReadString();
            int c = r.ReadInt32();
            if (c < 0 || c > MaxCount) throw new InvalidDataException("bad field count");
            d[id] = c;
        }
        return (upTo, d);
    }
}
