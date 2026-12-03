using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using CarrotCoop;

namespace CarrotCoop
{
    // The shared network code logs through Plugin.Logger; bots print instead.
    internal static class Plugin
    {
        internal static ManualLogSource Logger = new("bots");
    }
}

/// <summary>
/// Fake teammates for testing CarrotCoop on one PC. Each bot is a real CarrotCoop joiner speaking the mod's protocol
/// over UDP: it walks around near you, shows up as a ghost with a name tag, and only touches your save when you press
/// a key (pick carrots, earn, spend, buy an upgrade).
///
/// Your game must host over UDP (Mode = Host, Transport = Udp in local.carrotcoop.cfg).
/// Usage: CarrotBots [count=3] [host=127.0.0.1] [port=27555]
/// </summary>
internal static class Program
{
    private static readonly List<Bot> Bots = new();
    private static readonly object ConsoleLock = new();
    private static readonly List<string> Log = new();

    public static void Say(string s)
    {
        lock (ConsoleLock)
        {
            Log.Add($"{DateTime.Now:HH:mm:ss} {s}");
            if (Log.Count > 12) Log.RemoveAt(0);
        }
    }

    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--selftest") return SelfTest();
        if (args.Length > 0 && args[0] == "--fakehost") return FakeHost.Run(args.Length > 1 && int.TryParse(args[1], out var s) ? s : 600);
        if (args.Length > 0 && args[0] == "--boxtest") return BoxTest.Run(args.Length > 1 && int.TryParse(args[1], out var w) ? w : 0);
        int count = args.Length > 0 && int.TryParse(args[0], out var c) ? Math.Clamp(c, 1, 7) : 3;
        string host = args.Length > 1 ? args[1] : "127.0.0.1";
        int port = args.Length > 2 && int.TryParse(args[2], out var p) ? p : 27555;

        for (int i = 0; i < count; i++) Bots.Add(new Bot(i, host, port));
        Say($"{count} bot(s) joining {host}:{port}. Load into your world in the game.");

        double nextDraw = 0;
        while (true)
        {
            double now = Peer.Now;
            foreach (var b in Bots) b.Tick(now);

            if (Console.KeyAvailable)
            {
                var k = char.ToLowerInvariant(Console.ReadKey(true).KeyChar);
                if (k == 'q') break;
                foreach (var b in Bots) b.Command(k);
            }

            if (now >= nextDraw) { nextDraw = now + 0.5; Draw(); }
            Thread.Sleep(10);
        }
        foreach (var b in Bots) b.Dispose();
        return 0;
    }

    /// <summary>Bots against a minimal stand-in host (no game): checks they connect, sync and act.</summary>
    private static int SelfTest()
    {
        const int port = 27991;
        using var host = new UdpPeer(NetMode.Host, port, "");
        var ch = new ReliableChannel(host);
        var team = new HostWallet(3);
        double coins = 500;
        int harvests = 0;
        var names = new List<string>();
        host.LinkSessionChanged += (l, _) =>
        {
            var n = Encoding.UTF8.GetBytes("FakeHost");
            var b = new byte[4 + n.Length]; BitConverter.TryWriteBytes(b, ch.Session); n.CopyTo(b, 4);
            ch.SendTo(l, MsgType.PlayerInfo, b);
        };
        ch.On(MsgType.PlayerInfo, p => names.Add(Encoding.UTF8.GetString(p, 4, p.Length - 4)));
        ch.On(MsgType.Hello, _ =>
        {
            using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
            w.Write(1); w.Write("Upgrade_Test"); w.Write(2);
            ch.Reply(MsgType.Snapshot, ms.ToArray());
            ch.Reply(MsgType.StatSync, Sync(ch.From));
        });
        ch.On(MsgType.StatDelta, p => { coins = team.Remote(0, coins, BitConverter.ToDouble(p, 0), out _); foreach (var l in host.Links) ch.SendTo(l, MsgType.StatSync, Sync(l)); });
        ch.On(MsgType.Harvest, _ => harvests++);
        byte[] Sync(Link l)
        {
            var b = new byte[28]; BitConverter.TryWriteBytes(b.AsSpan(0), coins); BitConverter.TryWriteBytes(b.AsSpan(24), l.LastDelivered); return b;
        }

        for (int i = 0; i < 3; i++) Bots.Add(new Bot(i, "127.0.0.1", port));
        void Run(double seconds)
        {
            double end = Peer.Now + seconds;
            while (Peer.Now < end)
            {
                host.Send(new PlayerState { Session = ch.Session, Seq = 1, Px = 10, Pz = 10 });
                host.Tick(); ch.Tick();
                foreach (var b in Bots) b.Tick(Peer.Now);
                Thread.Sleep(10);
            }
        }
        Run(3);
        bool linked = host.Links.Count == 3, named = names.Count == 3;
        // Host picks a carrot so the bots know where; then each bot earns 50, spends 20 and picks 3 carrots.
        ch.Send(MsgType.Harvest, new HarvestMsg { ManagerKey = 1, ChunkX = 0, ChunkY = 0, PersistentId = 1000 }.Encode());
        Run(1);
        foreach (var b in Bots) { b.Command('e'); b.Command('s'); b.Command('h'); }
        Run(3);
        bool wallet = Math.Abs(coins - (500 + 3 * 30)) < 1e-6;
        bool agree = Bots.All(b => b.StatusLine().Contains($"{coins,9:0.##}"));
        Console.WriteLine($"{(linked ? "PASS" : "FAIL")}  three bots linked to the host ({host.Links.Count})");
        Console.WriteLine($"{(named ? "PASS" : "FAIL")}  host learned their names ({string.Join(", ", names)})");
        Console.WriteLine($"{(wallet ? "PASS" : "FAIL")}  team wallet 500 + 3 x (50 - 20) = {coins}");
        Console.WriteLine($"{(agree ? "PASS" : "FAIL")}  every bot shows the same wallet");
        Console.WriteLine($"{(harvests == 30 ? "PASS" : "FAIL")}  host got 30 carrot picks ({harvests})");
        foreach (var b in Bots) Console.WriteLine("      " + b.StatusLine());
        foreach (var b in Bots) b.Dispose();
        return linked && named && wallet && agree && harvests == 30 ? 0 : 1;
    }

    private static void Draw()
    {
        var sb = new StringBuilder();
        sb.AppendLine("CarrotCoop bots   [H] pick carrots near your last pick  [E] earn 50  [S] spend 20  [U] buy an upgrade level  [Q] quit");
        sb.AppendLine(new string('-', 110));
        foreach (var b in Bots) sb.AppendLine(b.StatusLine());
        sb.AppendLine(new string('-', 110));
        lock (ConsoleLock) foreach (var l in Log) sb.AppendLine(l.Length > 118 ? l[..118] : l);
        try
        {
            Console.SetCursorPosition(0, 0);
            var lines = sb.ToString().Split('\n');
            foreach (var l in lines) Console.WriteLine(l.TrimEnd('\r').PadRight(Math.Max(1, Console.WindowWidth - 1)));
        }
        catch (IOException) { Console.Write(sb.ToString()); } // output redirected
    }
}

internal sealed class Bot : IDisposable
{
    private const int StatCount = 3;
    private static readonly string[] StatNames = { "coins", "keys", "mandragoras" };

    private readonly int _index;
    private readonly string _name;
    private readonly UdpPeer _net;
    private readonly ReliableChannel _ch;
    private readonly JoinerWallet _wallet = new(StatCount);
    private readonly double[] _shown = new double[StatCount];
    private bool _synced, _gotSnapshot;
    private readonly uint _nonce = (uint)Random.Shared.Next(1, int.MaxValue);
    private double _nextHello, _nextPos, _nextStat;
    private uint _seq;
    private float _angle;

    private uint _hostSession;
    private PlayerState _hostPos;
    private bool _haveHostPos;
    private readonly Dictionary<string, int> _upgrades = new();
    private HarvestMsg? _lastHostPick;
    private int _harvestCursor;
    private int _harvestSnapshotIds, _unlockSnapshotItems, _relayedHarvests, _relayedUnlocks, _relayedUpgrades;
    private string _hostName = "?";
    private readonly HashSet<string> _others = new();

    public Bot(int index, string host, int port)
    {
        _index = index;
        _name = $"Bot {index + 1}";
        _net = new UdpPeer(NetMode.Join, port, host);
        _ch = new ReliableChannel(_net);
        _net.LinkSessionChanged += (l, first) =>
        {
            _hostSession = l.RemoteSession;
            _ch.SendTo(l, MsgType.PlayerInfo, Info(_ch.Session, _name));
            BotVersion.Send(_ch, l);
            if (!first) { Program.Say($"{_name}: host restarted; resyncing"); _synced = _gotSnapshot = false; _wallet.Clear(); _nextHello = 0; }
        };

        _ch.On(MsgType.PlayerInfo, p =>
        {
            uint s = BitConverter.ToUInt32(p, 0);
            string n = Encoding.UTF8.GetString(p, 4, p.Length - 4);
            if (s == _hostSession) { if (_hostName != n) Program.Say($"{_name}: connected to {n}'s world"); _hostName = n; }
            else if (_others.Add(n) && _index == 0) Program.Say($"{_name}: sees {n}");
        });
        _ch.On(MsgType.PlayerLeft, _ => { });
        _ch.On(MsgType.Snapshot, p =>
        {
            using var r = new BinaryReader(new MemoryStream(p));
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) _upgrades[r.ReadString()] = r.ReadInt32();
            _gotSnapshot = true;
            Program.Say($"{_name}: snapshot with {n} upgrades");
        });
        _ch.On(MsgType.StatSync, p =>
        {
            var host = new double[StatCount];
            for (int i = 0; i < StatCount; i++) host[i] = BitConverter.ToDouble(p, i * 8);
            var v = _wallet.OnSync(host, BitConverter.ToUInt32(p, StatCount * 8));
            Array.Copy(v, _shown, StatCount);
            if (!_synced) Program.Say($"{_name}: team wallet {_shown[0]:0.##} coins");
            _synced = true;
        });
        _ch.On(MsgType.HarvestSnapshot, p => _harvestSnapshotIds += BitConverter.ToInt32(p, 4));
        _ch.On(MsgType.UnlockSnapshot, p => _unlockSnapshotItems += BitConverter.ToInt32(p, 0));
        _ch.On(MsgType.Harvest, p =>
        {
            _relayedHarvests++;
            if (HarvestMsg.TryDecode(p, out var h) && _ch.From?.RemoteSession == _hostSession) { _lastHostPick = h; _harvestCursor = 0; }
        });
        _ch.On(MsgType.Unlock, _ => _relayedUnlocks++);
        _ch.On(MsgType.UpgradeLevel, p =>
        {
            _relayedUpgrades++;
            var id = Encoding.UTF8.GetString(p, 4, p.Length - 4);
            _upgrades[id] = Math.Max(_upgrades.TryGetValue(id, out var l) ? l : 0, BitConverter.ToInt32(p, 0));
        });
    }

    private static byte[] Info(uint session, string name)
    {
        var n = Encoding.UTF8.GetBytes(name);
        var b = new byte[4 + n.Length];
        BitConverter.TryWriteBytes(b, session);
        n.CopyTo(b, 4);
        return b;
    }

    public void Tick(double now)
    {
        _net.Tick();
        while (_net.Incoming.TryDequeue(out var s))
            if (s.Session == _hostSession) { _hostPos = s; _haveHostPos = true; }
        _ch.Tick();

        if (_hostSession != 0 && !_gotSnapshot && now >= _nextHello)
        {
            _nextHello = now + 5;
            _ch.Send(MsgType.Hello, BitConverter.GetBytes(_nonce));
        }

        if (now >= _nextPos)
        {
            _nextPos = now + 0.05;
            SendPosition();
        }

        if (_synced && now >= _nextStat && _wallet.HasUnsent)
        {
            _nextStat = now + 0.25;
            var d = _wallet.TakeUnsent();
            var b = new byte[StatCount * 8];
            for (int i = 0; i < StatCount; i++) BitConverter.TryWriteBytes(b.AsSpan(i * 8), d[i]);
            _wallet.MarkSent(_ch.Send(MsgType.StatDelta, b), d);
        }
    }

    /// <summary>Walk in a circle around the host (each bot on its own radius).</summary>
    private void SendPosition()
    {
        if (!_haveHostPos) { _net.Send(new PlayerState { Session = _ch.Session, Seq = ++_seq, SentTime = Peer.Now }); return; }
        float radius = 3f + 1.5f * _index;
        float speed = 2.5f; // m/s
        _angle += speed / radius * 0.05f;
        float cx = _hostPos.Px, cz = _hostPos.Pz;
        float x = cx + radius * MathF.Cos(_angle + _index * 2.1f);
        float z = cz + radius * MathF.Sin(_angle + _index * 2.1f);
        // Facing along the circle.
        float yaw = (float)(Math.Atan2(-MathF.Sin(_angle + _index * 2.1f), MathF.Cos(_angle + _index * 2.1f)) * 180 / Math.PI);
        float vx = -speed * MathF.Sin(_angle + _index * 2.1f), vz = speed * MathF.Cos(_angle + _index * 2.1f);
        _net.Send(new PlayerState
        {
            Session = _ch.Session, Seq = ++_seq, SentTime = Peer.Now,
            Px = x, Py = _hostPos.Py, Pz = z, Vx = vx, Vz = vz, Yaw = yaw, Pitch = 0,
        });
    }

    private void Local(int stat, double d)
    {
        _shown[stat] += d;
        _wallet.Local(stat, d);
    }

    public void Command(char k)
    {
        if (!_synced) { if (_index == 0) Program.Say("Bots aren't synced with your world yet."); return; }
        switch (k)
        {
            case 'e':
                Local(0, 50);
                Program.Say($"{_name}: earned 50 coins");
                break;
            case 's':
                if (_shown[0] < 20) { Program.Say($"{_name}: can't afford 20 coins ({_shown[0]:0.##})"); break; }
                Local(0, -20);
                Program.Say($"{_name}: spent 20 coins");
                break;
            case 'h':
                if (_lastHostPick is not HarvestMsg h) { if (_index == 0) Program.Say("Pick a carrot yourself first, so the bots know where carrots are."); break; }
                // Pick 10 carrots in the same chunk as yours, spread out from it (IDs are chunk*4096 + slot, and
                // slots near each other are usually close by). Each bot takes its own slots.
                var sentIds = new List<int>();
                int chunkBase = h.PersistentId / 4096 * 4096;
                for (int i = 0; i < 10; i++)
                {
                    var m = h;
                    int slot = (h.PersistentId - chunkBase + 7 + (_index * 10 + i + _harvestCursor * 70) * 13) % 4096;
                    m.PersistentId = chunkBase + slot;
                    _ch.Send(MsgType.Harvest, m.Encode());
                    sentIds.Add(m.PersistentId);
                }
                _harvestCursor++;
                Program.Say($"{_name}: picked 10 carrots: {string.Join(",", sentIds.Take(5))}...");
                break;
            case 'u':
                if (_index != 0) break; // one bot buys, the others should receive it
                if (_upgrades.Count == 0) { Program.Say("No upgrades known yet."); break; }
                var (id, lvl) = _upgrades.OrderBy(u => u.Value).ThenBy(u => u.Key).First();
                var name = Encoding.UTF8.GetBytes(id);
                var b = new byte[4 + name.Length];
                BitConverter.TryWriteBytes(b, lvl + 1);
                name.CopyTo(b, 4);
                _ch.Send(MsgType.UpgradeLevel, b);
                _upgrades[id] = lvl + 1;
                Program.Say($"{_name}: bought upgrade {id} level {lvl + 1} (free, for testing)");
                break;
        }
    }

    public string StatusLine()
    {
        var link = _net.Links.FirstOrDefault();
        string state = _net.HostFull ? "GAME FULL"
                     : link == null || link.RemoteSession == 0 ? "waiting for host"
                     : Peer.Now - link.LastReceive > 4 ? "host silent"
                     : _synced ? "synced" : "connected";
        return $"{_name,-6} {state,-16} host {_hostName,-14} coins {_shown[0],9:0.##}  pending {_ch.PendingCount,3}  " +
               $"got: carrots {_harvestSnapshotIds}+{_relayedHarvests}  unlocks {_unlockSnapshotItems}+{_relayedUnlocks}  upgrades {_upgrades.Count}/{_relayedUpgrades}";
    }

    public void Dispose() => _net.Dispose();
}
