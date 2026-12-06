using System;
using HarmonyLib;
using QuadrillionCarrots;
using QuadrillionCarrots.UI;
using UnityEngine;
using UnityEngine.InputSystem;

namespace CarrotCoop;

/// <summary>
/// Joining from the main menu. While no world is loaded the rest of the mod sleeps (it runs from the player's update),
/// so this runs from the game's own Game.Update instead:
///   - Steam is made ready and the friends who are hosting CarrotCoop are listed.
///   - "Friend is hosting: press F7" shows on the menu. F7, or "Join Game" in the Steam friends list (now, or the one
///     the game was started with), loads your save (Continue, or New Game if there's none yet) and joins them as soon
///     as the world is up. Your own save is set aside as usual and comes back next launch.
/// </summary>
internal static class MenuJoin
{
    private static double _nextLook;
    private static MenuScreen _menu;
    private static bool _starting, _failed;
    private static double _startedAt;
    private static int _errors;

    /// <summary>True while a world is running (the player update ticked in the last couple of frames).</summary>
    private static bool InWorld => Time.frameCount - PlayerUpdatePatch.LastFrame <= 2;

    internal static bool Enabled = true;

    internal static void Tick()
    {
        if (!Enabled) return;
        if (_failed || InWorld) { _starting = false; return; }
        if (Plugin.Net is not SteamPeer steam || !steam.Auto) return;
        try
        {
            steam.MenuTick();
            HostLeave.MenuTick();
            if (!steam.IsReady) return;

            double now = Peer.Now;
            if (now >= _nextLook)
            {
                _nextLook = now + 0.5;
                _menu = UnityEngine.Object.FindObjectOfType<MenuScreen>();
                if (_menu != null && !_menu.isActiveAndEnabled) _menu = null;
                ulong invite = Invites.TakeGameInvite();
                if (invite != 0) steam.QueueJoin(invite);
            }

            if (_starting && now - _startedAt > 30) _starting = false; // the game didn't start (a popup?): offer again
            if (_menu == null || _starting) { Hud.SetPrompt(null); Hud.Tick(); return; }

            ulong pending = steam.PendingJoin;
            if (pending != 0)
            {
                Start($"Joining {steam.NameOf(pending)}: loading your save first...");
            }
            else if (steam.HostingFriends.Count > 0)
            {
                var (id, name) = steam.HostingFriends[0];
                int others = steam.HostingFriends.Count - 1;
                Hud.SetPrompt($"{name}{(others > 0 ? $" (+{others} more)" : "")} is hosting CarrotCoop. Press {Invites.JoinKey} to join them.");
                var kb = Keyboard.current;
                if (kb != null && Keys.Pressed(kb[Invites.JoinKey]))
                {
                    steam.QueueJoin(id);
                    Start($"Joining {name}: loading your save first...");
                }
            }
            else Hud.SetPrompt(null);
            Hud.Tick();
        }
        catch (Exception e)
        {
            if (_errors++ < 3) Plugin.Logger.LogError($"Main menu join: {e}");
            if (_errors > 10) { _failed = true; Hud.SetPrompt(null); }
        }
    }

    /// <summary>Press the menu's Continue (or New Game when there is no save) to load a world to join from.</summary>
    private static void Start(string message)
    {
        _starting = true;
        _startedAt = Peer.Now;
        Hud.SetPrompt(null);
        Hud.Show(message, seconds: 10);
        var cont = _menu._continue;
        bool canContinue = cont != null && cont.gameObject.activeInHierarchy && cont.interactable;
        Plugin.Logger.LogInfo($"Main menu join: starting the game ({(canContinue ? "Continue" : "New Game")}).");
        if (canContinue) _menu.OnContinueButton();
        else _menu.OnNewGameButton();
    }
}

[HarmonyPatch]
internal static class MenuJoinPatch
{
    [HarmonyPostfix, HarmonyPatch(typeof(Game), "Update")]
    private static void AfterGameUpdate()
    {
        SaveSlots.MenuTick();
        try { TextChat.Watchdog(); } catch { }
        try { LogShare.Tick(); } catch { }
        try { HostLeave.MenuResume(); } catch (Exception e) { Plugin.Logger.LogError($"Host left: {e.Message}"); }
        MenuJoin.Tick();
    }
}
