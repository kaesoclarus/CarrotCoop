using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BepInEx.Logging;
using CarrotCoop;

namespace CarrotCoop
{
    // Stand-in for the real plugin class: the network code only needs the logger.
    internal static class Plugin
    {
        internal static ManualLogSource Logger = new("test");
    }

    /// <summary>In-memory transport for deterministic tests: random delay (so packets reorder), optional loss, blocking.</summary>
    internal sealed class MemPeer : Peer
    {
        public static readonly Dictionary<string, MemPeer> Registry = new();
        public static readonly List<(double At, string To, string From, byte[] Data)> Wire = new();
        public static Random Rng = new(1);
        public static double Drop, MaxDelay = 0.05;
        public static Func<string, string, bool> Block = (_, _) => false;

        public readonly string Addr;

        public MemPeer(string addr, NetMode mode, int maxPlayers = 4)
        {
            Addr = addr;
            Mode = mode;
            MaxPlayers = maxPlayers;
            Registry[addr] = this;
        }

        protected override void SendTo(object key, byte[] data)
        {
            var to = (string)key;
            if (Block(Addr, to) || Rng.NextDouble() < Drop) return;
            Wire.Add((Now + Rng.NextDouble() * MaxDelay, to, Addr, (byte[])data.Clone()));
        }

        public static void Deliver()
        {
            double now = Now;
            var due = Wire.Where(w => w.At <= now).OrderBy(w => w.At).ToList();
            Wire.RemoveAll(w => w.At <= now);
            foreach (var w in due)
                if (Registry.TryGetValue(w.To, out var p)) p.Handle(w.From, w.Data, now);
        }

        public static void Reset()
        {
            Registry.Clear();
            Wire.Clear();
            Rng = new Random(1);
            Drop = 0;
            MaxDelay = 0.05;
            Block = (_, _) => false;
        }

        public override void Dispose() { }
    }
}

internal static class Program
{
    private static int _failures;

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}");
        if (!ok) _failures++;
    }

    private static bool WaitFor(Func<bool> cond, int ms = 2000)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) { if (cond()) return true; Thread.Sleep(10); }
        return cond();
    }

    private static int Main()
    {
        Encoding();
        StarNetwork();
        WalletRules();
        WalletSimulation();
        BoxRules();
        BoxSimulation();
        CreatureRules();
        LooseCarrots();
        FieldCounts();
        Smoothness();
        Kicking();
        RealUdp();
        JoinStrings();
        Console.WriteLine(_failures == 0 ? "\nAll tests passed." : $"\n{_failures} test(s) failed.");
        return _failures == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------------------------------------------------

    private static readonly PlayerState Ps = new() { Session = 0xBEEF, Seq = 7, SentTime = 12.5, Px = 1, Py = 2, Pz = 3, Vx = -1, Vy = 0.5f, Vz = 9, Yaw = 183.9f, Pitch = -20 };

    private static void Encoding()
    {
        Console.WriteLine("-- Encoding");
        var buf = new byte[PlayerState.Size];
        Ps.Write(buf);
        Check(PlayerState.TryRead(buf, out var ps2) && ps2.Seq == 7 && ps2.SentTime == 12.5 && ps2.Pz == 3 && ps2.Vz == 9 &&
              ps2.Yaw == 183.9f && ps2.Pitch == -20 && ps2.Session == 0xBEEF && !ps2.Forwarded, "PlayerState encodes and decodes");
        Check(PlayerState.TryRead(PlayerState.AsForwarded(buf), out var fw) && fw.Forwarded && fw.Session == 0xBEEF && fw.Px == 1,
              "Forwarded PlayerState keeps the original player's data");
        var acting = Ps; acting.Action = 3;
        var abuf = new byte[PlayerState.Size];
        acting.Write(abuf);
        Check(PlayerState.TryRead(abuf, out var ac) && ac.Action == 3 && PlayerState.TryRead(PlayerState.AsForwarded(abuf), out var acf) && acf.Action == 3,
              "PlayerState carries what the player is doing with their tool (forwarded too)");
        Check(PlayerState.TryRead(abuf.AsSpan(0, PlayerState.Size - 1), out var old) && old.Action == 0 && old.Session == 0xBEEF &&
              PlayerState.TryRead(PlayerState.AsForwarded(abuf.AsSpan(0, PlayerState.Size - 1)), out _),
              "PlayerState from an older mod (no action byte) still reads");

        var hm = new HarvestMsg { ManagerKey = -123456, ChunkX = -3, ChunkY = 17, PersistentId = 98765, Px = 1.5f, Py = -2, Pz = 300 };
        var hb = hm.Encode();
        Check(HarvestMsg.TryDecode(hb, out var hm2) && hm2.ManagerKey == -123456 && hm2.ChunkX == -3 && hm2.ChunkY == 17 && hm2.PersistentId == 98765 && hm2.Pz == 300,
              "HarvestMsg encodes and decodes");
        var hs = new HarvestMsg { ManagerKey = 5, PersistentId = 6, Session = 0xCAFE }.Encode();
        Check(HarvestMsg.TryDecode(hs, out var hs2) && hs2.Session == 0xCAFE && HarvestMsg.TryDecode(hs.AsSpan(0, HarvestMsg.Size), out var hs3) && hs3.Session == 0 && hs3.PersistentId == 6,
              "HarvestMsg carries the puller's session, and reads an older mod's message without it");

        var msg = new ReliableWire.Message { From = 1, To = 2, Epoch = 3, Base = 4, Id = 42, Type = MsgType.Harvest, Payload = hb };
        var rb = ReliableWire.Encode(msg);
        Check(ReliableWire.TryRead(rb, out var rm) && rm.From == 1 && rm.To == 2 && rm.Epoch == 3 && rm.Base == 4 && rm.Id == 42 &&
              rm.Type == MsgType.Harvest && rm.Payload.Length == hb.Length, "Reliable message encodes and decodes");
        var ab = ReliableWire.EncodeAck(new ReliableWire.Ack { Acker = 9, To = 8, Epoch = 7, Id = 6 });
        Check(ReliableWire.TryReadAck(ab, out var a) && a.Acker == 9 && a.To == 8 && a.Epoch == 7 && a.Id == 6, "Ack encodes and decodes");

        var poses = new List<ObjectPose> { new() { Id = -5, X = 1, Y = 2, Z = 3, Yaw = 90, Flags = 1 }, new() { Id = 77, X = -4 } };
        var pb = ObjectPose.Encode(poses);
        var back = new List<ObjectPose>();
        Check(ObjectPose.TryDecode(pb, back) && back.Count == 2 && back[0].Id == -5 && back[0].Yaw == 90 && back[0].Flags == 1 && back[1].X == -4,
              "Robot positions encode and decode");
        Check(!ObjectPose.IsPoses(buf) && !PlayerState.TryRead(pb, out _) && !ReliableWire.TryRead(pb, out _), "Robot positions aren't confused with other packets");

        Check(!ReliableWire.TryRead(buf, out _) && !ReliableWire.TryReadAck(buf, out _), "PlayerState isn't read as reliable/ack");
        Check(!PlayerState.TryRead(rb, out _) && !ReliableWire.TryReadAck(rb, out _), "Reliable message isn't read as player state/ack");
        Check(!PlayerState.TryRead(new byte[3], out _) && !ReliableWire.TryRead(new byte[3], out _), "Short packets are rejected");
    }

    // ---------------------------------------------------------------------------------------------------------

    private sealed class Node
    {
        public MemPeer Net;
        public ReliableChannel Ch;
        public readonly List<(MsgType Type, byte[] P, Link From)> Got = new();
        public uint Seq;
        public string Name => Net.Addr;

        public Node(string addr, NetMode mode, uint session, int max = 4)
        {
            Net = new MemPeer(addr, mode, max);
            Ch = new ReliableChannel(Net, session);
            foreach (MsgType t in Enum.GetValues(typeof(MsgType)))
            {
                var type = t;
                Ch.On(type, p => Got.Add((type, p, Ch.From)));
            }
        }

        public void SendPosition() => Net.Send(new PlayerState { Session = Ch.Session, Seq = ++Seq, SentTime = Peer.Now });
        public int Count(MsgType t) => Got.Count(g => g.Type == t);
    }

    private static void Step(IEnumerable<Node> nodes, double dt = 0.05, bool positions = true)
    {
        Peer.TestTime += dt;
        var list = nodes.ToList();
        if (positions) foreach (var n in list) n.SendPosition();
        MemPeer.Deliver();
        foreach (var n in list) { n.Net.Tick(); n.Ch.Tick(); }
    }

    private static void Run(IEnumerable<Node> nodes, double seconds, double dt = 0.05)
    {
        var list = nodes.ToList();
        for (double t = 0; t < seconds; t += dt) Step(list, dt);
    }

    private static void StarNetwork()
    {
        Console.WriteLine("-- Host with three joiners (simulated network)");
        MemPeer.Reset();
        Peer.TestTime = 1000;
        var host = new Node("H", NetMode.Host, 100);
        var j = new[] { new Node("J1", NetMode.Join, 101), new Node("J2", NetMode.Join, 102), new Node("J3", NetMode.Join, 103) };
        foreach (var n in j) n.Net.Connect("H");
        var all = new List<Node> { host }; all.AddRange(j);
        Run(all, 1);

        Check(host.Net.Links.Count == 3 && host.Net.Links.All(l => l.RemoteSession != 0), "Host has a link to each of the three joiners");

        // Positions: every joiner sees the host and the two other joiners, never itself.
        foreach (var n in j) n.Net.Incoming.Clear();
        Run(all, 0.5);
        bool seesOthers = j.All(n =>
        {
            var sessions = n.Net.Incoming.Select(s => s.Session).ToHashSet();
            return sessions.SetEquals(all.Where(o => o != n).Select(o => o.Ch.Session));
        });
        Check(seesOthers, "Each joiner gets positions from the host and both other joiners (relayed), never its own");

        // A shared event from one joiner reaches the host and the other joiners once each, and doesn't bounce back.
        j[0].Ch.Send(MsgType.Harvest, new byte[] { 1, 2, 3 });
        Run(all, 1);
        Check(host.Count(MsgType.Harvest) == 1 && j[1].Count(MsgType.Harvest) == 1 && j[2].Count(MsgType.Harvest) == 1 && j[0].Count(MsgType.Harvest) == 0,
              "Joiner's harvest reaches host and other joiners once each, not itself");

        // A ping marker from one joiner reaches everyone else too.
        j[2].Ch.Send(MsgType.Ping, new byte[16]);
        Run(all, 1);
        Check(host.Count(MsgType.Ping) == 1 && j[0].Count(MsgType.Ping) == 1 && j[1].Count(MsgType.Ping) == 1 && j[2].Count(MsgType.Ping) == 0,
              "A ping marker reaches the host and the other joiners");

        // A joiner-only message (StatDelta) goes to the host and is NOT relayed.
        j[1].Ch.Send(MsgType.StatDelta, new byte[24]);
        Run(all, 1);
        Check(host.Count(MsgType.StatDelta) == 1 && j[0].Count(MsgType.StatDelta) == 0 && j[2].Count(MsgType.StatDelta) == 0,
              "Wallet changes go to the host only");

        // Host broadcast reaches everyone.
        host.Ch.Send(MsgType.Unlock, new byte[] { 9 });
        Run(all, 1);
        Check(j.All(n => n.Count(MsgType.Unlock) == 1), "Host's unlock reaches all three joiners");

        // Robot positions: only the host's are accepted, by joiners.
        host.Net.Broadcast(ObjectPose.Encode(new List<ObjectPose> { new() { Id = 42, X = 10 } }));
        j[0].Net.Broadcast(ObjectPose.Encode(new List<ObjectPose> { new() { Id = 43, X = 20 } })); // a joiner can't move robots
        Run(all, 0.5);
        Check(j.All(n => n.Net.ObjectPoses.Count == 1 && n.Net.ObjectPoses[0].Id == 42) && host.Net.ObjectPoses.Count == 0 && !host.Net.ForeignVersionSeen,
              "Joiners get the host's robot positions; the host ignores a joiner's");

        // In-order delivery through 30% loss and heavy reordering.
        MemPeer.Drop = 0.3; MemPeer.MaxDelay = 0.4;
        for (int i = 1; i <= 200; i++) j[2].Ch.Send(MsgType.UpgradeLevel, BitConverter.GetBytes(i));
        Run(all, 20);
        var order = host.Got.Where(g => g.Type == MsgType.UpgradeLevel && g.P.Length == 4).Select(g => BitConverter.ToInt32(g.P, 0)).ToList();
        Check(order.SequenceEqual(Enumerable.Range(1, 200)), $"200 messages arrive exactly once and in order despite loss and reordering ({order.Count} got)");
        var relayed = j[0].Got.Where(g => g.Type == MsgType.UpgradeLevel && g.P.Length == 4).Select(g => BitConverter.ToInt32(g.P, 0)).ToList();
        Check(relayed.SequenceEqual(Enumerable.Range(1, 200)), "...and are relayed to another joiner in the same order");
        Check(j[2].Ch.PendingCount == 0, "Everything was acknowledged");
        MemPeer.Drop = 0; MemPeer.MaxDelay = 0.05;

        // Joiner-specific replies reach only that joiner.
        host.Got.Clear();
        j[1].Ch.Send(MsgType.Hello, new byte[] { 7 });
        Run(all, 0.5);
        var helloFrom = host.Got.First(g => g.Type == MsgType.Hello).From;
        Check(helloFrom != null && helloFrom.RemoteSession == 102, "Handlers know which joiner a message came from");
        host.Ch.SendTo(helloFrom, MsgType.Snapshot, new byte[] { 1 });
        Run(all, 0.5);
        Check(j[1].Count(MsgType.Snapshot) == 1 && j[0].Count(MsgType.Snapshot) == 0 && j[2].Count(MsgType.Snapshot) == 0, "A reply goes to that joiner only");

        // A fifth player is turned away and told the game is full.
        var j4 = new Node("J4", NetMode.Join, 104);
        j4.Net.Connect("H");
        all.Add(j4);
        Run(all, 1);
        Check(host.Net.Links.Count == 3 && j4.Net.HostFull, "A fifth player is refused (MaxPlayers 4) and told the game is full");
        all.Remove(j4); MemPeer.Registry.Remove("J4");

        // A joiner's game restarts (new session at the same address): the link starts over cleanly.
        var oldJ2 = j[1];
        int restarts = 0;
        host.Net.LinkSessionChanged += (l, first) => { if (!first) restarts++; };
        j[1] = new Node("J2", NetMode.Join, 202);
        j[1].Net.Connect("H");
        all[all.IndexOf(oldJ2)] = j[1];
        Run(all, 1);
        j[1].Ch.Send(MsgType.Harvest, new byte[] { 4 });
        host.Ch.Send(MsgType.Unlock, new byte[] { 5 });
        Run(all, 1);
        Check(restarts == 1 && host.Got.Count(g => g.Type == MsgType.Harvest && g.P[0] == 4) == 1 && j[1].Count(MsgType.Unlock) == 1,
              "A restarted joiner is recognised and messages flow both ways again");

        // Long outage host -> J3 (> 60 s of resends): J3 skips the lost messages instead of waiting forever.
        bool gap = false;
        j[2].Ch.OnGap = _ => gap = true;
        MemPeer.Block = (from, to) => from == "H" && to == "J3";
        for (int i = 0; i < 3; i++) host.Ch.Send(MsgType.Unlock, new byte[] { 50 });
        Run(all, 130, 0.25); // resends give up after 200 tries
        MemPeer.Block = (_, _) => false;
        host.Ch.Send(MsgType.Unlock, new byte[] { 51 });
        Run(all, 2);
        Check(gap && j[2].Got.Any(g => g.Type == MsgType.Unlock && g.P[0] == 51), "After a long outage the joiner skips the lost messages and carries on");

        // Host drops a joiner that's been silent for 30 s, freeing the slot.
        var quiet = new List<Node>(all.Where(n => n.Name != "J1"));
        for (double t = 0; t < 32; t += 0.25) { Peer.TestTime += 0.25; foreach (var n in quiet) n.SendPosition(); MemPeer.Deliver(); foreach (var n in all) { n.Net.Tick(); n.Ch.Tick(); } }
        Check(host.Net.Links.Count == 2 && host.Net.Find("J1") == null, "Host frees the slot of a joiner that went silent");

        Peer.TestTime = null;
    }

    // ---------------------------------------------------------------------------------------------------------

    /// <summary>Plays back 20 updates a second over a connection; returns the final delay and how often playback
    /// ran past the newest update it had (each such frame is a visible hitch).</summary>
    private static (double Delay, double Starved) Playback(double jitter, double loss, int seed)
    {
        var rng = new Random(seed);
        var sm = new Smoothing();
        var arrivals = new List<(double Arrive, double Sent)>();
        for (int i = 0; i < 1200; i++) // 60 s
        {
            double sent = i * 0.05;
            if (rng.NextDouble() < loss) continue;
            arrivals.Add((1000 + sent + 0.08 + rng.NextDouble() * jitter, sent)); // other clock, 80 ms away
        }
        arrivals.Sort();
        int next = 0, starved = 0, frames = 0;
        double newest = double.NegativeInfinity;
        for (double now = 1000; now < 1060; now += 1.0 / 60)
        {
            while (next < arrivals.Count && arrivals[next].Arrive <= now)
            {
                sm.Add(arrivals[next].Sent, arrivals[next].Arrive);
                newest = Math.Max(newest, arrivals[next].Sent);
                next++;
            }
            sm.Step(1.0 / 60);
            if (now < 1020) continue; // let it settle
            frames++;
            if (now - sm.Offset - sm.Delay > newest) starved++;
        }
        return (sm.Delay, (double)starved / frames);
    }

    private static void Smoothness()
    {
        Console.WriteLine("-- Smoothing other players' movement");
        var steady = Playback(0.005, 0, 1);
        Check(steady.Delay < 0.11 && steady.Starved < 0.01, $"Steady connection: shown {steady.Delay * 1000:0} ms behind, hitches {steady.Starved:P1}");
        var rough = Playback(0.15, 0.1, 2);
        Check(rough.Delay > 0.15 && rough.Delay <= Smoothing.Max && rough.Starved < 0.03,
            $"Jitter up to 150 ms and 10% loss: waits longer ({rough.Delay * 1000:0} ms), hitches {rough.Starved:P1}");
    }

    private static void LooseCarrots()
    {
        Console.WriteLine("-- Loose carrots");
        var recs = Enumerable.Range(0, 70).Select(i => new LooseRec
        {
            Id = 100000 + i, Field = (short)(i % 7), X = i * 1.5f, Y = -3.25f, Z = 1000.125f + i,
            Qx = 0.1f, Qy = -0.7f, Qz = 0.2f, Qw = 0.67f, Scale = 1.234f,
        }).ToList();
        var packets = LooseWire.EncodeLanded(42, recs);
        Check(packets.Count > 1 && packets.All(p => p.Length <= LooseWire.MaxBytes), $"70 landed carrots split into {packets.Count} packets that fit");
        var back = new List<LooseRec>();
        foreach (var p in packets)
            if (LooseWire.TryDecodeLanded(p, out var key, out var part) && key == 42) back.AddRange(part);
        bool same = back.Count == recs.Count && back.Zip(recs).All(t =>
            t.First.Id == t.Second.Id && t.First.Field == t.Second.Field && t.First.X == t.Second.X && t.First.Z == t.Second.Z &&
            Math.Abs(t.First.Qy - t.Second.Qy) < 0.001f && Math.Abs(t.First.Scale - t.Second.Scale) < 0.001f);
        Check(same, "Landed carrots round-trip (position exact, rotation and size close)");
        Check(!LooseWire.TryDecodeLanded(packets[0][..^3], out _, out _), "A cut-off landed packet is rejected");

        var ids = Enumerable.Range(5, 500).ToList();
        var idPackets = LooseWire.EncodeIds(-7, ids);
        var idsBack = new List<int>();
        foreach (var p in idPackets) if (LooseWire.TryDecodeIds(p, out var key, out var part) && key == -7) idsBack.AddRange(part);
        Check(idPackets.All(p => p.Length <= LooseWire.MaxBytes) && idsBack.SequenceEqual(ids), "Gone carrots round-trip in packets that fit");

        var claims = new LooseClaims();
        Check(claims.Claim(1, 9, 0xA) && claims.Claim(1, 9, 0xA), "The first player to take a carrot keeps it (and may say so twice)");
        Check(!claims.Claim(1, 9, 0xB), "A second player taking the same carrot is refunded");
        Check(claims.Claim(2, 9, 0xB), "The same ID in another carrot manager is a different carrot");

        var pulls = Enumerable.Range(0, 200).Select(i => new PullRec { Id = i * 7, ChunkX = (short)(i - 100), ChunkY = -3, Left = i / 200f }).ToList();
        var pullPackets = PullWire.Encode(5, pulls);
        var pullsBack = new List<PullRec>();
        foreach (var p in pullPackets) if (PullWire.TryDecode(p, out var key, out var part) && key == 5) pullsBack.AddRange(part);
        Check(pullPackets.All(p => p.Length <= LooseWire.MaxBytes) && pullsBack.Count == 200 &&
              pullsBack.Zip(pulls).All(t => t.First.Id == t.Second.Id && t.First.ChunkX == t.Second.ChunkX &&
                                            Math.Abs(t.First.Left - t.Second.Left) < 0.0001f),
              "Pull progress round-trips in packets that fit");

        var flying = Enumerable.Range(0, 70).Select(i => new LooseRec { Id = i, Field = 2, X = i, Y = 1, Z = -i, Qw = 1, Scale = i == 3 ? 0 : 1.5f }).ToList();
        var flightPackets = LooseWire.EncodeFlight(8, flying);
        var flyBack = new List<LooseRec>();
        foreach (var p in flightPackets) if (LooseWire.TryDecodeFlight(p, out var key, out var part) && key == 8) flyBack.AddRange(part);
        Check(flightPackets.All(p => LooseWire.IsFlight(p) && p.Length <= LooseWire.MaxBytes + 4) && flyBack.Count == 70 &&
              flyBack[3].Scale == 0 && flyBack[10].Scale == 1.5f && flyBack[69].Z == -69,
              "Carrots in flight round-trip (scale 0 = gone mid-air)");
        var landedPacket = LooseWire.EncodeLanded(8, flying)[0];
        Check(!LooseWire.IsFlight(landedPacket) && !LooseWire.TryDecodeFlight(landedPacket, out _, out _) &&
              !PlayerState.TryRead(flightPackets[0], out _) && !ReliableWire.TryRead(flightPackets[0], out _),
              "Flight packets aren't confused with other packets");
    }

    private static void FieldCounts()
    {
        Console.WriteLine("-- Field progress: four players selling, 20% packet loss");
        var one = new FieldBook();
        one.Local("F", 5); one.MarkSent(3, one.Take()); one.Local("F", 2);
        Check(one.Show("F", 100) == 107 && one.Show("G", 4) == 4, "A joiner shows the host's total plus its own sales on the way");
        one.Applied(3);
        Check(one.Show("F", 105) == 107 && one.HasUnsent, "Once the host counted them they aren't added twice");
        var many = Enumerable.Range(0, 60).ToDictionary(i => $"Level/Fields/Some Long Field Name {i}", i => i * 1000);
        var packets = FieldWire.EncodeAll(9, many);
        var back = packets.SelectMany(p => FieldWire.Decode(p).Counts).ToDictionary(k => k.Key, k => k.Value);
        Check(packets.Count > 1 && packets.All(p => p.Length < 1200 && FieldWire.Decode(p).AppliedUpTo == 9) && back.Count == 60 && back.All(k => many[k.Key] == k.Value), "Field counts survive splitting into packets");
        bool threw = false;
        try { FieldWire.Decode(FieldWire.Encode(0, new Dictionary<string, int> { ["F"] = -5 })); } catch { threw = true; }
        Check(threw, "Impossible counts are rejected");

        MemPeer.Reset();
        MemPeer.Drop = 0.2; MemPeer.MaxDelay = 0.15;
        Peer.TestTime = 20000;
        var rng = new Random(5);
        var host = new Node("H", NetMode.Host, 1);
        var joiners = new[] { new Node("A", NetMode.Join, 2), new Node("B", NetMode.Join, 3), new Node("C", NetMode.Join, 4) };
        foreach (var n in joiners) n.Net.Connect("H");
        var all = new List<Node> { host }; all.AddRange(joiners);
        Run(all, 1);
        int total = 0, sold = 0;
        var book = joiners.ToDictionary(n => n, _ => new FieldBook());
        var shown = joiners.ToDictionary(n => n, _ => 0);
        int dropped = 0;
        host.Ch.On(MsgType.FieldSold, p => total += FieldWire.Decode(p).Counts.Values.Sum());
        foreach (var n in joiners)
            n.Ch.On(MsgType.FieldTotals, p =>
            {
                var (upTo, c) = FieldWire.Decode(p);
                book[n].Applied(upTo);
                int show = book[n].Show("F", c["F"]);
                if (show < shown[n]) dropped++;
                shown[n] = show;
            });
        for (int i = 0; i < 400; i++)
        {
            foreach (var n in joiners)
            {
                if (rng.NextDouble() < 0.3) { int k = rng.Next(1, 9); sold += k; shown[n] += k; book[n].Local("F", k); }
                if (i % 5 == 0 && book[n].HasUnsent) { var d = book[n].Take(); book[n].MarkSent(n.Ch.Send(MsgType.FieldSold, FieldWire.Encode(0, d)), d); }
            }
            if (rng.NextDouble() < 0.3) { int k = rng.Next(1, 9); sold += k; total += k; }
            if (i % 5 == 0) foreach (var l in host.Net.Links) host.Ch.SendTo(l, MsgType.FieldTotals, FieldWire.Encode(l.LastDelivered, new Dictionary<string, int> { ["F"] = total }));
            Step(all);
        }
        foreach (var n in joiners) if (book[n].HasUnsent) { var d = book[n].Take(); book[n].MarkSent(n.Ch.Send(MsgType.FieldSold, FieldWire.Encode(0, d)), d); }
        Run(all, 10);
        foreach (var l in host.Net.Links) host.Ch.SendTo(l, MsgType.FieldTotals, FieldWire.Encode(l.LastDelivered, new Dictionary<string, int> { ["F"] = total }));
        Run(all, 10);
        Check(total == sold, $"The host counted every sale once ({total} of {sold})");
        Check(joiners.All(n => shown[n] == total), "Every player shows the same count");
        Check(dropped == 0, "No count ever went backwards");
        Peer.TestTime = null;
    }

    private static void Kicking()
    {
        Console.WriteLine("-- Removing a player; relayed chat");
        MemPeer.Reset();
        Peer.TestTime = 30000;
        var host = new Node("H", NetMode.Host, 1);
        var a = new Node("A", NetMode.Join, 2);
        var b = new Node("B", NetMode.Join, 3);
        a.Net.Connect("H"); b.Net.Connect("H");
        var all = new List<Node> { host, a, b };
        Run(all, 1);
        a.Ch.Send(MsgType.Chat, new byte[] { 2, 0, 0, 0, 1 });
        a.Ch.Send(MsgType.WorldPart, new byte[] { 1 });
        a.Ch.Send(MsgType.FieldSold, new byte[] { 1 });
        Run(all, 1);
        Check(host.Count(MsgType.Chat) == 1 && b.Count(MsgType.Chat) == 1 && b.Count(MsgType.WorldPart) == 1 && a.Count(MsgType.Chat) == 0, "Chat and world changes reach the host and the other joiners");
        Check(host.Count(MsgType.FieldSold) == 1 && b.Count(MsgType.FieldSold) == 0, "Field sales go to the host only");
        host.Net.Kick(host.Net.Links.First(l => l.RemoteSession == 2));
        Run(all, 2);
        Check(a.Net.KickedByHost && a.Net.Links.Count == 0 && host.Net.Links.Count == 1, "A removed player is told and disconnected; the others stay");
        Run(all, 5);
        var again = new Node("A", NetMode.Join, 9);
        again.Net.Connect("H");
        all[1] = again;
        Run(all, 5);
        Check(host.Net.Links.Count == 1 && again.Net.KickedByHost, "They can't come back by restarting their game");
        b.Net.Kick(b.Net.Links[0]);
        Check(b.Net.Links.Count == 1, "A joiner can't remove anyone");
        Peer.TestTime = null;
    }

    private static void CreatureRules()
    {
        Console.WriteLine("-- Creature rules");
        const uint A = 11, B = 12;
        var t = new CreatureTable();
        t.Add("m1"); t.Add("x1");
        Check(t.Claim(A, "m1", false) && t.OwnerOf("m1") == A, "Whoever wakes a creature runs it");
        Check(!t.Claim(B, "m1", false) && t.OwnerOf("m1") == A, "Someone else waking it a moment later doesn't take it over");
        Check(t.Claim(B, "m1", true) && t.OwnerOf("m1") == B, "...but hitting it does");
        Check(!t.Release(A, "m1") && t.Release(B, "m1") && t.OwnerOf("m1") == 0, "Only the one running it can let it go");
        t.Claim(A, "m1", false); t.Claim(A, "x1", true);
        Check(t.ReleaseAll(A).Count == 2 && t.OwnerOf("x1") == 0, "A player who leaves lets go of all of theirs");
        Check(t.Remove("x1") && !t.Claim(A, "x1", true) && !t.Has("x1"), "A dead one can't be claimed");
        Check(!t.Claim(A, "nope", true) && !t.Claim(0, "m1", true), "Unknown creatures and players are ignored");
        var many = Enumerable.Range(0, 80).Select(i => new CreatureEntry { Id = $"runtime/{i:x32}", Kind = i % 2 == 0 ? CreatureKind.Mandragora : CreatureKind.Explosive, Area = "Field/Area" + i, Owner = (uint)i, Px = i, Yaw = 90, Health = 3 }).ToList();
        var packets = CreatureWire.EncodeList(many);
        var back = packets.SelectMany(p => CreatureWire.DecodeList(p).List).ToList();
        Check(packets.Count > 1 && packets.All(p => p.Length < 1200) && back.Count == 80 && back[79].Id == many[79].Id && back[79].Area == "Field/Area79" && back[79].Px == 79 && back[79].Kind == CreatureKind.Explosive,
              "The creature list survives splitting into packets");
        Check(CreatureWire.DecodeList(CreatureWire.EncodeList(new List<CreatureEntry>()).Single()).Flags == (CreatureWire.First | CreatureWire.Last), "An empty creature list is sent too");
        Check(CreatureWire.Decode(CreatureWire.Encode("m1", 7, 1, 2, 3, 4)) == ("m1", 7u, 1f, 2f, 3f, 4f), "Creature messages encode and decode");
        var pose = ObjectPose.Encode(new List<ObjectPose> { new() { Id = 5, X = 6 } }, creatures: true);
        var got = new List<ObjectPose>();
        Check(ObjectPose.IsCreatures(pose) && !ObjectPose.IsPoses(pose) && !BoxPose.IsPoses(pose) && ObjectPose.TryDecode(pose, got) && got[0].X == 6, "Creature positions aren't confused with robots or boxes");
    }

    private static BoxEntry NewBox(ulong id, int amount = 1000) =>
        new() { Id = id, Amount = amount, Fields = new[] { 600, 400 }, Px = 1, Py = 2, Pz = 3 };

    private static void BoxRules()
    {
        Console.WriteLine("-- Carrot box rules");
        const uint A = 11, B = 12;
        var t = new BoxTable();
        t.Add(NewBox(1));
        Check(t.Claim(A, 1) && !t.Claim(B, 1) && t.Find(1).Owner == A && t.Find(1).Hold == BoxHold.Player, "Two players grab the same box: the first gets it, the second is refused");
        var p = t.Find(1).Pose;
        Check(!t.Act(B, BoxAct.Throw, p) && !t.Act(B, BoxAct.Gone, p) && !t.Act(B, BoxAct.Release, p) && t.Find(1).Owner == A, "Nobody can throw, let go of or sell someone else's box");
        Check(!t.Moved(A, p), "A carried box doesn't take position updates");
        uint rev = t.Find(1).Rev;
        p.Px = 9;
        Check(t.Act(A, BoxAct.Throw, p) && t.Find(1).Owner == A && t.Find(1).Hold == BoxHold.Free && t.Find(1).Px == 9 && t.Find(1).Rev == rev + 1, "A thrown box stays its thrower's, where they threw it, with a new revision");
        Check(!t.Claim(B, 1), "A box in flight can't be claimed by someone else");
        p.Px = 12;
        Check(t.Moved(A, p) && !t.Moved(B, p) && t.Find(1).Px == 12, "Only the thrower moves it");
        Check(t.Act(A, BoxAct.Release, p) && t.Find(1).Owner == 0 && t.Claim(B, 1), "Once at rest it's the host's again and anyone can claim it");
        Check(t.Act(B, BoxAct.Gone, p) && t.Find(1) == null && !t.Act(B, BoxAct.Gone, p) && !t.New(A, NewBox(1)), "Sold once, it's gone for good: no second sale, no coming back");

        t.Add(NewBox(2));
        t.HostChanged(t.Find(2), BoxHold.Hidden, t.Find(2).Pose);
        Check(!t.Claim(A, 2), "A box inside a robot can't be claimed");
        t.HostChanged(t.Find(2), BoxHold.Player, t.Find(2).Pose);
        Check(!t.Claim(A, 2), "A box the host carries can't be claimed");

        Check(t.New(A, NewBox(3)) && t.Find(3).Owner == A && !t.New(A, NewBox(3)), "A joiner's new box is added once, even if announced twice");
        Check(!t.New(A, NewBox(4, 0)), "An empty box isn't added");
        var freed = t.ReleaseAll(A);
        Check(freed.Count == 1 && t.Find(3).Owner == 0 && t.Find(3).Hold == BoxHold.Free, "A joiner who leaves gives their boxes back to the host");
        Check(t.Act(A, BoxAct.Gone, t.Find(3).Pose) && t.Find(3) == null, "A sale from before we took a box back still counts, so it can't be sold twice");
        t.New(A, NewBox(5)); t.ReleaseAll(A); t.Claim(B, 5);
        Check(!t.Act(A, BoxAct.Gone, t.Find(5).Pose) && t.Find(5).Owner == B, "...unless someone else has it by now");

        var many = Enumerable.Range(1, 60).Select(i => NewBox((ulong)i << 32 | 7, i)).ToList();
        var packets = BoxWire.EncodeFull(many);
        var back = packets.SelectMany(x => BoxWire.DecodeState(x).Boxes).ToList();
        Check(packets.Count > 1 && packets.All(x => x.Length < 1100) && back.Count == 60 && back[59].Id == many[59].Id && back[59].Amount == 60 && back[59].Fields.SequenceEqual(many[59].Fields) && back[59].Pz == 3,
              "The full box list survives splitting into packets");
        Check((BoxWire.DecodeState(packets[0]).Flags & BoxWire.First) != 0 && (BoxWire.DecodeState(packets[^1]).Flags & BoxWire.Last) != 0 && (BoxWire.DecodeState(packets[0]).Flags & BoxWire.Last) == 0, "First and last packets are marked");
        var empty = BoxWire.DecodeState(BoxWire.EncodeFull(new List<BoxEntry>()).Single());
        Check(empty.Flags == (BoxWire.First | BoxWire.Last) && empty.Boxes.Count == 0, "An empty list is sent too");
        Check(BoxWire.TryDecodeAct(BoxWire.EncodeAct(BoxAct.Throw, p), out var act, out var pose) && act == BoxAct.Throw && pose.Id == p.Id && pose.Px == p.Px, "Box actions encode and decode");
        var nan = p; nan.Px = float.NaN;
        Check(!BoxWire.TryDecodeAct(BoxWire.EncodeAct(BoxAct.Throw, nan), out _, out _) && !BoxWire.TryDecodeAct(new byte[5], out _, out _), "Broken box actions are rejected");
        var poses = Enumerable.Range(0, 60).Select(i => new BoxPose { Id = (ulong)i, Rev = 3, Px = i, Qw = 1 }).ToList();
        var got = new List<BoxPose>();
        var pp = BoxPose.Encode(poses);
        bool all = pp.All(x => BoxPose.TryDecode(x, got));
        Check(all && got.Count == 60 && got[59].Px == 59 && pp.All(x => x.Length < 1200), "Box positions encode and decode");
        Check(!BoxPose.IsPoses(ObjectPose.Encode(new List<ObjectPose>())) && !ObjectPose.IsPoses(pp[0]) && !PlayerState.TryRead(pp[0], out _) && !ReliableWire.TryRead(pp[0], out _), "Box positions aren't confused with other packets");
    }

    /// <summary>
    /// Three joiners fight over the host's boxes through a lossy network, following the mod's rules (carry only after
    /// a grant, sell only while owning). Every box must be sold exactly once, and all games must agree at the end.
    /// </summary>
    private static void BoxSimulation()
    {
        Console.WriteLine("-- Carrot boxes: three joiners fighting over 40 boxes, 20% packet loss");
        MemPeer.Reset();
        MemPeer.Drop = 0.2; MemPeer.MaxDelay = 0.15;
        Peer.TestTime = 9000;
        var rng = new Random(3);
        var host = new Node("H", NetMode.Host, 1);
        var joiners = new[] { new Node("A", NetMode.Join, 2), new Node("B", NetMode.Join, 3), new Node("C", NetMode.Join, 4) };
        foreach (var n in joiners) n.Net.Connect("H");
        var all = new List<Node> { host }; all.AddRange(joiners);
        Run(all, 1);

        var table = new BoxTable();
        for (ulong i = 1; i <= 40; i++) table.Add(NewBox(i));
        var sold = new Dictionary<ulong, int>();
        int denied = 0, carryingTwo = 0;
        var known = joiners.ToDictionary(n => n, n => Enumerable.Range(1, 40).Select(i => (ulong)i).ToHashSet());
        var holding = joiners.ToDictionary(n => n, n => 0UL);
        var claiming = joiners.ToDictionary(n => n, n => 0UL);

        void State(BoxEntry e) => host.Ch.Send(MsgType.BoxState, BoxWire.EncodeState(e));
        host.Ch.On(MsgType.BoxClaim, p =>
        {
            ulong id = BitConverter.ToUInt64(p, 0);
            var from = host.Ch.From;
            if (table.Claim(from.RemoteSession, id)) { State(table.Find(id)); host.Ch.SendTo(from, MsgType.BoxGrant, p); }
            else
            {
                denied++;
                if (table.Find(id) is { } e) host.Ch.SendTo(from, MsgType.BoxState, BoxWire.EncodeState(e));
                else host.Ch.SendTo(from, MsgType.BoxGone, p);
            }
        });
        host.Ch.On(MsgType.BoxAction, p =>
        {
            BoxWire.TryDecodeAct(p, out var act, out var pose);
            var from = host.Ch.From;
            if (!table.Act(from.RemoteSession, act, pose)) return;
            if (act == BoxAct.Gone) host.Ch.Broadcast(MsgType.BoxGone, BitConverter.GetBytes(pose.Id), except: from);
            else State(table.Find(pose.Id));
        });
        foreach (var n in joiners)
        {
            n.Ch.On(MsgType.BoxGrant, p => { holding[n] = BitConverter.ToUInt64(p, 0); claiming[n] = 0; });
            n.Ch.On(MsgType.BoxGone, p => { var id = BitConverter.ToUInt64(p, 0); known[n].Remove(id); if (claiming[n] == id) claiming[n] = 0; });
            n.Ch.On(MsgType.BoxState, p =>
            {
                foreach (var e in BoxWire.DecodeState(p).Boxes)
                    if (claiming[n] == e.Id && e.Owner != n.Ch.Session) claiming[n] = 0; // refused
            });
        }
        for (int step = 0; step < 6000 && table.Boxes.Count > 0; step++)
        {
            foreach (var n in joiners)
            {
                if (rng.NextDouble() > 0.3) continue;
                if (holding[n] != 0)
                {
                    var pose = new BoxPose { Id = holding[n], Qw = 1 };
                    if (rng.Next(2) == 0)
                    {
                        sold[holding[n]] = sold.TryGetValue(holding[n], out var c) ? c + 1 : 1;
                        known[n].Remove(holding[n]);
                        n.Ch.Send(MsgType.BoxAction, BoxWire.EncodeAct(BoxAct.Gone, pose));
                    }
                    else
                    {
                        n.Ch.Send(MsgType.BoxAction, BoxWire.EncodeAct(BoxAct.Throw, pose));
                        n.Ch.Send(MsgType.BoxAction, BoxWire.EncodeAct(BoxAct.Release, pose));
                    }
                    holding[n] = 0;
                }
                else if (claiming[n] == 0 && known[n].Count > 0)
                {
                    claiming[n] = known[n].Min(); // everyone wants the same one
                    n.Ch.Send(MsgType.BoxClaim, BitConverter.GetBytes(claiming[n]));
                }
            }
            Step(all);
            if (holding.Values.Where(v => v != 0).GroupBy(v => v).Any(g => g.Count() > 1)) carryingTwo++;
        }
        Run(all, 10);
        Check(sold.Count == 40 && sold.Values.All(v => v == 1), $"Every box was sold exactly once ({sold.Values.Sum()} sales of {sold.Count} boxes)");
        Check(carryingTwo == 0, "No box was ever in two players' hands");
        Check(denied > 20, $"...and they really did fight over them ({denied} refusals)");
        Check(table.Boxes.Count == 0 && joiners.All(n => known[n].Count == 0), "All four games agree that the boxes are gone");
        Peer.TestTime = null;
    }

    private static void WalletRules()
    {
        Console.WriteLine("-- Team wallet rules");
        // Two joiners each see 100 coins and buy something for 80 at the same moment.
        var team = new HostWallet(1);
        double v = 100;
        v = team.Remote(0, v, -80, out var over1);
        v = team.Remote(0, v, -80, out var over2);
        Check(v == 0 && over1 == 0 && over2 == 60 && team.Debt[0] == 60, "Simultaneous purchases: wallet stops at 0 and the 60 overspent becomes team debt");
        v = team.Remote(0, v, 25, out _);
        Check(v == 0 && team.Debt[0] == 35, "A joiner's earnings pay off debt first");
        v = team.Local(0, v + 50, 50);
        Check(v == 15 && team.Debt[0] == 0, "The host's earnings pay off the rest, then count normally");

        // A joiner shows the host's wallet plus its own changes the host hasn't applied yet.
        var mine = new JoinerWallet(1);
        mine.Local(0, -30); var d1 = mine.TakeUnsent(); mine.MarkSent(5, d1);
        mine.Local(0, 10); var d2 = mine.TakeUnsent(); mine.MarkSent(6, d2);
        mine.Local(0, 4);
        Check(mine.OnSync(new[] { 200.0 }, 4)[0] == 184, "Before the host applies them, the joiner adds its own pending changes (200 - 30 + 10 + 4)");
        Check(mine.OnSync(new[] { 170.0 }, 5)[0] == 184 && mine.Sent.Count == 1, "Once the host includes one, it isn't counted twice");
        Check(mine.OnSync(new[] { 5.0 }, 6)[0] == 9 && mine.OnSync(new[] { 0.0 }, 6)[0] == 4, "Joiner never shows less than zero... and keeps unsent changes");
        Check(new JoinerWallet(1) is var w && w.OnSync(new[] { 0.0 }, 0)[0] == 0 && new JoinerWallet(1).OnSync(new[] { -5.0 }, 0)[0] == 0, "Negative host values are shown as zero");
    }

    /// <summary>
    /// Four players earn and spend at random through a lossy, reordering network, using the same wallet code and
    /// message flow as the mod. In the end every game must show the same balance, and the books must balance.
    /// </summary>
    private static void WalletSimulation()
    {
        Console.WriteLine("-- Team wallet: four players, random earning and spending, 20% packet loss");
        MemPeer.Reset();
        MemPeer.Drop = 0.2; MemPeer.MaxDelay = 0.15;
        Peer.TestTime = 5000;
        var rng = new Random(7);

        var host = new Node("H", NetMode.Host, 1);
        var joiners = new[] { new Node("A", NetMode.Join, 2), new Node("B", NetMode.Join, 3), new Node("C", NetMode.Join, 4) };
        foreach (var n in joiners) n.Net.Connect("H");
        var all = new List<Node> { host }; all.AddRange(joiners);

        double hostCoins = 100;
        var team = new HostWallet(1);
        var game = joiners.ToDictionary(n => n, _ => 0.0);
        var wallet = joiners.ToDictionary(n => n, _ => new JoinerWallet(1));
        var synced = joiners.ToDictionary(n => n, _ => false);
        double earned = 0, spent = 0, worstNegative = 0;
        bool dirty = true;
        double nextSync = 0, nextFull = 0;

        // Host side of the protocol (mirrors Economy).
        host.Ch.On(MsgType.StatDelta, p =>
        {
            hostCoins = team.Remote(0, hostCoins, BitConverter.ToDouble(p, 0), out _);
            dirty = true;
        });
        void HostSync()
        {
            foreach (var l in host.Net.Links)
            {
                var b = new byte[12];
                BitConverter.TryWriteBytes(b.AsSpan(0), hostCoins);
                BitConverter.TryWriteBytes(b.AsSpan(8), l.LastDelivered);
                host.Ch.SendTo(l, MsgType.StatSync, b);
            }
        }
        foreach (var n in joiners)
        {
            var me = n;
            n.Ch.On(MsgType.StatSync, p =>
            {
                game[me] = wallet[me].OnSync(new[] { BitConverter.ToDouble(p, 0) }, BitConverter.ToUInt32(p, 8))[0];
                synced[me] = true;
            });
        }

        void Act()
        {
            // Host
            if (rng.NextDouble() < 0.1)
            {
                double d = rng.NextDouble() < 0.6 ? rng.Next(1, 20) : -rng.Next(10, 60);
                if (d > 0 || hostCoins >= -d)
                {
                    if (d > 0) earned += d; else spent -= d;
                    hostCoins = team.Local(0, hostCoins + d, d);
                    dirty = true;
                }
            }
            // Joiners: the game only lets you buy what your own screen says you can afford.
            foreach (var n in joiners)
            {
                if (!synced[n] || rng.NextDouble() > 0.1) continue;
                double d = rng.NextDouble() < 0.6 ? rng.Next(1, 20) : -rng.Next(10, 60);
                if (d < 0 && game[n] < -d) continue;
                if (d > 0) earned += d; else spent -= d;
                game[n] += d;
                wallet[n].Local(0, d);
            }
        }

        void Protocol(double now)
        {
            foreach (var n in joiners)
                if (synced[n] && wallet[n].HasUnsent)
                {
                    var d = wallet[n].TakeUnsent();
                    wallet[n].MarkSent(n.Ch.Send(MsgType.StatDelta, BitConverter.GetBytes(d[0])), d);
                }
            if ((dirty && now >= nextSync) || now >= nextFull)
            {
                dirty = false; nextSync = now + 0.2; nextFull = now + 5;
                HostSync();
            }
        }

        for (int i = 0; i < 4000; i++)
        {
            Act();
            Protocol(Peer.Now);
            Step(all, 0.05);
            worstNegative = Math.Min(worstNegative, Math.Min(hostCoins, game.Values.Min()));
        }
        // Stop playing; let everything settle.
        for (int i = 0; i < 1200; i++) { Protocol(Peer.Now); Step(all, 0.05); }

        bool same = joiners.All(n => Math.Abs(game[n] - hostCoins) < 1e-6);
        Check(same, $"All four games show the same balance at the end ({hostCoins:0.##}; joiners {string.Join(", ", joiners.Select(n => game[n].ToString("0.##")))})");
        double books = 100 + earned - spent;
        Check(Math.Abs(hostCoins - team.Debt[0] - books) < 1e-6,
              $"The books balance: start 100 + earned {earned} - spent {spent} = {books}; wallet {hostCoins:0.##}, debt {team.Debt[0]:0.##}");
        Check(worstNegative >= 0, "No game ever showed a negative balance");
        // Let the last periodic wallet update get acknowledged (no new ones: stop the protocol).
        for (int i = 0; i < 100; i++) Step(all, 0.05);
        Check(all.All(n => n.Ch.PendingCount == 0), $"Nothing left unacknowledged ({string.Join(", ", all.Select(n => $"{n.Name}:{n.Ch.PendingCount}"))})");

        Peer.TestTime = null;
        MemPeer.Reset();
    }

    // ---------------------------------------------------------------------------------------------------------

    private static void RealUdp()
    {
        Console.WriteLine("-- Real UDP on this PC: host and three joiners");
        const int port = 27999;
        using var host = new UdpPeer(NetMode.Host, port, "");
        var joiners = Enumerable.Range(0, 3).Select(_ => new UdpPeer(NetMode.Join, port, "127.0.0.1")).ToList();
        var hostCh = new ReliableChannel(host, 500);
        var chans = joiners.Select((p, i) => new ReliableChannel(p, (uint)(501 + i))).ToList();
        var harvests = new int[4];
        hostCh.On(MsgType.Harvest, _ => harvests[0]++);
        for (int i = 0; i < 3; i++) { int k = i + 1; chans[i].On(MsgType.Harvest, _ => harvests[k]++); }

        void TickAll()
        {
            host.Tick(); hostCh.Tick();
            for (int i = 0; i < 3; i++) { joiners[i].Tick(); chans[i].Tick(); }
        }
        void Positions()
        {
            host.Send(new PlayerState { Session = 500, Seq = 1 });
            for (int i = 0; i < 3; i++) joiners[i].Send(new PlayerState { Session = (uint)(501 + i), Seq = 1, Px = i });
        }

        Check(WaitFor(() => { Positions(); TickAll(); return host.Links.Count == 3 && joiners.All(j => j.Links[0].RemoteSession == 500); }, 3000),
              "Host links to three joiners over UDP; each joiner knows the host");
        foreach (var jn in joiners) jn.Incoming.Clear();
        Check(WaitFor(() =>
        {
            Positions(); TickAll();
            return joiners.Select((jn, i) => jn.Incoming.Select(s => s.Session).ToHashSet())
                          .Select((set, i) => set.SetEquals(new uint[] { 500, 501, 502, 503 }.Where(s => s != 501 + i)))
                          .All(x => x);
        }, 3000), "Each joiner sees the host and the other two joiners");

        chans[0].Send(MsgType.Harvest, new byte[] { 1 });
        Check(WaitFor(() => { TickAll(); return harvests[0] == 1 && harvests[2] == 1 && harvests[3] == 1; }, 3000) && harvests[1] == 0,
              "Harvest from one joiner reaches the host and the other two");

        // The Steam "knock" probe and old versions.
        joiners[0].Tick();
        host.Tick();
        bool foreign = host.ForeignVersionSeen;
        var old = new byte[44]; old[0] = (byte)'Q'; old[1] = (byte)'C'; old[2] = (byte)'R'; old[3] = (byte)'1';
        Check(!foreign, "Probes and current packets aren't flagged as another version");
        SendRaw(joiners[1], old);
        Check(WaitFor(() => { TickAll(); return host.ForeignVersionSeen; }), "Packets from an older mod version are detected");

        // Joining by name ("localhost" resolves to IPv6 first on Windows).
        using var host2 = new UdpPeer(NetMode.Host, port + 1, "");
        using var join2 = new UdpPeer(NetMode.Join, port + 1, "localhost");
        Check(WaitFor(() => { join2.Send(Ps); host2.Tick(); return host2.Incoming.Count > 0; }), "Joining by host name works");

        // Echo mode talks to itself.
        using var echo = new UdpPeer(NetMode.Echo, 0, "");
        Check(WaitFor(() => { echo.Send(Ps); echo.Tick(); return echo.Incoming.Any(s => s.Seq == 7); }), "Echo mode receives its own updates");

        foreach (var jn in joiners) jn.Dispose();
    }

    private static void SendRaw(Peer p, byte[] data) => p.SendTo(p.Links[0], data);

    // ---------------------------------------------------------------------------------------------------------

    private static void JoinStrings()
    {
        Console.WriteLine("-- Steam join strings");
        const ulong sid = 76561198000000001UL;
        Check(JoinString.Parse(JoinString.Make(sid)) == sid, "Join string round-trips");
        Check(JoinString.Parse("\"D:/Games/Quadrillion_Carrots.exe\" -foo +carrotcoop_join 76561198000000001 -bar") == sid,
              "Join request is found in a full command line");
        Check(JoinString.Parse("+connect_lobby 123") == 0 && JoinString.Parse("") == 0 && JoinString.Parse(null) == 0,
              "Other connect strings are ignored");
        Check(JoinString.Parse("+carrotcoop_join 12345") == 0, "A number that isn't a SteamID is rejected");
    }
}
