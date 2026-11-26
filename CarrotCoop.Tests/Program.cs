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

        var hm = new HarvestMsg { ManagerKey = -123456, ChunkX = -3, ChunkY = 17, PersistentId = 98765, Px = 1.5f, Py = -2, Pz = 300 };
        var hb = hm.Encode();
        Check(HarvestMsg.TryDecode(hb, out var hm2) && hm2.ManagerKey == -123456 && hm2.ChunkX == -3 && hm2.ChunkY == 17 && hm2.PersistentId == 98765 && hm2.Pz == 300,
              "HarvestMsg encodes and decodes");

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
