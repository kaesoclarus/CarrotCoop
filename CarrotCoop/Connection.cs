using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace CarrotCoop;

/// <summary>
/// Who's playing: everyone's name (by session ID), who joined or left, and the health of each link.
///
/// Names travel as PlayerInfo messages: each game sends its own name to whoever it links to; the host passes
/// joiners' names on to the other joiners and tells a new joiner about everyone already there. The host also
/// announces when a joiner drops (PlayerLeft).
/// </summary>
internal static class Connection
{
    private const double TimeoutSeconds = 4.0;
    private const double ResyncAfterSeconds = 10.0; // a gap this long may have lost messages: resync the joiner

    private static readonly Dictionary<uint, string> Names = new();
    private static readonly HashSet<uint> Present = new();
    private static readonly Dictionary<Link, double> LostAt = new();
    private static bool _warnedVersion, _warnedFull;

    private static string _configuredName;

    /// <summary>Our own name, as shown to the others: the configured one, else our Steam name, else the Windows user.</summary>
    public static string LocalName =>
        !string.IsNullOrWhiteSpace(_configuredName) ? _configuredName.Trim()
        : Net?.LocalName is { Length: > 0 } steamName ? steamName
        : Environment.UserName is { Length: > 0 } user ? user : "Player";

    private static Peer Net => Plugin.Net;
    private static ReliableChannel Channel => Plugin.Reliable;

    /// <summary>Anyone connected right now.</summary>
    public static bool Connected => Net.Links.Any(l => l.Alive);
    /// <summary>Players in the game right now, us included.</summary>
    public static int PlayerCount => Present.Count + 1;

    /// <summary>Names of everyone else in the game right now.</summary>
    public static IEnumerable<string> OthersPresent => Present.Select(NameOf);

    public static IEnumerable<uint> SessionsPresent => Present.ToArray();

    public static string NameOf(uint session) =>
        Names.TryGetValue(session, out var n) ? n : "A player";

    private static string NameOf(Link l) =>
        l.RemoteSession != 0 && Names.TryGetValue(l.RemoteSession, out var n) ? n : Net.NameOf(l) ?? "A player";

    public static void Register(Peer net, ReliableChannel ch, string configuredName)
    {
        _configuredName = configuredName;
        net.LinkSessionChanged += OnLinkSession;
        net.LinkRemoved += OnLinkRemoved;
        ch.On(MsgType.PlayerInfo, OnPlayerInfo);
        ch.On(MsgType.PlayerLeft, OnPlayerLeft);
        ch.OnGap = l => { if (net.Mode == NetMode.Join) Economy.RequestResync(); };
    }

    // ---- Wire --------------------------------------------------------------------------------------

    internal static byte[] EncodeInfo(uint session, string name)
    {
        var n = Encoding.UTF8.GetBytes(name.Length > 64 ? name[..64] : name);
        var b = new byte[4 + n.Length];
        BitConverter.TryWriteBytes(b, session);
        n.CopyTo(b, 4);
        return b;
    }

    // ---- Events ------------------------------------------------------------------------------------

    private static void OnLinkSession(Link l, bool first)
    {
        // Introduce ourselves; the host also introduces everyone already in the game.
        Channel.SendTo(l, MsgType.PlayerInfo, EncodeInfo(Channel.Session, LocalName));
        if (Net.Mode == NetMode.Host)
            foreach (var other in Net.Links)
                if (other != l && other.RemoteSession != 0 && Present.Contains(other.RemoteSession))
                    Channel.SendTo(l, MsgType.PlayerInfo, EncodeInfo(other.RemoteSession, NameOf(other)));

        if (!first)
        {
            Hud.Show($"{NameOf(l)}'s game restarted.");
            if (Net.Mode == NetMode.Join) Economy.RequestResync();
        }
    }

    private static void OnLinkRemoved(Link l)
    {
        LostAt.Remove(l);
        if (l.RemoteSession != 0) Present.Remove(l.RemoteSession);
    }

    private static void OnPlayerInfo(byte[] p)
    {
        if (p.Length < 4) return;
        uint session = BitConverter.ToUInt32(p, 0);
        string name = Encoding.UTF8.GetString(p, 4, p.Length - 4);
        if (session == Channel.Session || session == 0) return;
        Names[session] = name;
        if (!Present.Add(session)) return; // already here (a re-introduction)

        var from = Channel.From;
        if (Net.Mode == NetMode.Host)
            Hud.Show($"{name} joined your world ({PlayerCount}/{Net.MaxPlayers}).");
        else if (from != null && from.RemoteSession == session)
            Hud.Show($"Connected to {name}'s world.");
        else
            Hud.Show($"{name} joined ({PlayerCount} players).");
    }

    private static void OnPlayerLeft(byte[] p)
    {
        if (p.Length < 4) return;
        uint session = BitConverter.ToUInt32(p, 0);
        if (!Present.Remove(session)) return;
        Hud.Show($"{NameOf(session)} left.");
        Ghosts.Remove(session);
    }

    // ---- Per frame ---------------------------------------------------------------------------------

    public static void Tick()
    {
        var net = Net;
        if (net.Mode == NetMode.Echo) return;
        double now = Peer.Now;

        if (net.ForeignVersionSeen && !_warnedVersion)
        {
            _warnedVersion = true;
            Hud.Show("Another player has a different CarrotCoop version. Everyone needs the same one.", warn: true, seconds: 15);
        }
        if (net.HostFull && !_warnedFull)
        {
            _warnedFull = true;
            Hud.Show("That game is full.", warn: true, seconds: 10);
        }

        foreach (var l in net.Links)
        {
            bool alive = l.LastReceive > 0 && now - l.LastReceive < TimeoutSeconds;
            if (alive == l.Alive) continue;
            l.Alive = alive;
            if (alive)
            {
                if (!LostAt.Remove(l, out var lost)) continue; // first contact: PlayerInfo announces it
                Hud.Show(net.Mode == NetMode.Join ? $"Reconnected to {NameOf(l)}." : $"{NameOf(l)} is back.");
                if (net.Mode == NetMode.Host && l.RemoteSession != 0)
                {
                    Present.Add(l.RemoteSession);
                    Channel.Broadcast(MsgType.PlayerInfo, EncodeInfo(l.RemoteSession, NameOf(l)), except: l);
                }
                if (net.Mode == NetMode.Join && now - lost > ResyncAfterSeconds) Economy.RequestResync();
            }
            else
            {
                LostAt[l] = now;
                Hud.Show(net.Mode == NetMode.Join ? $"Lost connection to {NameOf(l)}." : $"{NameOf(l)} disconnected.", warn: true);
                if (net.Mode == NetMode.Host && l.RemoteSession != 0)
                {
                    Present.Remove(l.RemoteSession);
                    Channel.Broadcast(MsgType.PlayerLeft, BitConverter.GetBytes(l.RemoteSession), except: l);
                }
            }
        }
    }
}
