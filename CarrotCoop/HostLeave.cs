using System;
using HarmonyLib;
using QuadrillionCarrots;
using UnityEngine;

namespace CarrotCoop;

/// <summary>
/// When the host leaves, everyone else goes back to their own world (theirs was the host's): to the main menu, then
/// straight into their own save, put back right then (or a new game if they had none). With OwnWorld off, or if that
/// fails, they stay at the main menu as before and their save comes back at the next launch.
///
/// The host says goodbye as it quits to the menu or closes the game: a small packet, sent a few times straight away
/// (not queued behind other messages). A joiner that hears it, or hears nothing from the host for a while (the host's
/// game crashed or their internet went), is told why and taken to the main menu. With Network/Mode Auto they're back
/// to hosting their own; their own save comes back next launch as always.
/// </summary>
internal static class HostLeave
{
    internal static bool Enabled = true;
    internal static bool OwnWorld = true;
    internal static double SilentSeconds = 45;

    // Back into our own world: wait for the menu (and the co-op world's save on the way out), then Continue.
    private const double ResumeSettle = 3, ResumeGiveUp = 60;
    private static bool _resume;
    private static double _resumeSince, _resumeReadyAt, _nextLook;

    private static bool _kicked, _byeSent;
    private static IntPtr _world;
    private static double _worldAt;
    private static string _menuNote;
    private static double _menuNoteUntil;

    /// <summary>Host: tell everyone we're leaving (quitting to the menu or closing the game).</summary>
    internal static void SayBye(string why)
    {
        try { GuestInventory.Leaving(); } catch { } // joiner: keep what we carry for next time
        var net = Plugin.Net;
        if (net == null || net.Mode != NetMode.Host || net.Links.Count == 0 || _byeSent) return;
        _byeSent = true;
        try { Stats.Save(); } catch { }
        try
        {
            for (int i = 0; i < 3; i++) net.SayBye();
            Plugin.Logger.LogInfo($"Host leaving ({why}): told {net.Links.Count} player(s).");
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Couldn't tell the others we're leaving: {e.Message}"); }
    }

    /// <summary>Joiner, every frame in a world.</summary>
    internal static void Tick()
    {
        var world = Game.World;
        var ptr = world != null ? world.Pointer : IntPtr.Zero;
        var net = Plugin.Net;
        if (ptr != _world)
        {
            _world = ptr; _kicked = false; _byeSent = false; _worldAt = Peer.Now;
            if (net != null) net.HostSaidBye = 0; // from before this world
        }
        if (!Enabled || _kicked || net == null || net.Mode != NetMode.Join) return;
        double now = Peer.Now;
        string why = null;
        if (net.HostSaidBye > 0) why = "The host left the game.";
        else if (Economy.ReadyAt > 0 && now > Economy.ReadyAt)
            foreach (var l in net.Links)
                if (l.LastReceive > 0 && now - Math.Max(l.LastReceive, _worldAt) > SilentSeconds) { why = $"Lost the host for {SilentSeconds:0} seconds."; break; }
        if (why == null) return;
        Kick(why);
    }

    private static void Kick(string why)
    {
        _kicked = true;
        var net = Plugin.Net;
        Plugin.Logger.LogInfo($"Back to the main menu: {why}");
        _menuNote = OwnWorld && Plugin.ProtectJoinerSave
            ? $"{why} Taking you back to your own world..."
            : $"{why} You're back at the main menu (your own save comes back next time you start the game).";
        _menuNoteUntil = Time.realtimeSinceStartup + 20;
        _resume = OwnWorld && Plugin.ProtectJoinerSave;
        _resumeSince = Peer.Now;
        _resumeReadyAt = 0;
        net.HostSaidBye = 0;
        if (net is SteamPeer steam) steam.LeaveHost();
        try { Game.State.LoadMenu(false); }
        catch (Exception e)
        {
            Plugin.Logger.LogError($"Couldn't go back to the main menu: {e}");
            Hud.Show($"{why} Quit to the main menu from the pause menu.", warn: true, seconds: 30);
        }
    }

    private static bool InWorld => Time.frameCount - PlayerUpdatePatch.LastFrame <= 2;

    /// <summary>Main menu, every frame (from the game's update): after being sent home, load our own world.</summary>
    internal static void MenuResume()
    {
        if (!_resume || InWorld) return;
        double now = Peer.Now;
        if (now - _resumeSince > ResumeGiveUp)
        {
            _resume = false;
            Hud.Show("Couldn't load your own world: press Continue (your own save comes back next time you start the game).", warn: true, seconds: 20);
            return;
        }
        if (now < _nextLook) return;
        _nextLook = now + 0.5;
        var menu = UnityEngine.Object.FindObjectOfType<QuadrillionCarrots.UI.MenuScreen>();
        if (menu == null || !menu.isActiveAndEnabled) { _resumeReadyAt = 0; return; }
        if (_resumeReadyAt == 0) { _resumeReadyAt = now + ResumeSettle; return; } // let the co-op world finish saving
        if (now < _resumeReadyAt) return;
        _resume = false;
        try
        {
            var back = SaveGuard.RestoreNow();
            if (back == SaveGuard.Back.Off) return;
            bool fresh = back == SaveGuard.Back.Fresh;
            Hud.Show(back == SaveGuard.Back.KeptCoop ? "Continuing the co-op world (you chose to keep it as your save)."
                     : fresh ? "You had no world of your own yet: starting a new one." : "Back to your own world.", seconds: 10);
            Plugin.Logger.LogInfo($"Host left: loading {(fresh ? "a new game" : "our own world")}.");
            if (fresh) menu.OnNewGameButton();
            else menu.OnContinueButton();
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError($"Couldn't load your own world after the host left: {e}");
            Hud.Show("Couldn't load your own world: press Continue (your own save comes back next time you start the game).", warn: true, seconds: 20);
        }
    }

    /// <summary>At the main menu: say why we're there.</summary>
    internal static void MenuTick()
    {
        if (_menuNote == null) return;
        if (Time.realtimeSinceStartup > _menuNoteUntil) { _menuNote = null; return; }
        Hud.Show(_menuNote, warn: true, seconds: 20);
        _menuNote = null;
    }
}

[HarmonyPatch]
internal static class HostLeavePatches
{
    [HarmonyPrefix, HarmonyPatch(typeof(StateService), nameof(StateService.LoadMenu))]
    private static void BeforeLoadMenu() => HostLeave.SayBye("quit to the main menu");

}

[HarmonyPatch]
internal static class HostQuitPatch
{
    [HarmonyPrefix, HarmonyPatch(typeof(Application), nameof(Application.Quit), new Type[0])]
    private static void BeforeQuit() => HostLeave.SayBye("quit the game");
}
