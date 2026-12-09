using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace CarrotCoop;

/// <summary>
/// Steam peer-to-peer transport (ISteamNetworkingMessages). No IP addresses or port forwarding: Steam relays the
/// traffic. Calls the game's own steam_api64.dll directly through its flat C API, so it doesn't depend on
/// which Steamworks.NET wrappers survived the IL2CPP build. Links are keyed by SteamID64.
///
/// While hosting with a free slot it advertises itself through Steam rich presence: friends see "Join Game" on
/// you in their Steam friends list, and other CarrotCoop players see you in <see cref="HostingFriends"/>.
///
/// Opening a session: Steam only delivers messages from someone you have sent to, or whose session request
/// you accepted. Both are covered: a host sends a tiny probe to every Steam friend who is in this game, and a
/// session-request hook accepts friends (or anyone, if AllowStrangers is on).
///
/// Main thread only: Steam is polled from Tick().
/// </summary>
internal sealed unsafe class SteamPeer : Peer
{
    private const string Lib = "steam_api64";
    private const int IdentitySize = 136;            // sizeof(SteamNetworkingIdentity)
    private const int MsgDataOffset = 0;             // SteamNetworkingMessage_t.m_pData
    private const int MsgSizeOffset = 8;             //                          .m_cbSize
    private const int MsgPeerOffset = 16;            //                          .m_identityPeer
    private const int SendUnreliableNoNagleAutoRestart = 1 | 32;
    private const int ConfigCallbackSessionRequest = 204; // k_ESteamNetworkingConfig_Callback_MessagesSessionRequest
    private const int FriendFlagImmediate = 4;
    private const int RelationshipFriend = 3;
    private const int Channel = 0;

    private static SteamPeer _instance;

    /// <summary>Auto mode: start as host, switch to joining when the player picks a friend to join.</summary>
    public bool Auto { get; }
    /// <summary>Friends in this game who are hosting CarrotCoop with a free slot (refreshed every few seconds).</summary>
    public IReadOnlyList<(ulong Id, string Name)> HostingFriends => _hostingFriends;
    public bool IsReady => Ready;
    /// <summary>Someone has joined us, or we're joining someone.</summary>
    public bool Busy => Mode == NetMode.Join || Links.Count > 0;
    public bool IsFull => Mode == NetMode.Host && Links.Count >= MaxPlayers - 1;

    public override string NameOf(Link link) => link.Key is ulong id ? FriendName(id) : null;
    public override ulong LocalId => _me;
    public override string LocalName => _friends != IntPtr.Zero ? Utf8(SteamAPI_ISteamFriends_GetPersonaName(_friends)) : null;

    private readonly string _hostSpec;
    private readonly bool _allowStrangers;
    private IntPtr _user, _friends, _utils, _msgs, _netUtils, _apps;
    private ulong _me, _host, _pendingJoin;
    private uint _appId;
    private double _nextInitTry, _nextResolve, _nextPresence, _nextFriendScan;
    private bool _warnedResolve;
    private double _nextSessionCheck;
    private int _closedLogged;
    private readonly Dictionary<ulong, double> _stuckSince = new();
    private const double StuckAfter = 45;     // a Steam session still setting up after this long is stuck: start over
    private string _presenceState;
    private List<(ulong, string)> _hostingFriends = new();
    private readonly Dictionary<ulong, string> _names = new();
    private readonly IntPtr[] _batch = new IntPtr[64];

    public SteamPeer(NetMode mode, string hostSpec, bool allowStrangers)
    {
        Auto = mode == NetMode.Auto;
        if (Auto) mode = NetMode.Host;
        if (mode != NetMode.Host && mode != NetMode.Join) throw new ArgumentException("Steam transport needs Auto, Host or Join mode");
        Mode = mode;
        _hostSpec = (hostSpec ?? "").Trim();
        _allowStrangers = allowStrangers;
        if (mode == NetMode.Join && _hostSpec.Length == 0)
            throw new ArgumentException("Join over Steam needs HostAddress set to the host's Steam name or SteamID64 (or use Mode = Auto)");
        Status = "Steam: waiting for Steam to start";
        EnsureResolver();
        _instance = this;

        // Started from "Join Game" in the Steam friends list: Steam puts our connect string on the command line.
        if (Auto)
        {
            ulong id = JoinString.Parse(Environment.CommandLine);
            if (id == 0) id = JoinString.Parse(Marshal.PtrToStringUni(GetCommandLineW()) ?? "");
            if (id != 0)
            {
                _pendingJoin = id;
                Plugin.Logger.LogInfo($"Launched from a Steam join request for {id}.");
            }
        }
    }

    // ---- Setup -------------------------------------------------------------------------------------

    private static bool _resolverSet;
    private static void EnsureResolver()
    {
        if (_resolverSet) return;
        _resolverSet = true;
        // Use the steam_api64.dll the game already loaded rather than searching for another copy.
        NativeLibrary.SetDllImportResolver(typeof(SteamPeer).Assembly, Resolve);
    }

    private static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;
        var h = GetModuleHandleW(Lib + ".dll");
        return h != IntPtr.Zero ? h : NativeLibrary.Load(Lib, asm, path);
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32")]
    private static extern IntPtr GetCommandLineW();

    private bool Ready => _msgs != IntPtr.Zero;

    private bool TryInit()
    {
        _user = SteamAPI_SteamUser_v023();
        _friends = SteamAPI_SteamFriends_v018();
        _utils = SteamAPI_SteamUtils_v010();
        _msgs = SteamAPI_SteamNetworkingMessages_SteamAPI_v002();
        _netUtils = SteamAPI_SteamNetworkingUtils_SteamAPI_v004();
        _apps = SteamAPI_SteamApps_v008();
        if (_user == IntPtr.Zero || _friends == IntPtr.Zero || _utils == IntPtr.Zero || _msgs == IntPtr.Zero || _netUtils == IntPtr.Zero)
        {
            _msgs = IntPtr.Zero;
            return false;
        }
        _me = SteamAPI_ISteamUser_GetSteamID(_user);
        _appId = SteamAPI_ISteamUtils_GetAppID(_utils);
        SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess(_netUtils);

        delegate* unmanaged[Cdecl]<IntPtr, void> cb = &OnSessionRequest;
        bool hooked = SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValuePtr(_netUtils, ConfigCallbackSessionRequest, (IntPtr)cb);

        // Steam's own launch parameters (steam://run/<app>//<args>) are another place a join request can arrive.
        if (Auto && _pendingJoin == 0 && _apps != IntPtr.Zero)
        {
            ulong id = JoinString.Parse(LaunchCommandLine());
            if (id != 0) { _pendingJoin = id; Plugin.Logger.LogInfo($"Steam launch parameters ask to join {id}."); }
        }

        string name = LocalName;
        Status = Mode == NetMode.Host ? $"Steam: hosting as {name}" : $"Steam: {name} joining '{_hostSpec}'";
        Plugin.Logger.LogInfo($"Steam ready: {name} ({_me}), app {_appId}; session hook {(hooked ? "on" : "unavailable, using friend probes only")}.");
        return true;
    }

    // ---- Per frame ---------------------------------------------------------------------------------

    public override void Tick()
    {
        double now = Now;
        if (!Ready)
        {
            if (now < _nextInitTry) return;
            _nextInitTry = now + 2;
            if (!TryInit()) return;
            if (Mode == NetMode.Host)
                Hud.Show($"CarrotCoop: friends can join you from their Steam friends list (up to {MaxPlayers} players).");
        }

        if (_pendingJoin != 0)
        {
            ulong id = _pendingJoin;
            _pendingJoin = 0;
            JoinFriend(id);
        }

        if (Mode == NetMode.Join && _host == 0 && now >= _nextResolve)
        {
            _nextResolve = now + 5;
            ulong id = ResolveHost();
            if (id != 0) BeginJoin(id);
            else if (!_warnedResolve)
            {
                _warnedResolve = true;
                Hud.Show($"CarrotCoop: no Steam friend named '{_hostSpec}' found. Check HostAddress in the settings.", warn: true);
            }
        }

        if (now >= _nextFriendScan)
        {
            _nextFriendScan = now + 3;
            ScanFriends(out var inGame);
            // Host with room: knock on the door of every friend who is playing this game. Sending to them opens our
            // side of the session, so their packets get through. This is what lets players in: Steam's session
            // request hook has never been seen to fire (0.19.3 relied on it, and nobody could join).
            if (Mode == NetMode.Host && !IsFull)
                foreach (var f in inGame)
                    if (Find(f) == null) SendTo((object)f, Probe);
        }

        if (now >= _nextSessionCheck) { _nextSessionCheck = now + 2; ClearStuckSessions(now, Mode == NetMode.Host ? null : _host); }

        UpdatePresence(now);
        Receive();
        base.Tick(); // drops joiners that went silent
    }

    /// <summary>
    /// On the main menu: get Steam ready and keep the list of friends who are hosting up to date. Nothing else (no
    /// packets, no "Join Game" entry for us) until a world is loaded.
    /// </summary>
    public void MenuTick()
    {
        double now = Now;
        if (!Ready)
        {
            if (now < _nextInitTry) return;
            _nextInitTry = now + 2;
            if (!TryInit()) return;
        }
        if (now >= _nextFriendScan)
        {
            _nextFriendScan = now + 3;
            ScanFriends(out _);
        }
    }

    /// <summary>A join waiting for the world to load (from the command line, an invite or the menu prompt).</summary>
    public ulong PendingJoin => _pendingJoin;

    public void QueueJoin(ulong id) { if (id != _me) _pendingJoin = id; }

    /// <summary>Auto mode: the host we joined is gone; back to hosting our own (nobody linked).</summary>
    public void LeaveHost()
    {
        if (!Auto || Mode != NetMode.Join) return;
        Plugin.Logger.LogInfo($"Left {FriendName(_host)}'s game; hosting our own again.");
        ClearLinks();
        Mode = NetMode.Host;
        _host = 0;
        _pendingJoin = 0;
        HostFull = false;
        _nextPresence = 0;
        Status = $"Steam: hosting as {LocalName}";
    }

    public string NameOf(ulong id) => FriendName(id);

    /// <summary>Join a friend who is hosting (Auto mode). False if someone has already joined us.</summary>
    public bool JoinFriend(ulong id)
    {
        if (id == _me) return false;
        if (Mode == NetMode.Join && _host == id) return true;
        if (Mode == NetMode.Host && Links.Count > 0)
        {
            Hud.Show($"Can't join {FriendName(id)}: other players are already in your world.", warn: true);
            return false;
        }
        ClearLinks();
        Mode = NetMode.Join;
        BeginJoin(id);
        return true;
    }

    private void BeginJoin(ulong id)
    {
        _host = id;
        Connect((object)id);
        HostFull = false;
        Status = $"Steam: joining {FriendName(id)}";
        _nextPresence = 0;
        Hud.Show($"Joining {FriendName(id)}...");
        Plugin.Logger.LogInfo($"Joining host {FriendName(id)} ({id}) over Steam.");
    }

    private void Receive()
    {
        int n;
        do
        {
            fixed (IntPtr* batch = _batch)
                n = SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel(_msgs, Channel, batch, _batch.Length);
            double now = Now;
            for (int i = 0; i < n; i++)
            {
                var m = (byte*)_batch[i];
                try
                {
                    ulong from = SteamAPI_SteamNetworkingIdentity_GetSteamID64(m + MsgPeerOffset);
                    var data = new ReadOnlySpan<byte>(*(void**)(m + MsgDataOffset), *(int*)(m + MsgSizeOffset));
                    if (data.Length < 4 || data[0] != (byte)'Q' || data[1] != (byte)'C') continue;
                    Handle((object)from, data.ToArray(), now);
                }
                finally { SteamAPI_SteamNetworkingMessage_t_Release((IntPtr)m); }
            }
        } while (n == _batch.Length);
    }

    protected override void SendTo(object key, byte[] data)
    {
        if (!Ready || key is not ulong id) return;
        byte* identity = stackalloc byte[IdentitySize];
        new Span<byte>(identity, IdentitySize).Clear();
        SteamAPI_SteamNetworkingIdentity_SetSteamID64(identity, id);
        fixed (byte* p = data)
            SteamAPI_ISteamNetworkingMessages_SendMessageToUser(_msgs, identity, p, (uint)data.Length, SendUnreliableNoNagleAutoRestart, Channel);
    }

    // ---- Stuck sessions ----------------------------------------------------------------------------------

    private const int StateConnecting = 1, StateFindingRoute = 2, StateConnected = 3, StateClosedByPeer = 4, StateProblem = 5;

    /// <summary>
    /// Steam keeps one session per player. One that never finishes setting up (both ends opened it at once, or an
    /// earlier try died half-way) makes Steam drop every new attempt from that player. So a session to someone we
    /// haven't heard from that is still setting up after <see cref="StuckAfter"/> s, or that has failed, is closed:
    /// the next packet starts a clean one. A normal join is set up within a few seconds; 0.19.3 used 15 s and cut
    /// off joins that were still being set up. Host: everyone it has a session with but no working link; joiner: the host.
    /// </summary>
    private void ClearStuckSessions(double now, ulong? only)
    {
        var check = new List<ulong>();
        if (only is ulong h) { if (h != 0) check.Add(h); }
        else
        {
            ScanFriends(out var inGame);
            check.AddRange(inGame);
            foreach (var id in _stuckSince.Keys) if (!check.Contains(id)) check.Add(id);
        }
        byte* identity = stackalloc byte[IdentitySize];
        foreach (var id in check)
        {
            var l = Find((object)id);
            if (l != null && l.LastReceive > 0 && now - l.LastReceive < 5) { _stuckSince.Remove(id); continue; } // working
            new Span<byte>(identity, IdentitySize).Clear();
            SteamAPI_SteamNetworkingIdentity_SetSteamID64(identity, id);
            int state;
            try { state = SteamAPI_ISteamNetworkingMessages_GetSessionConnectionInfo(_msgs, identity, null, null); }
            catch { return; }
            bool failed = state == StateClosedByPeer || state == StateProblem;
            bool settingUp = state == StateConnecting || state == StateFindingRoute;
            if (!failed && !settingUp) { _stuckSince.Remove(id); continue; }
            if (!_stuckSince.TryGetValue(id, out var since)) { _stuckSince[id] = since = now; }
            if (!failed && now - since < StuckAfter) continue;
            SteamAPI_ISteamNetworkingMessages_CloseSessionWithUser(_msgs, identity);
            _stuckSince.Remove(id);
            if (!failed || _closedLogged++ < 5) Plugin.Logger.LogInfo($"Steam: the connection with {FriendName(id)} {(failed ? "had failed" : $"was stuck setting up for {now - since:0} s")}; closed it so it can start over.");
        }
    }

    // ---- Rich presence: the "Join Game" entry in friends' Steam lists ----------------------------------

    private const string KeyConnect = "connect", KeyRole = "carrotcoop", KeyStatus = "status";

    private void UpdatePresence(double now)
    {
        string state = Mode == NetMode.Join ? "guest" : IsFull ? "full" : "host";
        string status = Mode == NetMode.Join ? $"Playing CarrotCoop with {FriendName(_host)}"
                      : $"Hosting CarrotCoop ({Links.Count + 1}/{MaxPlayers})";
        // Re-assert now and then too: the game may reset rich presence when it sets its own status.
        if (state + status == _presenceState && now < _nextPresence) return;
        _presenceState = state + status;
        _nextPresence = now + 15;

        SetPresence(KeyRole, state);
        SetPresence(KeyConnect, state == "host" ? JoinString.Make(_me) : "");
        SetPresence(KeyStatus, status);
    }

    private void SetPresence(string key, string value)
    {
        var k = Encoding.UTF8.GetBytes(key + "\0");
        var v = Encoding.UTF8.GetBytes(value + "\0");
        fixed (byte* pk = k, pv = v) SteamAPI_ISteamFriends_SetRichPresence(_friends, pk, pv);
    }

    private string FriendPresence(ulong id, string key)
    {
        var k = Encoding.UTF8.GetBytes(key + "\0");
        fixed (byte* pk = k) return Utf8((IntPtr)SteamAPI_ISteamFriends_GetFriendRichPresence(_friends, id, pk));
    }

    private string LaunchCommandLine()
    {
        var buf = new byte[1024];
        fixed (byte* p = buf)
        {
            int n = SteamAPI_ISteamApps_GetLaunchCommandLine(_apps, p, buf.Length);
            return n > 0 ? Encoding.UTF8.GetString(buf, 0, Math.Min(n, buf.Length)).TrimEnd('\0') : "";
        }
    }

    // ---- Session requests (called by Steam during the game's SteamAPI_RunCallbacks, main thread) ------

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSessionRequest(IntPtr request)
    {
        try
        {
            var self = _instance;
            if (self == null || !self.Ready) return;
            var identity = (byte*)request; // SteamNetworkingMessagesSessionRequest_t starts with the identity
            ulong from = SteamAPI_SteamNetworkingIdentity_GetSteamID64(identity);
            bool friend = SteamAPI_ISteamFriends_GetFriendRelationship(self._friends, from) == RelationshipFriend;
            // A full host still accepts the session: the "game is full" reply needs it. Player slots are enforced
            // when packets arrive (Peer.MayCreateLink).
            bool accept = self.Mode == NetMode.Join ? from == self._host : self._allowStrangers || friend;
            if (accept) SteamAPI_ISteamNetworkingMessages_AcceptSessionWithUser(self._msgs, identity);
            Plugin.Logger.LogInfo($"Steam session request from {self.FriendName(from)} ({from}): {(accept ? "accepted" : "ignored")}");
        }
        catch { /* never throw into native code */ }
    }

    // ---- Inviting friends --------------------------------------------------------------------------

    /// <summary>Hosting with a free place: friends can be invited.</summary>
    public bool CanInvite => Ready && Mode == NetMode.Host && !IsFull;

    /// <summary>Steam's own invite window, listing all friends. False if the Steam overlay is off.</summary>
    public bool OpenInviteWindow()
    {
        if (!CanInvite || !SteamAPI_ISteamUtils_IsOverlayEnabled(_utils)) return false;
        var s = Encoding.UTF8.GetBytes(JoinString.Make(_me) + "\0");
        fixed (byte* p = s) SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialogConnectString(_friends, p);
        Plugin.Logger.LogInfo("Opened Steam's invite window.");
        return true;
    }

    /// <summary>Friends who are online and not in this game (for inviting without the overlay).</summary>
    public List<(ulong Id, string Name)> OnlineFriends(int max)
    {
        var list = new List<(ulong, string)>();
        if (!Ready) return list;
        byte* info = stackalloc byte[32];
        int count = SteamAPI_ISteamFriends_GetFriendCount(_friends, FriendFlagImmediate);
        for (int i = 0; i < count && list.Count < max; i++)
        {
            ulong f = SteamAPI_ISteamFriends_GetFriendByIndex(_friends, i, FriendFlagImmediate);
            if (SteamAPI_ISteamFriends_GetFriendPersonaState(_friends, f) == 0) continue; // offline
            if (SteamAPI_ISteamFriends_GetFriendGamePlayed(_friends, f, info) && (uint)(*(ulong*)info & 0xFFFFFF) == _appId) continue;
            list.Add((f, FriendName(f)));
        }
        list.Sort((a, b) => string.Compare(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    /// <summary>Send one friend a Steam invite. Accepting it starts the game (if needed) and joins us.</summary>
    public bool Invite(ulong friend)
    {
        if (!CanInvite) return false;
        var s = Encoding.UTF8.GetBytes(JoinString.Make(_me) + "\0");
        bool ok;
        fixed (byte* p = s) ok = SteamAPI_ISteamFriends_InviteUserToGame(_friends, friend, p);
        Plugin.Logger.LogInfo($"Invited {FriendName(friend)}: {(ok ? "sent" : "Steam refused")}.");
        return ok;
    }

    // ---- Friends -----------------------------------------------------------------------------------

    private ulong ResolveHost()
    {
        if (JoinString.TryParseSteamId(_hostSpec, out var id)) return id;
        ulong partial = 0;
        int partialCount = 0;
        int count = SteamAPI_ISteamFriends_GetFriendCount(_friends, FriendFlagImmediate);
        for (int i = 0; i < count; i++)
        {
            ulong f = SteamAPI_ISteamFriends_GetFriendByIndex(_friends, i, FriendFlagImmediate);
            string name = FriendName(f);
            if (string.Equals(name, _hostSpec, StringComparison.OrdinalIgnoreCase)) return f;
            if (name.IndexOf(_hostSpec, StringComparison.OrdinalIgnoreCase) >= 0) { partial = f; partialCount++; }
        }
        return partialCount == 1 ? partial : 0;
    }

    /// <summary>Find friends playing this game; note which of them are hosting CarrotCoop with a free slot.</summary>
    private void ScanFriends(out List<ulong> inGame)
    {
        inGame = new List<ulong>();
        var hosting = new List<(ulong, string)>();
        byte* info = stackalloc byte[32]; // FriendGameInfo_t (24 bytes)
        int count = SteamAPI_ISteamFriends_GetFriendCount(_friends, FriendFlagImmediate);
        for (int i = 0; i < count; i++)
        {
            ulong f = SteamAPI_ISteamFriends_GetFriendByIndex(_friends, i, FriendFlagImmediate);
            if (!SteamAPI_ISteamFriends_GetFriendGamePlayed(_friends, f, info) || (uint)(*(ulong*)info & 0xFFFFFF) != _appId)
                continue;
            inGame.Add(f);
            if (FriendPresence(f, KeyRole) == "host") hosting.Add((f, FriendName(f)));
        }
        _hostingFriends = hosting;
    }

    private string FriendName(ulong id)
    {
        if (id == 0) return "a player";
        if (_friends == IntPtr.Zero) return id.ToString();
        try
        {
            string n = Utf8(SteamAPI_ISteamFriends_GetFriendPersonaName(_friends, id));
            if (n.Length > 0 && n != "[unknown]") _names[id] = n;
            return _names.TryGetValue(id, out var cached) ? cached : n.Length > 0 ? n : id.ToString();
        }
        catch { return id.ToString(); }
    }

    private static string Utf8(IntPtr p) => p == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(p) ?? "";

    public override void Dispose()
    {
        if (_instance == this) _instance = null;
        if (_netUtils != IntPtr.Zero) SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValuePtr(_netUtils, ConfigCallbackSessionRequest, IntPtr.Zero);
        if (_friends != IntPtr.Zero) SteamAPI_ISteamFriends_ClearRichPresence(_friends);
    }

    // ---- steam_api64 flat API ----------------------------------------------------------------------

    [DllImport(Lib)] private static extern IntPtr SteamAPI_SteamUser_v023();
    [DllImport(Lib)] private static extern IntPtr SteamAPI_SteamFriends_v018();
    [DllImport(Lib)] private static extern IntPtr SteamAPI_SteamUtils_v010();
    [DllImport(Lib)] private static extern IntPtr SteamAPI_SteamApps_v008();
    [DllImport(Lib)] private static extern IntPtr SteamAPI_SteamNetworkingMessages_SteamAPI_v002();
    [DllImport(Lib)] private static extern IntPtr SteamAPI_SteamNetworkingUtils_SteamAPI_v004();
    [DllImport(Lib)] private static extern ulong SteamAPI_ISteamUser_GetSteamID(IntPtr self);
    [DllImport(Lib)] private static extern uint SteamAPI_ISteamUtils_GetAppID(IntPtr self);
    [DllImport(Lib)] private static extern int SteamAPI_ISteamApps_GetLaunchCommandLine(IntPtr self, byte* buffer, int size);
    [DllImport(Lib)] private static extern IntPtr SteamAPI_ISteamFriends_GetPersonaName(IntPtr self);
    [DllImport(Lib)] private static extern int SteamAPI_ISteamFriends_GetFriendCount(IntPtr self, int flags);
    [DllImport(Lib)] private static extern ulong SteamAPI_ISteamFriends_GetFriendByIndex(IntPtr self, int index, int flags);
    [DllImport(Lib)] private static extern IntPtr SteamAPI_ISteamFriends_GetFriendPersonaName(IntPtr self, ulong id);
    [DllImport(Lib)] private static extern int SteamAPI_ISteamFriends_GetFriendRelationship(IntPtr self, ulong id);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamFriends_GetFriendGamePlayed(IntPtr self, ulong id, byte* info);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamFriends_SetRichPresence(IntPtr self, byte* key, byte* value);
    [DllImport(Lib)] private static extern byte* SteamAPI_ISteamFriends_GetFriendRichPresence(IntPtr self, ulong id, byte* key);
    [DllImport(Lib)] private static extern void SteamAPI_ISteamFriends_ClearRichPresence(IntPtr self);
    [DllImport(Lib)] private static extern void SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialogConnectString(IntPtr self, byte* connect);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamFriends_InviteUserToGame(IntPtr self, ulong friend, byte* connect);
    [DllImport(Lib)] private static extern int SteamAPI_ISteamFriends_GetFriendPersonaState(IntPtr self, ulong id);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamUtils_IsOverlayEnabled(IntPtr self);
    [DllImport(Lib)] private static extern int SteamAPI_ISteamNetworkingMessages_SendMessageToUser(IntPtr self, byte* identity, byte* data, uint size, int flags, int channel);
    [DllImport(Lib)] private static extern int SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel(IntPtr self, int channel, IntPtr* messages, int max);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamNetworkingMessages_AcceptSessionWithUser(IntPtr self, byte* identity);
    [DllImport(Lib)] private static extern void SteamAPI_SteamNetworkingMessage_t_Release(IntPtr message);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamNetworkingMessages_CloseSessionWithUser(IntPtr self, byte* identity);
    [DllImport(Lib)] private static extern int SteamAPI_ISteamNetworkingMessages_GetSessionConnectionInfo(IntPtr self, byte* identity, byte* info, byte* status);
    [DllImport(Lib)] private static extern void SteamAPI_SteamNetworkingIdentity_SetSteamID64(byte* identity, ulong id);
    [DllImport(Lib)] private static extern ulong SteamAPI_SteamNetworkingIdentity_GetSteamID64(byte* identity);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValuePtr(IntPtr self, int key, IntPtr value);
    [DllImport(Lib)] private static extern void SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess(IntPtr self);
}
