using System;
using TryMyGames.Platform;
using UnityEngine.InputSystem;

namespace CarrotCoop;

/// <summary>
/// Auto mode, already in game: two ways to join a friend without touching any settings.
///
/// 1. "Join Game" in the Steam friends list while the game is running. Steam delivers that to the game's own
///    session module (TryMyGames.Platform), which keeps it as a pending invite; we pick it up from there.
///    (When the game isn't running yet, Steam starts it with the request on the command line instead; SteamPeer
///    handles that.)
/// 2. An on-screen prompt whenever a Steam friend is hosting CarrotCoop: press the join key (F7) to join them.
/// </summary>
internal static class Invites
{
    internal static Key JoinKey = Key.F7;
    private static double _nextPoll;
    private static bool _inviteFailed;
    private static string _lastJoinString;

    /// <summary>Set the join key from its name ("F7"). Falls back to F7 if the name isn't a key.</summary>
    public static bool SetJoinKey(string name)
    {
        if (Enum.TryParse<Key>(name?.Trim(), true, out var k) && k != Key.None) JoinKey = k;
        else Plugin.Logger.LogWarning($"JoinKey '{name}' isn't a key name; using F7.");
        return true;
    }

    public static void Tick()
    {
        if (Plugin.Net is not SteamPeer steam || !steam.Auto || !steam.IsReady) { Hud.SetPrompt(null); return; }
        double now = Peer.Now;

        if (!_inviteFailed && now >= _nextPoll)
        {
            _nextPoll = now + 0.5;
            try { PollGameInvite(steam); }
            catch (Exception e)
            {
                _inviteFailed = true;
                Plugin.Logger.LogWarning($"Can't read Steam invites from the game ({e.Message}); the F7 prompt still works.");
            }
        }

        // Prompt: only while hosting alone (joining someone means bringing their progress into this world).
        if (steam.Busy || steam.HostingFriends.Count == 0)
        {
            Hud.SetPrompt(null);
            return;
        }
        var (id, name) = steam.HostingFriends[0];
        int others = steam.HostingFriends.Count - 1;
        Hud.SetPrompt($"{name}{(others > 0 ? $" (+{others} more)" : "")} is hosting CarrotCoop. Press {JoinKey} to join them (their progress gets added to this save).");

        if (KeyPressed())
        {
            Hud.SetPrompt(null);
            steam.JoinFriend(id);
        }
    }

    private static bool KeyPressed()
    {
        var kb = Keyboard.current;
        if (kb == null) return false;
        var key = kb[JoinKey];
        return Keys.Pressed(key);
    }

    private static void PollGameInvite(SteamPeer steam)
    {
        ulong id = TakeGameInvite();
        if (id == 0) return;
        if (steam.Mode == NetMode.Host && steam.Links.Count > 0)
        {
            Hud.Show("Can't join: other players are already in your world.", warn: true);
            return;
        }
        steam.JoinFriend(id);
    }

    /// <summary>A "Join Game" on a CarrotCoop host that Steam handed to the game while it runs (0: none).</summary>
    internal static ulong TakeGameInvite()
    {
        var session = CrossPlatform._session;
        if (session == null) return 0;
        var pending = session.PendingInvite;
        if (pending == null || !pending.HasValue) return 0;
        string js = pending.Value.JoinString ?? "";
        if (js == _lastJoinString) return 0;
        _lastJoinString = js;
        Plugin.Logger.LogInfo($"Steam join request received in game: '{js}'");

        ulong id = JoinString.Parse(js);
        if (id == 0) return 0; // not ours: leave it for the game
        session.ClearPendingInvite();
        return id;
    }
}
