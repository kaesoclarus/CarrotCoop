using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using CarrotCoop;

/// <summary>
/// A stand-in host, to test the joining side with one copy of the game. The game joins it (Mode = Join,
/// Transport = Udp, HostAddress = 127.0.0.1); it serves a wallet, a few carrot boxes and creatures near the player,
/// follows the mod's own rules, and prints what the game does.
///
/// Note: like any join, this replaces the game's progress until its next launch, when SaveGuard puts it back.
/// Usage: CarrotBots --fakehost [seconds=600]
/// </summary>
internal static class FakeHost
{
    private static void Say(string s) { Console.WriteLine($"{DateTime.Now:HH:mm:ss.f} {s}"); Console.Out.Flush(); }
    private static string Short(ulong id) => $"#{id & 0xffffffff}";

    public static int Run(int seconds)
    {
        using var net = new UdpPeer(NetMode.Host, 27555, "");
        var ch = new ReliableChannel(net);
        net.LinkSessionChanged += (l, first) => BotVersion.Send(ch, l);
        var boxes = new BoxTable();
        var creatures = new CreatureTable();
        var creaturePos = new Dictionary<string, (float X, float Y, float Z, string Area)>();
        double coins = 500;
        PlayerState? joiner = null;
        bool placed = false;
        uint seq = 0;
        var done = new HashSet<string>();
        void Pass(string what) { if (done.Add(what)) Say($"PASS  {what}"); }

        byte[] Stat(Link l)
        {
            var b = new byte[28];
            BitConverter.TryWriteBytes(b, coins);
            BitConverter.TryWriteBytes(b.AsSpan(24), l.LastDelivered);
            return b;
        }
        void State(BoxEntry e) => ch.Send(MsgType.BoxState, BoxWire.EncodeState(e));
        void Place()
        {
            if (placed || joiner is not { } j) return;
            placed = true;
            for (int i = 0; i < 4; i++)
                boxes.Add(new BoxEntry { Id = (1UL << 40) | (uint)(i + 1), Amount = 1000, Fields = new[] { 1000 }, Px = j.Px + (i - 1.5f) * 1.5f, Py = j.Py + 0.6f, Pz = j.Pz + 4 });
            // #3 is in a robot (the game must not show it); #4 is carried by this "host" (it floats before its ghost).
            boxes.HostChanged(boxes.Find((1UL << 40) | 3), BoxHold.Hidden, boxes.Find((1UL << 40) | 3).Pose);
            boxes.HostChanged(boxes.Find((1UL << 40) | 4), BoxHold.Player, boxes.Find((1UL << 40) | 4).Pose);
            creaturePos["fakehost/ExplosiveCarrot[0]"] = (j.Px + 8, j.Py, j.Pz, "");
            creatures.Add("fakehost/ExplosiveCarrot[0]");
            Say("Placed boxes #1 and #2 (pick them up, throw them, sell them), #3 hidden, #4 in this host's hands, and an explosive carrot 8 m to the side.");
        }

        net.LinkSessionChanged += (l, first) =>
        {
            var n = Encoding.UTF8.GetBytes("FakeHost");
            var b = new byte[4 + n.Length]; BitConverter.TryWriteBytes(b, ch.Session); n.CopyTo(b, 4);
            ch.SendTo(l, MsgType.PlayerInfo, b);
        };
        ch.On(MsgType.PlayerInfo, p => Say($"{Encoding.UTF8.GetString(p, 4, p.Length - 4)} joined"));
        ch.On(MsgType.Hello, _ =>
        {
            using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
            w.Write(0);
            ch.Reply(MsgType.Snapshot, ms.ToArray());
            ch.Reply(MsgType.StatSync, Stat(ch.From));
            Pass("The game asked for the world");
        });
        ch.On(MsgType.StatDelta, p =>
        {
            double d = BitConverter.ToDouble(p, 0);
            coins = Math.Max(0, coins + d);
            if (d != 0) Say($"wallet {d:+0.##;-0.##} -> {coins:0.##}");
            foreach (var l in net.Links) if (l.RemoteSession != 0) ch.SendTo(l, MsgType.StatSync, Stat(l));
        });

        ch.On(MsgType.BoxSync, p =>
        {
            Place();
            if (!placed) return;
            if (p.Length > 0 && p[0] == 1) boxes.ReleaseAll(ch.From.RemoteSession);
            foreach (var packet in BoxWire.EncodeFull(boxes.Boxes.Values)) ch.Reply(MsgType.BoxState, packet);
            Pass("The game asked for the boxes");
        });
        ch.On(MsgType.BoxNew, p =>
        {
            var e = BoxWire.DecodeOne(p);
            if (boxes.New(ch.From.RemoteSession, e)) Pass($"The game announced its own new box ({e.Amount} carrots)");
            if (boxes.Find(e.Id) is { } known) State(known);
        });
        ch.On(MsgType.BoxClaim, p =>
        {
            ulong id = BitConverter.ToUInt64(p, 0);
            bool ok = boxes.Claim(ch.From.RemoteSession, id);
            Say($"claim {Short(id)}: {(ok ? "granted" : "refused")}");
            if (ok) { State(boxes.Find(id)); ch.Reply(MsgType.BoxGrant, p); Pass("The game asked before picking up a box"); }
            else if (boxes.Find(id) is { } e) ch.Reply(MsgType.BoxState, BoxWire.EncodeState(e));
        });
        ch.On(MsgType.BoxAction, p =>
        {
            if (!BoxWire.TryDecodeAct(p, out var act, out var pose)) { Say("FAIL  unreadable box action"); return; }
            bool ok = boxes.Act(ch.From.RemoteSession, act, pose);
            Say($"{act} {Short(pose.Id)} at {pose.Px:0.0},{pose.Py:0.0},{pose.Pz:0.0}{(ok ? "" : " REFUSED")}");
            if (!ok) return;
            if (act == BoxAct.Throw) Pass("A box was thrown");
            if (act == BoxAct.Release) Pass("A thrown box came to rest and was handed back");
            if (act == BoxAct.Gone) Pass("A box was sold");
            else State(boxes.Find(pose.Id));
        });

        bool pushed = false, tutorial = false;
        ch.On(MsgType.BoxPush, p =>
        {
            if (!BoxWire.TryDecodePush(p, out var id, out var vx, out var vz, out _, out _, out _)) { Say("FAIL  unreadable box push"); return; }
            if (!pushed) { pushed = true; Say($"PASS  The game pushed box {Short(id)} by walking into it ({MathF.Sqrt(vx * vx + vz * vz):0.0} m/s)"); }
        });
        ch.On(MsgType.TutorialRecord, p =>
        {
            if (!tutorial) { tutorial = true; Say($"PASS  The game shared tutorial progress ({p.Length} bytes)"); }
        });
        ch.On(MsgType.CreatureSync, _ =>
        {
            Place();
            if (!placed) return;
            var list = creaturePos.Where(c => creatures.Has(c.Key)).Select(c => new CreatureEntry
            { Id = c.Key, Kind = CreatureKind.Explosive, Area = c.Value.Area, Owner = creatures.OwnerOf(c.Key), Px = c.Value.X, Py = c.Value.Y, Pz = c.Value.Z });
            foreach (var packet in CreatureWire.EncodeList(list)) ch.Reply(MsgType.CreatureList, packet);
            Pass("The game asked for the creatures");
        });
        ch.On(MsgType.CreatureClaim, p =>
        {
            var m = CreatureWire.Decode(p);
            bool ok = creatures.Claim(ch.From.RemoteSession, m.Id, m.Value == 1);
            Say($"creature claim ({(m.Value == 1 ? "hit" : "woke")}): {(ok ? "theirs" : "refused")}");
            ch.Send(MsgType.CreatureOwner, CreatureWire.Encode(m.Id, creatures.OwnerOf(m.Id)));
            if (ok) Pass("The game took over a creature it woke or hit");
        });
        ch.On(MsgType.CreatureRelease, p =>
        {
            var m = CreatureWire.Decode(p);
            if (!creatures.Release(ch.From.RemoteSession, m.Id)) return;
            ch.Send(MsgType.CreatureOwner, CreatureWire.Encode(m.Id, 0, m.X, m.Y, m.Z, m.Yaw));
            Say("creature calmed down");
        });
        ch.On(MsgType.CreatureGone, p =>
        {
            var m = CreatureWire.Decode(p);
            creatures.Remove(m.Id);
            Say($"creature {(m.Value == 1 ? "exploded" : "died")}");
            Pass("A creature's end was announced");
        });

        Say("Waiting for the game to join (Mode = Join, Transport = Udp, HostAddress = 127.0.0.1)...");
        double end = Peer.Now + seconds, nextPos = 0, nextStat = 0, start = 0;
        int chased = 0;
        while (Peer.Now < end)
        {
            net.Tick();
            while (net.Incoming.TryDequeue(out var s)) { if (joiner == null) start = Peer.Now; joiner = s; }
            while (net.BoxPoses.TryDequeue(out var bp)) if (boxes.Moved(bp.From.RemoteSession, bp.Pose)) Pass("The game sent a thrown box's flight");
            while (net.CreaturePoses.TryDequeue(out _)) if (++chased == 5) Pass("The game sent a creature's movement");
            ch.Tick();
            double now = Peer.Now;
            if (joiner is { } j && now >= nextPos)
            {
                nextPos = now + 0.05;
                // Walk around the spot the player started from.
                float a = (float)(now - start) * 0.4f;
                net.Send(new PlayerState { Session = ch.Session, Seq = ++seq, SentTime = now, Px = j.Px + 3 * MathF.Cos(a), Py = j.Py, Pz = j.Pz + 3 * MathF.Sin(a), Yaw = -a * 57.3f });
            }
            if (now >= nextStat)
            {
                nextStat = now + 5;
                foreach (var l in net.Links) if (l.RemoteSession != 0) ch.SendTo(l, MsgType.StatSync, Stat(l));
            }
            Thread.Sleep(10);
        }
        Say($"Done: {done.Count} things seen.");
        return 0;
    }
}
