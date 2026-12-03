using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using CarrotCoop;

/// <summary>
/// Two fake joiners that put the real game's carrot box handling through its paces (the game hosts over UDP, loaded
/// into a world): make a box, let it fall, fight over it, carry, throw, give back, abandon, sell. Prints PASS/FAIL.
/// Usage: CarrotBots --boxtest [seconds to keep watching afterwards]
/// </summary>
internal static class BoxTest
{
    private sealed class J
    {
        public readonly string Name;
        public readonly UdpPeer Net;
        public readonly ReliableChannel Ch;
        public uint Host;
        public PlayerState HostPos;
        public bool HavePos, Synced;
        public readonly Dictionary<ulong, BoxEntry> Boxes = new();
        public readonly HashSet<ulong> Gone = new(), Granted = new();
        public int Poses;
        public float Side;
        private uint _seq, _counter;
        private double _nextPos, _nextSync, _lastHost;
        public double Stalled;
        public double Silence => HavePos ? Peer.Now - _lastHost : 0;

        public J(string name, float side)
        {
            Name = name;
            Side = side;
            Net = new UdpPeer(NetMode.Join, 27555, "127.0.0.1");
            Ch = new ReliableChannel(Net);
            Net.LinkSessionChanged += (l, first) =>
            {
                Host = l.RemoteSession;
                var n = Encoding.UTF8.GetBytes(Name);
                var b = new byte[4 + n.Length]; BitConverter.TryWriteBytes(b, Ch.Session); n.CopyTo(b, 4);
                Ch.SendTo(l, MsgType.PlayerInfo, b);
                BotVersion.Send(Ch, l);
            };
            Ch.On(MsgType.BoxState, p =>
            {
                var (flags, list) = BoxWire.DecodeState(p);
                foreach (var e in list)
                {
                    Boxes[e.Id] = e;
                    if (flags == 0) Say($"{Name} sees {Short(e.Id)} rev {e.Rev} owner {Who(e.Owner)} {e.Hold} x{e.Amount} at {e.Px:0.0},{e.Py:0.0},{e.Pz:0.0}");
                }
                if ((flags & BoxWire.Last) != 0 && !Synced) { Synced = true; Say($"{Name} synced: {Boxes.Count} boxes"); }
            });
            Ch.On(MsgType.BoxGrant, p => { var id = BitConverter.ToUInt64(p, 0); Granted.Add(id); Say($"{Name} granted {Short(id)}"); });
            Ch.On(MsgType.BoxGone, p => { var id = BitConverter.ToUInt64(p, 0); Gone.Add(id); Boxes.Remove(id); Say($"{Name} told {Short(id)} is gone"); });
        }

        public void Tick()
        {
            Net.Tick();
            while (Net.Incoming.TryDequeue(out var s))
            {
                if (s.Session != Host) continue;
                double gap = HavePos ? Peer.Now - _lastHost : 0;
                if (gap > 1 && Side < 0) { Stalled += gap; Say($"(the host's game was silent for {gap:0.0} s)"); }
                _lastHost = Peer.Now;
                HostPos = s; HavePos = true;
            }
            while (Net.BoxPoses.TryDequeue(out var p))
            {
                Poses++;
                if (Boxes.TryGetValue(p.Pose.Id, out var e) && e.Rev == p.Pose.Rev) e.SetPose(p.Pose);
            }
            Ch.Tick();
            double now = Peer.Now;
            if (now >= _nextPos)
            {
                _nextPos = now + 0.05;
                // Stand still, 3 m from the host on our own side.
                Net.Send(new PlayerState { Session = Ch.Session, Seq = ++_seq, SentTime = now, Px = HostPos.Px + Side, Py = HostPos.Py, Pz = HostPos.Pz + 3 });
            }
            if (Host != 0 && !Synced && now >= _nextSync) { _nextSync = now + 3; Ch.Send(MsgType.BoxSync, new byte[] { 1 }); }
        }

        public BoxEntry Make(float dx, float up)
        {
            var e = new BoxEntry
            {
                Id = ((ulong)Ch.Session << 32) | ++_counter, Owner = Ch.Session, Amount = 1000, Fields = new[] { 1000 },
                Px = HostPos.Px + Side + dx, Py = HostPos.Py + up, Pz = HostPos.Pz + 3,
            };
            Ch.Send(MsgType.BoxNew, BoxWire.EncodeOne(e));
            return e;
        }

        public void Claim(ulong id) { Granted.Remove(id); Ch.Send(MsgType.BoxClaim, BitConverter.GetBytes(id)); }

        public void Act(ulong id, BoxAct act)
        {
            var p = Boxes.TryGetValue(id, out var e) ? e.Pose : new BoxPose { Qw = 1 };
            p.Id = id;
            if (act == BoxAct.Throw) { p.Px = HostPos.Px + Side; p.Py = HostPos.Py + 1.2f; p.Pz = HostPos.Pz + 3.5f; }
            Ch.Send(MsgType.BoxAction, BoxWire.EncodeAct(act, p));
        }

        public string Who(uint s) => s == 0 ? "host" : s == Ch.Session ? Name : "other";
    }

    private static int _fails;
    private static string Short(ulong id) => $"#{id & 0xffffffff}@{id >> 48:x}";
    private static void Say(string s) { Console.WriteLine($"{DateTime.Now:HH:mm:ss.f} {s}"); Console.Out.Flush(); }
    private static void Check(bool ok, string what) { if (!ok) _fails++; Say($"{(ok ? "PASS" : "FAIL")}  {what}"); }

    public static int Run(int watchSeconds)
    {
        var a = new J("BoxBot A", -2);
        var b = new J("BoxBot B", 2);
        bool Until(Func<bool> done, double seconds)
        {
            double end = Peer.Now + seconds;
            while (Peer.Now < end)
            {
                a.Tick(); b.Tick();
                if (done()) return true;
                if (a.Silence > 1) end += 0.01; // don't blame the boxes for a stalled game
                Thread.Sleep(10);
            }
            return false;
        }
        BoxEntry At(J j, ulong id) => j.Boxes.TryGetValue(id, out var e) ? e : null;

        Say("Waiting for the game to host in a loaded world...");
        if (!Until(() => a.Synced && b.Synced && a.HavePos && b.HavePos, 3600)) { Check(false, "synced with the host"); return 1; }
        int before = a.Boxes.Count;
        Check(before == b.Boxes.Count, $"Both got the same box list ({before})");
        Until(() => false, 2);

        // A box made by a joiner appears in the host's game, and falls once the host takes it over.
        var box = a.Make(0, 3);
        ulong id = box.Id;
        Check(Until(() => At(b, id) is { } e && e.Owner == a.Ch.Session, 5), "The host accepted A's new box and told B");
        a.Boxes[id] = box;
        Until(() => false, 1);
        float startY = box.Py;
        a.Act(id, BoxAct.Release);
        Check(Until(() => At(b, id) is { Owner: 0, Hold: BoxHold.Free }, 5), "Let go: it's the host's");
        int poses = b.Poses;
        Until(() => false, 4);
        Check(b.Poses > poses && At(b, id).Py < startY - 1, $"The host's physics dropped it ({startY:0.0} -> {At(b, id).Py:0.0}, {b.Poses - poses} updates)");
        uint rev = At(b, id).Rev;
        Check(rev >= 3, $"Its resting place was confirmed (revision {rev})");

        // Walking into it: A pushes it along x for a second; the host's physics moves it.
        float startX = At(b, id).Px;
        for (int i = 0; i < 10; i++)
        {
            var e = At(a, id);
            a.Ch.Send(MsgType.BoxPush, BoxWire.EncodePush(id, 3f, 0f, e.Px - 0.8f, e.Py, e.Pz));
            Until(() => false, 0.1);
        }
        Check(Until(() => At(b, id).Px > startX + 0.3f, 4), $"Pushing moved it ({startX:0.0} -> {At(b, id).Px:0.0})");
        Until(() => false, 2);

        // Both want it.
        a.Claim(id); b.Claim(id);
        Check(Until(() => a.Granted.Contains(id) || b.Granted.Contains(id), 5), "Someone was granted the box");
        Until(() => false, 1);
        Check(a.Granted.Contains(id) != b.Granted.Contains(id), "Exactly one of them got it");
        var (w, l) = a.Granted.Contains(id) ? (a, b) : (b, a);
        Check(At(l, id) is { } le && le.Owner == w.Ch.Session && le.Hold == BoxHold.Player, "The other sees who carries it");
        Say("(carrying: the box should float in front of that ghost)");
        Until(() => false, 5);
        l.Act(id, BoxAct.Gone);
        Until(() => false, 1);
        Check(!w.Gone.Contains(id) && At(l, id) is { } le2 && le2.Owner == w.Ch.Session, "The other can't sell it");

        w.Act(id, BoxAct.Throw);
        Check(Until(() => At(l, id) is { Hold: BoxHold.Free } e && e.Owner == w.Ch.Session, 5), "Thrown: free, still the thrower's");
        for (int i = 0; i < 20; i++)
        {
            var p = At(w, id).Pose; p.Id = id; p.Px += 0.1f; At(w, id).SetPose(p);
            foreach (var packet in BoxPose.Encode(new[] { p })) w.Net.Broadcast(packet);
            Until(() => false, 0.1);
        }
        Check(MathF.Abs(At(l, id).Px - At(w, id).Px) < 0.5f, "The host passes the flight on");
        w.Act(id, BoxAct.Release);
        Check(Until(() => At(l, id) is { Owner: 0 }, 5), "At rest: the host's again");
        Until(() => false, 3);

        // The other takes it, then starts over (as after a crash): the host takes it back.
        l.Claim(id);
        Check(Until(() => l.Granted.Contains(id), 5), "The other can take it now");
        Until(() => false, 2);
        l.Ch.Send(MsgType.BoxSync, new byte[] { 1 });
        Check(Until(() => At(w, id) is { Owner: 0, Hold: BoxHold.Free }, 5), "A joiner who starts over gives the box back");
        Until(() => false, 3);

        // Sell it (the bots don't credit themselves any coins).
        w.Claim(id);
        Check(Until(() => w.Granted.Contains(id), 5), "Granted once more");
        w.Act(id, BoxAct.Gone);
        Check(Until(() => l.Gone.Contains(id), 5), "Sold: the other is told it's gone");
        w.Ch.Send(MsgType.BoxNew, BoxWire.EncodeOne(box));
        Check(Until(() => w.Gone.Contains(id), 5), "A sold box can't come back");

        Say(_fails == 0 ? "All box checks passed." : $"{_fails} box check(s) FAILED.");
        if (watchSeconds > 0)
        {
            var m = a.Make(0, 1.5f);
            a.Boxes[m.Id] = m;
            a.Act(m.Id, BoxAct.Release);
            Say($"Left a box near you for hand testing; watching for {watchSeconds} s.");
            Until(() => false, watchSeconds);
        }
        a.Net.Dispose(); b.Net.Dispose();
        return _fails == 0 ? 0 : 1;
    }
}
