using System;
using Il2CppInterop.Runtime;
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
        Hud.SetPrompt($"{name}{(others > 0 ? $" (+{others} more)" : "")} is hosting CarrotCoop. Press {JoinKey} to join them (your own save is set aside until next launch).");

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
        string js = ReadPendingJoinString(session);
        if (js == null || js == _lastJoinString) return 0;
        _lastJoinString = js;
        Plugin.Logger.LogInfo($"Steam join request received in game: '{js}'");

        ulong id = JoinString.Parse(js);
        if (id == 0) return 0; // not ours: leave it for the game
        session.ClearPendingInvite();
        return id;
    }

    // The session module keeps the invite as a SessionInvite? field. Its getter can't be called from here when there's
    // no invite (the interop layer tries to wrap the empty value and throws), so the field is read in place:
    // Nullable<SessionInvite> = { bool hasValue; SessionInvite value }, and SessionInvite holds the join string.
    private static IntPtr _fieldClass;
    private static int _fieldOffset = -1, _hasValueOffset, _valueOffset, _joinOffset;

    private static string NoInvites(string why)
    {
        Plugin.Logger.LogInfo($"Steam invites from the game can't be read ({why}); the join prompt still works.");
        return null;
    }

    private static unsafe string ReadPendingJoinString(ISessionModule session)
    {
        var obj = session.Pointer;
        if (obj == IntPtr.Zero) return null;
        var klass = IL2CPP.il2cpp_object_get_class(obj);
        if (klass != _fieldClass)
        {
            _fieldClass = klass;
            _fieldOffset = -1;
            var f = IL2CPP.il2cpp_class_get_field_from_name(klass, "_pendingInvite");
            if (f == IntPtr.Zero) return NoInvites("this session module keeps no invites");
            var nullable = IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(f));
            var hv = IL2CPP.il2cpp_class_get_field_from_name(nullable, "hasValue");
            var v = IL2CPP.il2cpp_class_get_field_from_name(nullable, "value");
            if (hv == IntPtr.Zero || v == IntPtr.Zero) return NoInvites("unexpected Nullable layout");
            var invite = IL2CPP.il2cpp_class_from_type(IL2CPP.il2cpp_field_get_type(v));
            var j = IL2CPP.il2cpp_class_get_field_from_name(invite, "<JoinString>k__BackingField");
            if (j == IntPtr.Zero) j = IL2CPP.il2cpp_class_get_field_from_name(invite, "JoinString");
            if (j == IntPtr.Zero) return NoInvites("SessionInvite has no join string");
            int header = IntPtr.Size * 2; // value-type field offsets count the object header they'd have when boxed
            _hasValueOffset = (int)IL2CPP.il2cpp_field_get_offset(hv) - header;
            _valueOffset = (int)IL2CPP.il2cpp_field_get_offset(v) - header;
            _joinOffset = (int)IL2CPP.il2cpp_field_get_offset(j) - header;
            _fieldOffset = (int)IL2CPP.il2cpp_field_get_offset(f);
        }
        if (_fieldOffset < 0) return null;
        byte* field = (byte*)obj + _fieldOffset;
        if (field[_hasValueOffset] == 0) return null;
        var str = *(IntPtr*)(field + _valueOffset + _joinOffset);
        return str == IntPtr.Zero ? "" : IL2CPP.Il2CppStringToManaged(str);
    }
}
