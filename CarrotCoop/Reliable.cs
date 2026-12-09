using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace CarrotCoop;

/// <summary>Message types carried over the reliable channel.</summary>
internal enum MsgType : byte
{
    Harvest = 1,        // HarvestMsg (relayed by the host to the other joiners)
    StatDelta = 2,      // joiner -> host: a shared counter (coins, keys, ...) changed by some amount
    UpgradeLevel = 3,   // an upgrade reached a level (relayed)
    Hello = 4,          // "I'm here, send me the shared state" (joiner -> host)
    Snapshot = 5,       // upgrade levels for a new joiner (host -> joiner)
    Unlock = 6,         // a world object was unlocked/opened/purchased (relayed)
    UnlockSnapshot = 7, // part of the host's list of unlocks (host -> joiner)
    HarvestSnapshot = 8,// part of the host's collected-carrot set (host -> joiner)
    StatSync = 9,       // host -> joiner: the team wallet, and which of that joiner's deltas it includes
    PlayerInfo = 10,    // a player's session and name (relayed)
    PlayerLeft = 11,    // host -> joiners: a player left (session)
    Ping = 12,          // "look here": a player's marker (session, position) (relayed)
    BoxSync = 13,       // joiner -> host: send me all carrot boxes (payload 1 = "I'm starting over, take mine back")
    BoxState = 14,      // host -> joiners: boxes as they are now (one that changed, or a part of the full list)
    BoxNew = 15,        // joiner -> host: my game made a box
    BoxClaim = 16,      // joiner -> host: may I pick this box up?
    BoxGrant = 17,      // host -> joiner: yes, it's yours
    BoxAction = 18,     // joiner -> host: I carried, threw, let go of or sold my box
    BoxGone = 19,       // host -> joiners: a box is gone (sold)
    CreatureSync = 20,  // joiner -> host: send me all creatures
    CreatureList = 21,  // host -> joiners: part of the full list
    CreatureClaim = 22, // joiner -> host: I woke it (1 = I hit it), so my game should run it
    CreatureRelease = 23, // joiner -> host: it calmed down, here
    CreatureOwner = 24, // host -> joiners: whose game runs it now (0 = asleep), and where it is
    CreatureGone = 25,  // either way: killed, caught or (1) exploded; the host passes it on
    FieldSync = 26,     // joiner -> host: send me all field counts
    FieldSold = 27,     // joiner -> host: sold this many of each field's carrots
    FieldTotals = 28,   // host -> joiner: the team's totals, and which of its messages they include
    WorldPart = 29,     // a door, elevator, collectable... changed (relayed)
    WorldPartSync = 30, // joiner -> host: send me all of those
    WorldPartList = 31, // host -> joiner: part of that list
    RobotCarry = 32,    // joiner -> host: I picked this robot up
    RobotPlace = 33,    // joiner -> host: I put it down here
    RobotDeny = 34,     // host -> joiner: you can't have that robot
    PlayerLook = 35,    // the tool a player holds (relayed)
    Chat = 36,          // a quick chat phrase (relayed)
    Version = 37,       // each player's CarrotCoop version, to whoever they link to
    BoxPush = 38,       // joiner -> host: I'm walking into this free box (push it like the game would)
    TutorialRecord = 39, // tutorial objectives someone made progress on (relayed)
    LooseLanded = 40,   // loose carrots that landed (or moved) in someone's game; the host passes them on
    LooseGone = 41,     // loose carrots someone took; the host decides who was first and passes them on
    LooseRefund = 42,   // host -> joiner: you also took carrots someone else got first, give that many back
    LooseSync = 43,     // joiner -> host: send me the loose carrots lying in your world
    PullProgress = 44,  // how far planted carrots near a player have been pulled (relayed)
    Achievement = 45,   // a Steam achievement someone got, or progress towards one (relayed)
    ReplantRequest = 46, // joiner -> host: I pulled the replant lever
    Replanted = 47,     // host -> everyone: these carrots were planted again (and who pulled the lever)
    InventoryReport = 48, // joiner -> host: carrots I carry, per field (so the lever doesn't think they're lost)
    RobotInteract = 49, // joiner -> host: I petted / woke this robot
    RobotPropeller = 50, // joiner -> host: I put a propeller on this robot
    BeaconPlace = 51,   // someone placed the robot beacon here (relayed): one team beacon
    StatsReport = 52,   // joiner -> host: my statistics while playing together
    StatsTable = 53,    // host -> everyone: everyone's statistics
    KeyTaken = 54,      // someone picked up the loose key lying here (relayed)
    SafeCode = 55,      // host -> everyone: the world's safe code and the sell points showing its clues
    HarvestLost = 56,   // host -> joiner: another player picked that planted carrot first; give yours back
    TutorialState = 57, // host -> everyone: the host's whole tutorial progress (joiners take it as theirs)
    CreatureState = 58, // whoever runs an awake creature: its health (and an explosive carrot's fuse); the host passes it on
    CreatureScream = 59, // a mandragora someone runs screamed (woke up); the host passes it on
    UpgradeSync = 60,   // host -> joiner: every upgrade's level; the joiner's become exactly these
    UpgradeGroups = 61, // which upgrade groups the sell points offer (first sell point bought, fountain drunk); host keeps the team's
    LooseTakenBy = 62,  // which player took these loose carrots (so they fly into them); the host passes on the ones it gave them
    TextChat = 63,      // a typed chat message: session, then the text (relayed)
    LogShare = 64,      // joiner -> host: a compressed slice of the joiner's BepInEx log (testing aid)
    LooseTakenByRobot = 65, // host -> everyone: which robot collected these loose carrots (so they fly into it)
    GrenadeShot = 66,   // a grenade someone fired, went off or sank (relayed): a picture only
    SaleCarrots = 67,   // carrots someone's sell point flew in (a sale), so everyone sees it (relayed): a picture only
    RobotLook = 68,     // host -> everyone: how its robots look (animator, face, boxes held, dust, flight, carrots inside)
}

/// <summary>Wire format for reliable messages and their acknowledgements.</summary>
internal static class ReliableWire
{
    private const uint Magic = 0x32524351;    // "QCR2" (QCR1 = mod 0.4-0.7, two players only)
    private const uint AckMagic = 0x33414351; // "QCA3"
    public const int HeaderSize = 4 * 6 + 1;
    public const int AckSize = 4 * 5;

    public struct Message
    {
        public uint From;     // sender's session
        public uint To;       // receiver's session as the sender knows it (stale messages for a restarted game are dropped)
        public uint Epoch;    // sender's numbering for this link; changes when the sender starts numbering over
        public uint Base;     // lowest id the sender is still trying to deliver (everything below is done or abandoned)
        public uint Id;
        public MsgType Type;
        public byte[] Payload;
    }

    public struct Ack
    {
        public uint Acker;    // receiver's session
        public uint To;       // original sender's session
        public uint Epoch;
        public uint Id;
    }

    public static byte[] Encode(in Message m)
    {
        var b = new byte[HeaderSize + m.Payload.Length];
        var s = b.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], m.From);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], m.To);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], m.Epoch);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], m.Base);
        BinaryPrimitives.WriteUInt32LittleEndian(s[20..], m.Id);
        b[24] = (byte)m.Type;
        m.Payload.CopyTo(s[HeaderSize..]);
        return b;
    }

    public static bool TryRead(ReadOnlySpan<byte> b, out Message m)
    {
        m = default;
        if (b.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(b) != Magic) return false;
        m.From = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
        m.To = BinaryPrimitives.ReadUInt32LittleEndian(b[8..]);
        m.Epoch = BinaryPrimitives.ReadUInt32LittleEndian(b[12..]);
        m.Base = BinaryPrimitives.ReadUInt32LittleEndian(b[16..]);
        m.Id = BinaryPrimitives.ReadUInt32LittleEndian(b[20..]);
        m.Type = (MsgType)b[24];
        m.Payload = b[HeaderSize..].ToArray();
        return true;
    }

    public static byte[] EncodeAck(in Ack a)
    {
        var b = new byte[AckSize];
        var s = b.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, AckMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], a.Acker);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], a.To);
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], a.Epoch);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], a.Id);
        return b;
    }

    public static bool TryReadAck(ReadOnlySpan<byte> b, out Ack a)
    {
        a = default;
        if (b.Length < AckSize || BinaryPrimitives.ReadUInt32LittleEndian(b) != AckMagic) return false;
        a.Acker = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
        a.To = BinaryPrimitives.ReadUInt32LittleEndian(b[8..]);
        a.Epoch = BinaryPrimitives.ReadUInt32LittleEndian(b[12..]);
        a.Id = BinaryPrimitives.ReadUInt32LittleEndian(b[16..]);
        return true;
    }
}

/// <summary>
/// Delivers each message exactly once and in order, per link: resends until acknowledged, drops duplicates, and
/// holds back early arrivals until the gap before them is filled. On the host, shared game events from one joiner
/// are passed on to the other joiners automatically.
/// Main thread only.
/// </summary>
internal sealed class ReliableChannel
{
    public const double ResendInterval = 0.3;
    public const int MaxTries = 200; // ~60 s, enough to ride out a short disconnect
    private const int MaxEarly = 4096;

    internal struct Pending
    {
        public MsgType Type;
        public byte[] Payload;
        public double Next;
        public int Tries;
    }

    public readonly uint Session;
    private readonly Peer _net;
    private readonly Dictionary<MsgType, Action<byte[]>> _handlers = new();

    /// <summary>Called when a message gives up (never acknowledged). For logging.</summary>
    public Action<MsgType, uint> OnGiveUp;
    /// <summary>A link's sender abandoned messages we never got (a long outage): our copy of the shared state may be stale.</summary>
    public Action<Link> OnGap;

    /// <summary>The link whose message is being handled right now (null outside handlers).</summary>
    public Link From { get; private set; }

    /// <summary>Set by a handler (host) to not pass the message being handled on to the others.</summary>
    public bool Veto { get; set; }

    public ReliableChannel(Peer net, uint session = 0)
    {
        Session = session != 0 ? session : (uint)Random.Shared.Next(1, int.MaxValue);
        _net = net;
        net.Reliable = this;
        net.LocalSession = Session;
    }

    /// <summary>Shared game events: the host passes these on from one joiner to all the others.</summary>
    public static bool IsRelayed(MsgType t) =>
        t is MsgType.Harvest or MsgType.UpgradeLevel or MsgType.Unlock or MsgType.PlayerInfo or MsgType.Ping
            or MsgType.WorldPart or MsgType.PlayerLook or MsgType.Chat or MsgType.TutorialRecord or MsgType.PullProgress or MsgType.Achievement or MsgType.BeaconPlace or MsgType.KeyTaken
            or MsgType.TextChat or MsgType.GrenadeShot or MsgType.SaleCarrots;

    public int PendingCount => _net.Links.Sum(l => l.Unacked.Count);
    public int PendingTo(Link l) => l.Unacked.Count;

    /// <summary>Add a handler. Several features can listen to the same type (e.g. Hello).</summary>
    public void On(MsgType type, Action<byte[]> handler) =>
        _handlers[type] = _handlers.TryGetValue(type, out var h) ? h + handler : handler;

    /// <summary>To everyone we're linked to (a joiner: the host). Returns the id used on the last link.</summary>
    public uint Send(MsgType type, ReadOnlySpan<byte> payload) => Broadcast(type, payload, null);

    public uint Broadcast(MsgType type, ReadOnlySpan<byte> payload, Link except)
    {
        uint id = 0;
        var p = payload.ToArray();
        foreach (var l in _net.Links) if (l != except) id = SendTo(l, type, p);
        return id;
    }

    /// <summary>Answer the player whose message is being handled.</summary>
    public uint Reply(MsgType type, ReadOnlySpan<byte> payload) => From != null ? SendTo(From, type, payload.ToArray()) : 0;

    public uint SendTo(Link l, MsgType type, byte[] payload)
    {
        uint id = ++l.NextOutId;
        var e = new Pending { Type = type, Payload = payload, Next = 0, Tries = 0 };
        // Not sent until we know the other game's session (its first packet tells us); queued meanwhile.
        if (l.RemoteSession != 0) Transmit(l, id, ref e, Peer.Now);
        l.Unacked[id] = e;
        return id;
    }

    private void Transmit(Link l, uint id, ref Pending e, double now)
    {
        uint baseId = l.Unacked.Count > 0 ? Math.Min(l.Unacked.Keys.First(), id) : id;
        var msg = new ReliableWire.Message
        {
            From = Session, To = l.RemoteSession, Epoch = l.OutEpoch, Base = baseId, Id = id,
            Type = e.Type, Payload = e.Payload,
        };
        _net.SendTo(l, ReliableWire.Encode(msg));
        e.Next = now + ResendInterval;
        e.Tries++;
    }

    /// <summary>The other game behind a link is new or restarted (called by the Peer).</summary>
    public void ResetLink(Link l, bool firstContact)
    {
        l.InEpoch = 0;
        l.NextExpected = 1;
        l.Early.Clear();
        if (!firstContact)
        {
            // Everything we were sending was meant for the old game: start over.
            l.Unacked.Clear();
            l.NextOutId = 0;
            l.OutEpoch = Link.NewEpoch();
        }
    }

    /// <summary>Resend what hasn't been acknowledged.</summary>
    public void Tick()
    {
        double now = Peer.Now;
        foreach (var l in _net.Links)
        {
            if (l.RemoteSession == 0 || l.Unacked.Count == 0) continue;
            List<uint> drop = null;
            foreach (var id in l.Unacked.Keys.ToList())
            {
                var e = l.Unacked[id];
                if (now < e.Next) continue;
                if (e.Tries >= MaxTries) { (drop ??= new()).Add(id); continue; }
                Transmit(l, id, ref e, now);
                l.Unacked[id] = e;
            }
            if (drop != null)
                foreach (var id in drop) { var t = l.Unacked[id].Type; l.Unacked.Remove(id); OnGiveUp?.Invoke(t, id); }
        }
    }

    public void Ack(Link l, in ReliableWire.Ack a)
    {
        if (a.To != Session || a.Epoch != l.OutEpoch || a.Acker != l.RemoteSession) return; // stale
        l.Unacked.Remove(a.Id);
    }

    public void Receive(Link l, ReliableWire.Message m)
    {
        if (m.To != Session) return; // meant for a previous launch of this game
        // Ack even duplicates: the first ack may have been lost.
        _net.SendTo(l, ReliableWire.EncodeAck(new ReliableWire.Ack { Acker = Session, To = m.From, Epoch = m.Epoch, Id = m.Id }));

        if (m.Epoch != l.InEpoch)
        {
            // The sender started numbering over for us (first contact, or it reset the link).
            l.InEpoch = m.Epoch;
            l.NextExpected = Math.Max(1, m.Base);
            l.Early.Clear();
        }
        else if (m.Base > l.NextExpected)
        {
            // The sender gave up on messages we never received: skip the gap rather than wait forever.
            Plugin.Logger?.LogWarning($"Missed {m.Base - l.NextExpected} message(s) from {l} during an outage.");
            l.NextExpected = m.Base;
            foreach (var k in l.Early.Keys.Where(k => k < m.Base).ToList()) l.Early.Remove(k);
            OnGap?.Invoke(l);
            DeliverReady(l);
        }

        if (m.Id < l.NextExpected) return;                                    // duplicate
        if (m.Id > l.NextExpected) { if (l.Early.Count < MaxEarly) l.Early[m.Id] = m; return; } // wait for the gap
        // Count it as delivered before its handler runs, so a reply sent from the handler (e.g. a wallet update
        // with "applied up to") already includes it.
        l.NextExpected++;
        Deliver(l, m);
        DeliverReady(l);
    }

    private void DeliverReady(Link l)
    {
        while (l.Early.Remove(l.NextExpected, out var next))
        {
            l.NextExpected++;
            Deliver(l, next);
        }
    }

    private void Deliver(Link l, in ReliableWire.Message m)
    {
        From = l;
        Veto = false;
        try
        {
            if (_handlers.TryGetValue(m.Type, out var h)) h(m.Payload);
            if (_net.Mode == NetMode.Host && IsRelayed(m.Type) && !Veto) Broadcast(m.Type, m.Payload, except: l);
        }
        catch (Exception e) { Plugin.Logger?.LogError($"Error handling {m.Type} from {l}: {e}"); }
        finally { From = null; }
    }
}
