using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace CarrotCoop;

/// <summary>One player-state update as sent over the wire.</summary>
internal struct PlayerState
{
    public uint Seq;
    public double SentTime;   // sender's clock, seconds
    public double RecvTime;   // our clock, seconds (filled on receive)
    public float Px, Py, Pz;
    public float Vx, Vy, Vz;
    public float Yaw, Pitch;
    public uint Session;      // the player's random per-launch ID: tells players apart and spots restarts
    public bool Forwarded;    // relayed by the host on behalf of another joiner (filled on receive)
    public byte Action;       // what they're doing with their tool right now (ToolAction flags); 0 from mods before 0.13

    private const int BaseSize = 4 + 4 + 8 + 12 + 12 + 8 + 4;
    public const int Size = BaseSize + 1;
    private const uint Magic = 0x32434351;          // "QCC2": straight from the player (QCC1 = mod 0.1-0.3)
    private const uint ForwardMagic = 0x32464351;   // "QCF2": the host passing on another joiner's update

    public void Write(Span<byte> b)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(b, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..], Seq);
        BinaryPrimitives.WriteDoubleLittleEndian(b[8..], SentTime);
        var f = b[16..];
        foreach (var v in new[] { Px, Py, Pz, Vx, Vy, Vz, Yaw, Pitch })
        {
            BinaryPrimitives.WriteSingleLittleEndian(f, v);
            f = f[4..];
        }
        BinaryPrimitives.WriteUInt32LittleEndian(b[48..], Session);
        b[52] = Action;
    }

    /// <summary>The same update, marked as relayed by the host.</summary>
    public static byte[] AsForwarded(ReadOnlySpan<byte> original)
    {
        var b = original[..Math.Min(Size, original.Length)].ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(b, ForwardMagic);
        return b;
    }

    public static bool TryRead(ReadOnlySpan<byte> b, out PlayerState s)
    {
        s = default;
        if (b.Length < BaseSize) return false;
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(b);
        if (magic != Magic && magic != ForwardMagic) return false;
        s.Forwarded = magic == ForwardMagic;
        s.Seq = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
        s.SentTime = BinaryPrimitives.ReadDoubleLittleEndian(b[8..]);
        Span<float> f = stackalloc float[8];
        for (int i = 0; i < 8; i++) f[i] = BinaryPrimitives.ReadSingleLittleEndian(b[(16 + i * 4)..]);
        s.Px = f[0]; s.Py = f[1]; s.Pz = f[2];
        s.Vx = f[3]; s.Vy = f[4]; s.Vz = f[5];
        s.Yaw = f[6]; s.Pitch = f[7];
        s.Session = BinaryPrimitives.ReadUInt32LittleEndian(b[48..]);
        s.Action = b.Length > BaseSize ? b[BaseSize] : (byte)0;
        return true;
    }
}

/// <summary>"A planted carrot was collected" event (payload of a reliable message).</summary>
internal struct HarvestMsg
{
    public int ManagerKey;     // which carrot manager (stable hash of its GameObject name)
    public int ChunkX, ChunkY; // chunk coordinate the carrot lived in (int.MinValue if unknown)
    public int PersistentId;   // the carrot's permanent ID within that manager
    public float Px, Py, Pz;   // where it was (used by echo mode and for logging)
    public uint Session;       // who pulled it, to fly it into their figure (0: not a player's pull, or an older mod)

    public const int Size = 4 * 4 + 12; // older mods send just this much (and read only this much)

    public byte[] Encode()
    {
        var b = new byte[Size + 4];
        var s = b.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(s, ManagerKey);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..], ChunkX);
        BinaryPrimitives.WriteInt32LittleEndian(s[8..], ChunkY);
        BinaryPrimitives.WriteInt32LittleEndian(s[12..], PersistentId);
        BinaryPrimitives.WriteSingleLittleEndian(s[16..], Px);
        BinaryPrimitives.WriteSingleLittleEndian(s[20..], Py);
        BinaryPrimitives.WriteSingleLittleEndian(s[24..], Pz);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..], Session);
        return b;
    }

    public static bool TryDecode(ReadOnlySpan<byte> b, out HarvestMsg m)
    {
        m = default;
        if (b.Length < Size) return false;
        m.ManagerKey = BinaryPrimitives.ReadInt32LittleEndian(b);
        m.ChunkX = BinaryPrimitives.ReadInt32LittleEndian(b[4..]);
        m.ChunkY = BinaryPrimitives.ReadInt32LittleEndian(b[8..]);
        m.PersistentId = BinaryPrimitives.ReadInt32LittleEndian(b[12..]);
        m.Px = BinaryPrimitives.ReadSingleLittleEndian(b[16..]);
        m.Py = BinaryPrimitives.ReadSingleLittleEndian(b[20..]);
        m.Pz = BinaryPrimitives.ReadSingleLittleEndian(b[24..]);
        if (b.Length >= Size + 4) m.Session = BinaryPrimitives.ReadUInt32LittleEndian(b[28..]);
        return true;
    }
}

/// <summary>
/// Positions of world objects the host runs for everyone (robots), sent ~5 times a second without guaranteed
/// delivery (a lost update is replaced by the next one). "QCO1", count, then per object: id hash, x, y, z, yaw, flags.
/// </summary>
internal struct ObjectPose
{
    public int Id;          // stable hash of the object's save id
    public float X, Y, Z, Yaw;
    public byte Flags;

    public const int Size = 4 * 5 + 1;
    private const uint Magic = 0x314F4351; // "QCO1"
    private const uint CreatureMagic = 0x314D4351; // "QCM1": creatures, from whoever runs them (flags = speed x 10)
    public const int MaxPerPacket = 50;

    public static byte[] Encode(IReadOnlyList<ObjectPose> poses, bool creatures = false)
    {
        int n = Math.Min(poses.Count, MaxPerPacket);
        var b = new byte[8 + n * Size];
        var s = b.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, creatures ? CreatureMagic : Magic);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..], n);
        for (int i = 0; i < n; i++)
        {
            var o = s[(8 + i * Size)..];
            var p = poses[i];
            BinaryPrimitives.WriteInt32LittleEndian(o, p.Id);
            BinaryPrimitives.WriteSingleLittleEndian(o[4..], p.X);
            BinaryPrimitives.WriteSingleLittleEndian(o[8..], p.Y);
            BinaryPrimitives.WriteSingleLittleEndian(o[12..], p.Z);
            BinaryPrimitives.WriteSingleLittleEndian(o[16..], p.Yaw);
            o[20] = p.Flags;
        }
        return b;
    }

    public static bool IsPoses(ReadOnlySpan<byte> b) => b.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(b) == Magic;

    public static bool IsCreatures(ReadOnlySpan<byte> b) => b.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(b) == CreatureMagic;

    public static bool TryDecode(ReadOnlySpan<byte> b, List<ObjectPose> into)
    {
        if (!IsPoses(b) && !IsCreatures(b)) return false;
        int n = BinaryPrimitives.ReadInt32LittleEndian(b[4..]);
        if (n < 0 || n > MaxPerPacket || b.Length < 8 + n * Size) return false;
        for (int i = 0; i < n; i++)
        {
            var o = b[(8 + i * Size)..];
            into.Add(new ObjectPose
            {
                Id = BinaryPrimitives.ReadInt32LittleEndian(o),
                X = BinaryPrimitives.ReadSingleLittleEndian(o[4..]),
                Y = BinaryPrimitives.ReadSingleLittleEndian(o[8..]),
                Z = BinaryPrimitives.ReadSingleLittleEndian(o[12..]),
                Yaw = BinaryPrimitives.ReadSingleLittleEndian(o[16..]),
                Flags = o[20],
            });
        }
        return true;
    }
}

/// <summary>
/// Where moving carrot boxes are, sent ~10 times a second without guaranteed delivery: by the host for the boxes it
/// simulates (and those a joiner does, passed on), by a joiner for a box it just threw.
/// "QCB1", count, then per box: id, revision, position, rotation.
/// </summary>
internal struct BoxPose
{
    public ulong Id;
    public uint Rev;        // the box's revision this belongs to; a late update from before a change is ignored
    public float Px, Py, Pz, Qx, Qy, Qz, Qw;

    public const int Size = 8 + 4 + 7 * 4;
    private const uint Magic = 0x31424351; // "QCB1"
    public const int MaxPerPacket = 25;

    public bool IsValid => float.IsFinite(Px + Py + Pz + Qx + Qy + Qz + Qw);

    public void Write(Span<byte> o)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(o, Id);
        BinaryPrimitives.WriteUInt32LittleEndian(o[8..], Rev);
        BinaryPrimitives.WriteSingleLittleEndian(o[12..], Px);
        BinaryPrimitives.WriteSingleLittleEndian(o[16..], Py);
        BinaryPrimitives.WriteSingleLittleEndian(o[20..], Pz);
        BinaryPrimitives.WriteSingleLittleEndian(o[24..], Qx);
        BinaryPrimitives.WriteSingleLittleEndian(o[28..], Qy);
        BinaryPrimitives.WriteSingleLittleEndian(o[32..], Qz);
        BinaryPrimitives.WriteSingleLittleEndian(o[36..], Qw);
    }

    public static BoxPose Read(ReadOnlySpan<byte> o) => new()
    {
        Id = BinaryPrimitives.ReadUInt64LittleEndian(o),
        Rev = BinaryPrimitives.ReadUInt32LittleEndian(o[8..]),
        Px = BinaryPrimitives.ReadSingleLittleEndian(o[12..]),
        Py = BinaryPrimitives.ReadSingleLittleEndian(o[16..]),
        Pz = BinaryPrimitives.ReadSingleLittleEndian(o[20..]),
        Qx = BinaryPrimitives.ReadSingleLittleEndian(o[24..]),
        Qy = BinaryPrimitives.ReadSingleLittleEndian(o[28..]),
        Qz = BinaryPrimitives.ReadSingleLittleEndian(o[32..]),
        Qw = BinaryPrimitives.ReadSingleLittleEndian(o[36..]),
    };

    /// <summary>As many packets as it takes.</summary>
    public static List<byte[]> Encode(IReadOnlyList<BoxPose> poses)
    {
        var packets = new List<byte[]>();
        for (int at = 0; at < poses.Count; at += MaxPerPacket)
        {
            int n = Math.Min(poses.Count - at, MaxPerPacket);
            var b = new byte[8 + n * Size];
            BinaryPrimitives.WriteUInt32LittleEndian(b, Magic);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), n);
            for (int i = 0; i < n; i++) poses[at + i].Write(b.AsSpan(8 + i * Size));
            packets.Add(b);
        }
        return packets;
    }

    public static bool IsPoses(ReadOnlySpan<byte> b) => b.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(b) == Magic;

    public static bool TryDecode(ReadOnlySpan<byte> b, List<BoxPose> into)
    {
        if (!IsPoses(b)) return false;
        int n = BinaryPrimitives.ReadInt32LittleEndian(b[4..]);
        if (n < 0 || n > MaxPerPacket || b.Length < 8 + n * Size) return false;
        for (int i = 0; i < n; i++)
        {
            var p = Read(b[(8 + i * Size)..]);
            if (p.IsValid) into.Add(p);
        }
        return true;
    }
}

internal enum NetMode { Off, Echo, Host, Join, Auto }
internal enum Transport { Udp, Steam }

/// <summary>
/// The connection to one other game. A joiner has one (the host); the host has one per joiner.
/// Main thread only.
/// </summary>
internal sealed class Link
{
    public readonly object Key;         // transport address: IPEndPoint (Udp) or SteamID64 (Steam)
    public uint RemoteSession;          // the other game's per-launch ID (0 until we've heard from it)
    public double LastReceive;          // our clock when we last heard from it (0 = never)
    public readonly double Created = Peer.Now;
    public bool Alive;                  // maintained by Connection
    /// <summary>Round-trip time in seconds (smoothed; 0 = not measured yet).</summary>
    public double Rtt;

    // Reliable-channel state (owned by ReliableChannel).
    internal uint OutEpoch = NewEpoch(), NextOutId;
    internal readonly SortedDictionary<uint, ReliableChannel.Pending> Unacked = new();
    internal readonly List<(MsgType Type, byte[] Payload)> Waiting = new(); // queued until RemoteSession is known
    internal uint InEpoch, NextExpected = 1;
    internal readonly SortedDictionary<uint, ReliableWire.Message> Early = new();

    public Link(object key) => Key = key;

    /// <summary>The id of the last message delivered from this link, in order.</summary>
    public uint LastDelivered => NextExpected - 1;

    internal static uint NewEpoch() => (uint)Random.Shared.Next(1, int.MaxValue);
    public override string ToString() => Key?.ToString() ?? "?";
}

/// <summary>
/// The network: one or more <see cref="Link"/>s. Subclasses move bytes (UDP or Steam); this class decodes them,
/// keeps the links, and (on the host) passes each joiner's position on to the other joiners.
/// Receiving may happen on a background thread, which only queues raw packets; everything else runs on the main
/// thread in <see cref="Tick"/>.
/// </summary>
internal abstract class Peer : IDisposable
{
    public static readonly Stopwatch Clock = Stopwatch.StartNew();
    public static double Now => TestTime ?? Clock.Elapsed.TotalSeconds;
    /// <summary>Tests only: a simulated clock.</summary>
    internal static double? TestTime;

    public NetMode Mode { get; protected set; }
    public string Status { get; protected set; } = "";
    /// <summary>Players in one game, including the host.</summary>
    public int MaxPlayers { get; set; } = 8;
    /// <summary>Our own per-launch ID (the reliable channel's session).</summary>
    public uint LocalSession { get; set; }
    public ReliableChannel Reliable { get; set; }

    public readonly List<Link> Links = new();
    /// <summary>Position updates from every other player, for the ghosts (main thread).</summary>
    public readonly Queue<PlayerState> Incoming = new();
    /// <summary>Joiner: the latest object positions from the host (robots), newest last (main thread).</summary>
    public readonly List<ObjectPose> ObjectPoses = new();
    public double ObjectPosesTime;
    /// <summary>Carrot box positions received and not handled yet, with who sent them (main thread).</summary>
    public readonly Queue<(Link From, BoxPose Pose)> BoxPoses = new();
    private readonly List<BoxPose> _boxBuf = new();
    /// <summary>Creature positions received and not handled yet, with who sent them (main thread).</summary>
    public readonly Queue<(Link From, ObjectPose Pose)> CreaturePoses = new();
    public readonly Queue<(Link From, byte[] Data)> LooseFlights = new();
    private readonly List<ObjectPose> _creatureBuf = new();
    /// <summary>Set when packets from an incompatible CarrotCoop version arrive.</summary>
    public bool ForeignVersionSeen;
    /// <summary>Joiner: the host removed us.</summary>
    public bool KickedByHost;
    private readonly HashSet<object> _banned = new();
    /// <summary>"QCK0": host to a player it removed.</summary>
    public static readonly byte[] Kicked = { (byte)'Q', (byte)'C', (byte)'K', (byte)'0' };

    /// <summary>Host: remove a player, and keep them out until the game restarts.</summary>
    public void Kick(Link l)
    {
        if (Mode != NetMode.Host) return;
        _banned.Add(l.Key);
        for (int i = 0; i < 3; i++) SendTo(l.Key, Kicked); // no guarantee; told again whenever they knock
        RemoveLink(l, "removed by the host");
    }

    /// <summary>Joiner: the host said its game is full.</summary>
    public bool HostFull;

    /// <summary>A link's other game is new to us or restarted (first contact included). Args: link, isFirstContact.</summary>
    public event Action<Link, bool> LinkSessionChanged;
    /// <summary>A link was dropped (host: silent too long, so the slot is free again).</summary>
    public event Action<Link> LinkRemoved;

    protected readonly ConcurrentQueue<(object Key, byte[] Data, double Time)> Raw = new();
    private readonly Dictionary<object, Link> _byKey = new();
    private readonly byte[] _sendBuf = new byte[PlayerState.Size];
    private readonly Dictionary<object, double> _fullSent = new();

    public const double HostDropAfter = 30;  // host: a joiner silent this long is gone; free their slot

    /// <summary>"QCP0": a bare hello used to open a Steam session. Carries nothing.</summary>
    public static readonly byte[] Probe = { (byte)'Q', (byte)'C', (byte)'P', (byte)'0' };
    private const uint PingMagic = 0x30494351, PongMagic = 0x31494351; // "QCI0" / "QCI1" + our send time
    private const uint ByeMagic = 0x31455942; // "BYE1" + session: the host is leaving (HostLeave)

    /// <summary>Joiner: when the host said it's leaving (0 = it hasn't).</summary>
    public double HostSaidBye;

    /// <summary>Host: tell everyone we're leaving, straight away (not queued behind other messages).</summary>
    public void SayBye()
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(b, ByeMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), LocalSession);
        foreach (var l in Links) SendTo(l, b);
    }
    private const double PingInterval = 2;
    private double _nextPing;

    /// <summary>"QCX0": host to a would-be joiner: the game is full.</summary>
    public static readonly byte[] Full = { (byte)'Q', (byte)'C', (byte)'X', (byte)'0' };

    /// <summary>A link's display name, for transports that know it (Steam). Null otherwise.</summary>
    public virtual string NameOf(Link link) => null;
    /// <summary>Our own display name, if the transport knows it.</summary>
    public virtual string LocalName => null;
    /// <summary>Our own account id (SteamID64), if the transport knows it; 0 otherwise.</summary>
    public virtual ulong LocalId => 0;

    protected abstract void SendTo(object key, byte[] data);
    public abstract void Dispose();

    public void SendTo(Link link, byte[] data) => SendTo(link.Key, data);

    public void Broadcast(byte[] data, Link except = null)
    {
        foreach (var l in Links) if (l != except) SendTo(l.Key, data);
    }

    /// <summary>Our position, to everyone we're linked to.</summary>
    public void Send(in PlayerState s)
    {
        s.Write(_sendBuf);
        Broadcast(_sendBuf);
    }

    /// <summary>Main thread, once per frame: process everything received.</summary>
    public virtual void Tick()
    {
        while (Raw.TryDequeue(out var p)) Handle(p.Key, p.Data, p.Time);

        // Ping everyone now and then, to show each player's connection quality.
        double t = Now;
        if (t >= _nextPing)
        {
            _nextPing = t + PingInterval;
            var ping = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(ping, PingMagic);
            BinaryPrimitives.WriteDoubleLittleEndian(ping.AsSpan(4), t);
            foreach (var l in Links) if (l.RemoteSession != 0) SendTo(l.Key, ping);
        }

        if (Mode == NetMode.Host)
        {
            double now = Now;
            for (int i = Links.Count - 1; i >= 0; i--)
            {
                var l = Links[i];
                double heard = l.LastReceive > 0 ? l.LastReceive : l.Created;
                if (now - heard > HostDropAfter) RemoveLink(l);
            }
        }
    }

    public Link Find(object key) => key != null && _byKey.TryGetValue(key, out var l) ? l : null;

    /// <summary>Create (or get) the link to a known address, e.g. the host we're joining.</summary>
    public Link Connect(object key)
    {
        var l = Find(key);
        if (l != null) return l;
        l = new Link(key);
        _byKey[key] = l;
        Links.Add(l);
        return l;
    }

    protected void RemoveLink(Link l, string why = null)
    {
        Links.Remove(l);
        _byKey.Remove(l.Key);
        Plugin.Logger?.LogInfo($"Dropped {l} ({why ?? $"silent for {HostDropAfter:0} s"}); the slot is free again.");
        LinkRemoved?.Invoke(l);
    }

    /// <summary>Remove every link (switching from hosting to joining).</summary>
    protected void ClearLinks()
    {
        foreach (var l in Links.ToArray()) { Links.Remove(l); _byKey.Remove(l.Key); LinkRemoved?.Invoke(l); }
    }

    /// <summary>Whether a packet from an unknown address may open a new link.</summary>
    protected virtual bool MayCreateLink(object key) => Mode == NetMode.Host && Links.Count < MaxPlayers - 1;

    private Link LinkFor(object key, double time)
    {
        var l = Find(key);
        if (l != null) return l;
        if (_banned.Contains(key))
        {
            if (!_fullSent.TryGetValue(key, out var told) || time - told > 2) { _fullSent[key] = time; SendTo(key, Kicked); }
            return null;
        }
        if (KickedByHost) return null;
        if (!MayCreateLink(key))
        {
            // Host is full: tell them (at most once every 2 s).
            if (Mode == NetMode.Host && (!_fullSent.TryGetValue(key, out var t) || time - t > 2))
            {
                _fullSent[key] = time;
                SendTo(key, Full);
            }
            return null;
        }
        l = Connect(key);
        Plugin.Logger?.LogInfo($"New player link from {key} ({Links.Count + 1}/{MaxPlayers} players).");
        return l;
    }

    private void SawSession(Link l, uint session)
    {
        if (session == 0 || session == l.RemoteSession) return;
        bool first = l.RemoteSession == 0;
        l.RemoteSession = session;
        Reliable?.ResetLink(l, first);
        LinkSessionChanged?.Invoke(l, first);
    }

    /// <summary>Decode one packet (main thread).</summary>
    protected void Handle(object key, byte[] data, double time)
    {
        var span = data.AsSpan();
        if (PlayerState.TryRead(span, out var s))
        {
            if (s.Forwarded)
            {
                // Another joiner's position, passed on by the host. Only accept it from the host.
                var host = Find(key);
                if (Mode != NetMode.Join || host == null) return;
                host.LastReceive = time;
                if (s.Session == LocalSession) return;
            }
            else
            {
                var l = LinkFor(key, time);
                if (l == null) return;
                l.LastReceive = time;
                SawSession(l, s.Session);
                if (Mode == NetMode.Host && Links.Count > 1) Broadcast(PlayerState.AsForwarded(span), except: l);
            }
            s.RecvTime = time;
            Incoming.Enqueue(s);
            if (Incoming.Count > 512) Incoming.Dequeue();
        }
        else if (ReliableWire.TryRead(span, out var m))
        {
            var l = LinkFor(key, time);
            if (l == null) return;
            l.LastReceive = time;
            SawSession(l, m.From);
            Reliable?.Receive(l, m);
        }
        else if (ReliableWire.TryReadAck(span, out var a))
        {
            var l = Find(key);
            if (l == null) return;
            l.LastReceive = time;
            Reliable?.Ack(l, a);
        }
        else if (ObjectPose.IsPoses(span))
        {
            // Only the host runs shared objects; only accept their positions from the host.
            var host = Find(key);
            if (Mode != NetMode.Join || host == null) return;
            host.LastReceive = time;
            ObjectPoses.Clear();
            if (ObjectPose.TryDecode(span, ObjectPoses)) ObjectPosesTime = time;
        }
        else if (ObjectPose.IsCreatures(span))
        {
            var l = Find(key);
            if (l == null) return;
            l.LastReceive = time;
            _creatureBuf.Clear();
            if (ObjectPose.TryDecode(span, _creatureBuf))
                foreach (var p in _creatureBuf)
                    if (float.IsFinite(p.X + p.Y + p.Z + p.Yaw)) CreaturePoses.Enqueue((l, p));
            while (CreaturePoses.Count > 1024) CreaturePoses.Dequeue();
        }
        else if (BoxPose.IsPoses(span))
        {
            var l = Find(key);
            if (l == null) return;
            l.LastReceive = time;
            _boxBuf.Clear();
            if (BoxPose.TryDecode(span, _boxBuf))
                foreach (var p in _boxBuf) BoxPoses.Enqueue((l, p));
            while (BoxPoses.Count > 1024) BoxPoses.Dequeue();
        }
        else if (span.Length == 8 && BinaryPrimitives.ReadUInt32LittleEndian(span) == ByeMagic)
        {
            var l = Find(key);
            if (l != null && Mode == NetMode.Join && HostSaidBye == 0) HostSaidBye = time;
        }
        else if (LooseWire.IsFlight(span))
        {
            var l = Find(key);
            if (l == null) return;
            l.LastReceive = time;
            LooseFlights.Enqueue((l, data));
            while (LooseFlights.Count > 256) LooseFlights.Dequeue();
        }
        else if (span.Length == 12 && BinaryPrimitives.ReadUInt32LittleEndian(span) == PingMagic)
        {
            var l = Find(key);
            if (l == null) return;
            var pong = (byte[])data.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(pong, PongMagic);
            SendTo(key, pong);
        }
        else if (span.Length == 12 && BinaryPrimitives.ReadUInt32LittleEndian(span) == PongMagic)
        {
            var l = Find(key);
            if (l == null) return;
            double rtt = time - BinaryPrimitives.ReadDoubleLittleEndian(span[4..]);
            if (rtt >= 0 && rtt < 30) l.Rtt = l.Rtt <= 0 ? rtt : l.Rtt * 0.7 + rtt * 0.3;
        }
        else if (span.SequenceEqual(Probe)) { }
        else if (span.SequenceEqual(Kicked))
        {
            if (Mode != NetMode.Join || Find(key) == null || KickedByHost) return;
            KickedByHost = true;
            ClearLinks();
        }
        else if (span.SequenceEqual(Full))
        {
            var l = Find(key);
            if (Mode == NetMode.Join && l != null && l.RemoteSession == 0) HostFull = true;
        }
        else if (span.Length >= 2 && span[0] == (byte)'Q' && span[1] == (byte)'C')
        {
            // Starts with "QC" but isn't a format we know: the other player runs a different CarrotCoop version.
            ForeignVersionSeen = true;
        }
    }
}

/// <summary>UDP transport with a background receive thread.</summary>
internal sealed class UdpPeer : Peer
{
    private readonly Socket _socket;
    private readonly Thread _thread;
    private volatile bool _running = true;

    public UdpPeer(NetMode mode, int port, string hostAddress)
    {
        Mode = mode;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        // Stop Windows from failing the next receive with WSAECONNRESET when a send hits a closed port.
        try { _socket.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null); } catch { }

        switch (mode)
        {
            case NetMode.Echo:
                // Loopback only: no firewall prompt, and we talk to ourselves.
                _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                Connect(_socket.LocalEndPoint);
                Status = $"echo on {_socket.LocalEndPoint}";
                break;
            case NetMode.Host:
                _socket.Bind(new IPEndPoint(IPAddress.Any, port));
                Status = $"hosting on UDP port {port}";
                break;
            case NetMode.Join:
                _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                // The socket is IPv4, so pick an IPv4 address ("localhost" often resolves to ::1 first).
                var addr = Array.Find(Dns.GetHostAddresses(hostAddress), a => a.AddressFamily == AddressFamily.InterNetwork)
                           ?? throw new ArgumentException($"No IPv4 address found for '{hostAddress}'");
                var host = new IPEndPoint(addr, port);
                Connect(host);
                Status = $"joining {host}";
                break;
            default:
                throw new ArgumentException($"UDP transport doesn't support {mode} mode");
        }

        _thread = new Thread(ReceiveLoop) { IsBackground = true, Name = "CarrotCoop UDP" };
        _thread.Start();
    }

    // Echo talks to its own address, which isn't a new player.
    protected override bool MayCreateLink(object key) => Mode != NetMode.Echo && base.MayCreateLink(key);

    private void ReceiveLoop()
    {
        var buf = new byte[2048];
        while (_running)
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int n;
            try { n = _socket.ReceiveFrom(buf, ref from); }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            if (n < 4 || buf[0] != (byte)'Q' || buf[1] != (byte)'C') continue;
            Raw.Enqueue((from, buf.AsSpan(0, n).ToArray(), Now));
        }
    }

    protected override void SendTo(object key, byte[] data)
    {
        try { _socket.SendTo(data, (EndPoint)key); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public override void Dispose()
    {
        _running = false;
        _socket.Dispose();
    }
}

/// <summary>
/// The text Steam hands to a friend's game when they pick "Join Game" on you: "+carrotcoop_join &lt;SteamID64&gt;".
/// </summary>
internal static class JoinString
{
    private const string Marker = "carrotcoop_join";
    private const ulong MinSteamId = 76561197960265728UL; // individual accounts start here

    public static string Make(ulong steamId) => $"+{Marker} {steamId}";

    /// <summary>Find a join request anywhere in a command line or connect string. 0 if there is none.</summary>
    public static ulong Parse(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        int i = s.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return 0;
        i += Marker.Length;
        while (i < s.Length && (s[i] == ' ' || s[i] == '=' || s[i] == ':' || s[i] == '_' || s[i] == '"')) i++;
        int start = i;
        while (i < s.Length && char.IsDigit(s[i])) i++;
        return TryParseSteamId(s.Substring(start, i - start), out var id) ? id : 0;
    }

    public static bool TryParseSteamId(string s, out ulong id) =>
        ulong.TryParse(s, out id) && id >= MinSteamId && id < MinSteamId + (1UL << 32);
}
