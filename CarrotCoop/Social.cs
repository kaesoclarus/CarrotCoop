using System;
using System.Collections.Generic;
using System.Text;
using QuadrillionCarrots;
using UnityEngine;
using UnityEngine.InputSystem;
using Key = UnityEngine.InputSystem.Key;

namespace CarrotCoop;

/// <summary>
/// The human side: quick chat with gestures (F6), and the player list (F9): who's here, joining friends who are hosting,
/// and for the host, how many players may join and removing someone. Both are short lists worked with the arrow keys and
/// Enter, so nothing has to take the mouse or the game's own keys away.
/// Also tells everyone which tool each player holds and which CarrotCoop version they have.
/// </summary>
internal static class Social
{
    private static readonly (string Text, Emote Emote)[] Phrases =
    {
        ("Hi!", Emote.Wave), ("Over here!", Emote.Wave), ("Follow me!", Emote.Point), ("Wait for me!", Emote.Wave),
        ("Help!", Emote.Wave), ("Nice!", Emote.Cheer), ("Thanks!", Emote.Nod), ("Let's sell!", Emote.Point),
        ("Saving coins, please don't spend", Emote.Nod), ("*dances*", Emote.Dance),
    };

    private enum Panel { None, Chat, Players, Invite }

    private static Key _chatKey = Key.F6, _playersKey = Key.F9;
    private static Panel _panel;
    private static int _row;
    private static uint _confirmKick;
    private static double _confirmUntil, _nextDraw, _nextLook, _chatAllowed, _versionCheckAt;
    private static string _drawn = "";

    private static readonly Dictionary<uint, byte> Tools = new();
    private static readonly Dictionary<uint, byte> Models = new();
    private static BepInEx.Configuration.ConfigEntry<string> _modelSetting;
    private static Model _myModel;
    private static byte _sentModel = 255;
    private static readonly Dictionary<uint, byte> Colors = new();
    private static BepInEx.Configuration.ConfigEntry<string> _colorSetting;
    private static byte _myColor = Ghosts.AutoColor, _sentColor = 254;

    // What we're doing with our tool, sent with every position update so the others see it as it happens.
    private static Tool _toolObj;
    private static float _lastCooldown = 1f;
    private static double _firedUntil;
    internal static byte MyAction { get; private set; }
    private static readonly Dictionary<uint, string> Versions = new();
    private static readonly HashSet<uint> VersionWarned = new();
    private static byte _myTool = 255;

    private static ReliableChannel Channel => Plugin.Reliable;
    private static Peer Net => Plugin.Net;

    /// <summary>Quick chat or the player list is on screen.</summary>
    public static bool PanelOpen => _panel != Panel.None;

    public static void SetKeys(string chat, string players)
    {
        _chatKey = ParseKey(chat, Key.F6, "ChatKey");
        _playersKey = ParseKey(players, Key.F9, "PlayersKey");
    }

    private static Key ParseKey(string s, Key fallback, string setting)
    {
        if (Enum.TryParse<Key>(s?.Trim(), true, out var k) && k != Key.None) return k;
        Plugin.Logger.LogWarning($"{setting} '{s}' isn't a key name; using {fallback}.");
        return fallback;
    }

    public static void Register(Peer net, ReliableChannel ch)
    {
        ch.On(MsgType.PlayerLook, p =>
        {
            if (p.Length < 5) return;
            uint s = BitConverter.ToUInt32(p, 0);
            Tools[s] = p[4];
            if (p.Length >= 6) Models[s] = p[5];
            if (p.Length >= 7) Colors[s] = p[6];
        });
        ch.On(MsgType.Chat, OnChat);
        ch.On(MsgType.Version, p =>
        {
            if (p.Length < 4) return;
            uint s = BitConverter.ToUInt32(p, 0);
            var v = Encoding.UTF8.GetString(p, 4, Math.Min(p.Length - 4, 32));
            Versions[s] = v;
            if (v != Plugin.Version && VersionWarned.Add(s))
                Hud.Show($"{Connection.NameOf(s)} has CarrotCoop {v}, you have {Plugin.Version}. Everyone needs the same version.", warn: true, seconds: 20);
        });
        net.LinkSessionChanged += (l, first) =>
        {
            Channel.SendTo(l, MsgType.Version, Text(Channel.Session, Plugin.Version));
            if (_myTool != 255) Channel.SendTo(l, MsgType.PlayerLook, Look(Channel.Session, _myTool, (byte)_myModel, _myColor));
            if (net.Mode == NetMode.Host)
                foreach (var (s, t) in Tools)
                    if (s != l.RemoteSession)
                        Channel.SendTo(l, MsgType.PlayerLook, Look(s, t, Models.TryGetValue(s, out var m) ? m : (byte)0, Colors.TryGetValue(s, out var c) ? c : Ghosts.AutoColor));
            _versionCheckAt = Peer.Now + 8;
        };
    }

    private static byte[] Look(uint session, byte tool, byte model, byte color)
    {
        var b = new byte[7];
        b[6] = color;
        BitConverter.TryWriteBytes(b, session);
        b[4] = tool;
        b[5] = model;
        return b;
    }

    /// <summary>Which body we show to the others (Network/PlayerModel; changed from the player list too).</summary>
    public static void SetModelSetting(BepInEx.Configuration.ConfigEntry<string> setting)
    {
        _modelSetting = setting;
        if (!Enum.TryParse(setting.Value?.Trim(), true, out _myModel) || !Enum.IsDefined(typeof(Model), _myModel))
        {
            Plugin.Logger.LogWarning($"PlayerModel '{setting.Value}' isn't one of {string.Join(", ", Enum.GetNames(typeof(Model)))}; using Farmer.");
            _myModel = Model.Farmer;
        }
    }

    public static Model MyModel => _myModel;

    /// <summary>Our colour as the others see it (Network/PlayerColor: Auto or a colour name).</summary>
    public static void SetColorSetting(BepInEx.Configuration.ConfigEntry<string> setting)
    {
        _colorSetting = setting;
        var v = setting.Value?.Trim() ?? "";
        int i = Array.FindIndex(Ghosts.ColorNames, n => n.Equals(v, StringComparison.OrdinalIgnoreCase));
        if (i < 0 && !v.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            Plugin.Logger.LogWarning($"PlayerColor '{v}' isn't Auto or one of {string.Join(", ", Ghosts.ColorNames)}; using Auto.");
        _myColor = i >= 0 ? (byte)i : Ghosts.AutoColor;
    }

    private static string MyColorName => _myColor < Ghosts.ColorNames.Length ? Ghosts.ColorNames[_myColor]
        : $"Auto ({Ghosts.ColorNames[Ghosts.AutoIndex(Connection.LocalName)]})";

    private static void NextColor()
    {
        _myColor = _myColor == Ghosts.AutoColor ? (byte)0 : _myColor + 1 >= Ghosts.ColorNames.Length ? Ghosts.AutoColor : (byte)(_myColor + 1);
        if (_colorSetting != null) _colorSetting.Value = _myColor == Ghosts.AutoColor ? "Auto" : Ghosts.ColorNames[_myColor];
    }

    /// <summary>The colour a player picked (AutoColor: none, or we haven't heard).</summary>
    public static byte ColorOf(uint session) =>
        session == Channel.Session ? _myColor : Colors.TryGetValue(session, out var c) ? c : Ghosts.AutoColor;

    private static void NextModel()
    {
        int n = Enum.GetValues(typeof(Model)).Length;
        _myModel = (Model)(((int)_myModel + 1) % n);
        if (_modelSetting != null) _modelSetting.Value = _myModel.ToString();

    }

    /// <summary>The body a player picked, as far as we know (farmer until we hear).</summary>
    public static Model ModelOf(uint session) =>
        session == Channel.Session ? _myModel :
        Models.TryGetValue(session, out var m) && Enum.IsDefined(typeof(Model), m) ? (Model)m : Model.Farmer;

    private static byte[] Text(uint session, string s)
    {
        var t = Encoding.UTF8.GetBytes(s);
        var b = new byte[4 + t.Length];
        BitConverter.TryWriteBytes(b, session);
        t.CopyTo(b, 4);
        return b;
    }

    /// <summary>Using the tool (held down) and firing (a shot just went: its cooldown started over).</summary>
    private static byte ReadAction(double now)
    {
        var tool = _toolObj;
        if (tool == null || tool.WasCollected) { _toolObj = null; return 0; }
        try
        {
            byte a = 0;
            if (tool.IsHarvesting) a |= (byte)ToolAction.Using;
            float cd = tool.CooldownProgress;
            if (cd < _lastCooldown - 0.3f) _firedUntil = now + 0.3; // long enough to reach the others at 20 updates a second
            _lastCooldown = cd;
            if (now < _firedUntil) a |= (byte)ToolAction.Fired;
            return a;
        }
        catch { _toolObj = null; return 0; }
    }

    /// <summary>The tool a player holds, as far as we know.</summary>
    public static ToolType ToolOf(uint session) =>
        Tools.TryGetValue(session, out var t) && t <= (byte)ToolType.DroneSwarm ? (ToolType)t : ToolType.Hands;

    // ---- Per frame -----------------------------------------------------------------------------------

    public static void Tick()
    {
        double now = Peer.Now;
        if (now >= _nextLook)
        {
            _nextLook = now + 0.3;
            var tool = Unlocks.CurrentTool();
            _toolObj = tool;
            byte t = tool != null ? (byte)tool.Type : (byte)0;
            if (t != _myTool || (byte)_myModel != _sentModel || _myColor != _sentColor)
            {
                _myTool = t;
                _sentModel = (byte)_myModel;
                _sentColor = _myColor;
                Channel.Send(MsgType.PlayerLook, Look(Channel.Session, t, _sentModel, _sentColor));
            }
        }
        MyAction = ReadAction(now);
        if (_versionCheckAt > 0 && now > _versionCheckAt)
        {
            _versionCheckAt = 0;
            foreach (var l in Net.Links)
                if (l.Alive && l.RemoteSession != 0 && !Versions.ContainsKey(l.RemoteSession) && VersionWarned.Add(l.RemoteSession))
                    Hud.Show($"{Connection.NameOf(l.RemoteSession)} has an older CarrotCoop. Everyone needs {Plugin.Version}.", warn: true, seconds: 20);
        }
        if (Net.KickedByHost && !_toldKicked)
        {
            _toldKicked = true;
            Hud.Show("The host removed you from their game. Restart the game to get your own world back.", warn: true, seconds: 30);
        }

        var kb = Keyboard.current;
        if (kb == null) return;
        if (TextChat.Typing) { _panel = Panel.None; _drawn = ""; return; } // the text chat has the keys and the panel
        if (Pressed(kb, _chatKey)) Open(Panel.Chat);
        if (Pressed(kb, _playersKey)) Open(Panel.Players);
        if (_panel == Panel.None) { Draw(""); return; }

        var rows = _panel == Panel.Chat ? ChatRows() : _panel == Panel.Invite ? InviteRows() : PlayerRows();
        _row = Math.Clamp(_row, 0, Math.Max(0, rows.Count - 1));
        if (Pressed(kb, Key.DownArrow) && rows.Count > 0) { _row = (_row + 1) % rows.Count; _confirmKick = 0; _nextDraw = 0; }
        if (Pressed(kb, Key.UpArrow) && rows.Count > 0) { _row = (_row + rows.Count - 1) % rows.Count; _confirmKick = 0; _nextDraw = 0; }
        if ((Pressed(kb, Key.Enter) || Pressed(kb, Key.NumpadEnter)) && rows.Count > 0) { rows[_row].Do?.Invoke(); _nextDraw = 0; }
        if (_panel == Panel.Players && Pressed(kb, Key.Delete) && rows.Count > 0) { Kick(rows[_row].Session); _nextDraw = 0; }
        if (_panel == Panel.Players && Net.Mode == NetMode.Host)
        {
            if (Pressed(kb, Key.RightArrow)) { Net.MaxPlayers = Math.Min(8, Net.MaxPlayers + 1); _nextDraw = 0; }
            if (Pressed(kb, Key.LeftArrow)) { Net.MaxPlayers = Math.Max(Math.Max(2, Net.Links.Count + 1), Net.MaxPlayers - 1); _nextDraw = 0; }
        }
        if (_panel == Panel.None) { Draw(""); return; }
        if (Peer.Now < _nextDraw) return;
        _nextDraw = Peer.Now + 0.5;
        Draw(Compose(rows));
    }

    private static bool _toldKicked;

    private static bool Pressed(Keyboard kb, Key k)
    {
        var c = kb[k];
        return Keys.Pressed(c);
    }

    private static void Open(Panel p)
    {
        _panel = _panel == p ? Panel.None : p;
        _row = 0;
        _confirmKick = 0;
        _nextDraw = 0;
    }

    // ---- Quick chat ----------------------------------------------------------------------------------

    private static List<(string Text, uint Session, Action Do)> ChatRows()
    {
        var rows = new List<(string, uint, Action)>();
        for (int i = 0; i < Phrases.Length; i++)
        {
            byte n = (byte)i;
            rows.Add((Phrases[i].Text, 0, () => { Say(n); _panel = Panel.None; }));
        }
        return rows;
    }

    private static void Say(byte phrase)
    {
        if (Peer.Now < _chatAllowed) return;
        _chatAllowed = Peer.Now + 1;
        Hud.Show($"You: {Phrases[phrase].Text}", seconds: 4);
        var b = new byte[5];
        BitConverter.TryWriteBytes(b, Channel.Session);
        b[4] = phrase;
        Channel.Send(MsgType.Chat, b);
    }

    private static void OnChat(byte[] p)
    {
        if (p.Length < 5 || p[4] >= Phrases.Length) return;
        uint s = BitConverter.ToUInt32(p, 0);
        if (s == Channel.Session) return;
        var (text, emote) = Phrases[p[4]];
        Hud.Show($"{Connection.NameOf(s)}: {text}", seconds: 6);
        Ghosts.Say(s, text, emote);
    }

    // ---- Player list ---------------------------------------------------------------------------------

    private static List<(string Text, uint Session, Action Do)> PlayerRows()
    {
        var rows = new List<(string, uint, Action)>();
        rows.Add(($"{Connection.LocalName} (you{(Net.Mode == NetMode.Host ? ", host" : "")})", 0, null));
        if (Net.Mode == NetMode.Host)
            foreach (var l in Net.Links)
            {
                if (l.RemoteSession == 0) continue;
                uint s = l.RemoteSession;
                string ping = !l.Alive ? "silent" : l.Rtt > 0 ? $"{l.Rtt * 1000:0} ms" : "";
                string kick = _confirmKick == s && Peer.Now < _confirmUntil ? "   Delete again to remove" : "";
                rows.Add(($"{Connection.NameOf(s)}  {ping}{Version(s)}{kick}", s, () => Point(s)));
            }
        else
        {
            uint host = Net.Links.Count > 0 ? Net.Links[0].RemoteSession : 0;
            if (host != 0) rows.Add(($"{Connection.NameOf(host)} (host)  {Net.Links[0].Rtt * 1000:0} ms{Version(host)}", host, () => Point(host)));
            foreach (var s in Connection.SessionsPresent)
                if (s != host) { uint who = s; rows.Add(($"{Connection.NameOf(s)}{Version(s)}", s, () => Point(who))); }
        }
        rows.Add(($"Your look: {_myModel} (Enter to change)", 0, NextModel));
        rows.Add(($"Your colour: {MyColorName} (Enter to change)", 0, NextColor));
        if (Net.Mode == NetMode.Join && SaveGuard.Joined)
            rows.Add((SaveGuard.KeepCoopWorld ? "Next launch: keep this world as your save (Enter to change)"
                                              : "Next launch: back to your own world (Enter to change)", 0,
                () => SaveGuard.KeepCoopWorld = !SaveGuard.KeepCoopWorld));
        if (Net is SteamPeer inviter && inviter.CanInvite)
            rows.Add(("Invite friends", 0, () =>
            {
                if (inviter.OpenInviteWindow()) { _panel = Panel.None; return; }
                _panel = Panel.Invite; _row = 0; // Steam overlay off: our own list
            }));
        if (Net is SteamPeer steam && steam.Auto && !steam.Busy)
            foreach (var (id, name) in steam.HostingFriends)
            {
                var friend = id;
                rows.Add(($"Join {name}'s game", 0, () => { _panel = Panel.None; steam.JoinFriend(friend); }));
            }
        return rows;
    }

    private static List<(ulong Id, string Name)> _friendsCache = new();
    private static double _friendsAt = -10;

    private static List<(string Text, uint Session, Action Do)> InviteRows()
    {
        var rows = new List<(string, uint, Action)>();
        if (Net is not SteamPeer steam || !steam.CanInvite) { _panel = Panel.Players; return rows; }
        if (Peer.Now - _friendsAt > 3) { _friendsAt = Peer.Now; _friendsCache = steam.OnlineFriends(12); }
        if (_friendsCache.Count == 0) rows.Add(("No friends online right now", 0, null));
        foreach (var (id, name) in _friendsCache)
        {
            ulong friend = id; string who = name;
            rows.Add(($"Invite {name}", 0, () =>
            {
                Hud.Show(steam.Invite(friend) ? $"Invite sent to {who}." : $"Steam didn't send the invite to {who}.", warn: false);
            }));
        }
        return rows;
    }

    private static string Version(uint s) => Versions.TryGetValue(s, out var v) && v != Plugin.Version ? $"  (version {v})" : "";

    /// <summary>Show where they are.</summary>
    private static void Point(uint session)
    {
        if (Ghosts.TryPose(session, out var p, out _)) Pings.ShowPlayer(session, p + Vector3.up * 2);
        _panel = Panel.None;
    }

    private static void Kick(uint session)
    {
        if (Net.Mode != NetMode.Host || session == 0) return;
        if (_confirmKick != session || Peer.Now >= _confirmUntil)
        {
            _confirmKick = session;
            _confirmUntil = Peer.Now + 4;
            return;
        }
        _confirmKick = 0;
        var link = Net.Links.Find(l => l.RemoteSession == session);
        if (link == null) return;
        string name = Connection.NameOf(session);
        Net.Kick(link);
        Channel.Broadcast(MsgType.PlayerLeft, BitConverter.GetBytes(session), except: null);
        Ghosts.Remove(session);
        Hud.Show($"{name} was removed. They can't rejoin until you restart the game.");
    }

    // ---- Drawing -------------------------------------------------------------------------------------

    private static string Compose(List<(string Text, uint Session, Action Do)> rows)
    {
        var sb = new StringBuilder();
        void Line(string s, string color) => sb.Append($"<mark=#000000C0 padding=\"14,14,5,5\"><color=#{color}>{s.Replace("<", "<​")}</color></mark>\n");
        Line(_panel == Panel.Chat ? "Quick chat" : _panel == Panel.Invite ? "Invite a friend (Steam overlay is off)" : Net.Mode == NetMode.Host ? $"Players  {Net.Links.Count + 1}/{Net.MaxPlayers}" : "Players", "9BE37B");
        for (int i = 0; i < rows.Count; i++) Line((i == _row ? "> " : "   ") + rows[i].Text, i == _row ? "FFD966" : "FFFFFF");
        string help = _panel == Panel.Chat ? $"Up/Down, Enter. {_chatKey} closes."
                    : _panel == Panel.Invite ? $"Up/Down, Enter sends an invite. {_playersKey} goes back."
                    : Net.Mode == NetMode.Host ? $"Enter: show where. Delete: remove. Left/Right: places. {_playersKey} closes."
                    : $"Enter: show where. {_playersKey} closes.";
        Line(help, "AAAAAA");
        return sb.ToString();
    }

    private static void Draw(string s)
    {
        if (s == _drawn || !HudView.Ready) return;
        _drawn = s;
        HudView.SetPanel(s);
    }
}
