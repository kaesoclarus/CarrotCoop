using System;
using HarmonyLib;
using QuadrillionCarrots;
using UnityEngine;

namespace CarrotCoop;

/// <summary>
/// Playing together, nobody's pause menu stops the world: a paused host would freeze boxes and robots for everyone.
/// The menu still opens and the game's own input maps keep the player still behind it; only time goes on. Alone, the
/// menu pauses as usual.
///
/// While connected, losing focus (alt-tab) no longer opens the pause menu either.
/// </summary>
internal static class NoPause
{
    private static bool _menuOpen;    // time goes on behind an open pause menu
    private static bool _warned;
    private static int _logBudget = 10;

    private static bool Connected => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Connection.Connected;

    public static void Tick(PlayerCharacter player)
    {
        if (_menuOpen && Cursor.lockState == CursorLockMode.Locked) _menuOpen = false; // closed: playing again

        var world = Game.World;
        if (world == null || !world.IsPaused || !Connected) return;

        // Some of the game's controls are only held back by stopped time. Behind the menu they must be off already,
        // or clicking a button would also pull carrots: then rather stay paused.
        var actions = player._actions;
        if (actions.Move.enabled || actions.Look.enabled)
        {
            if (!_warned) { _warned = true; Plugin.Logger.LogInfo("Pause: waiting for the game to switch its controls off."); }
            return;
        }
        _warned = false;
        _menuOpen = true;
        world.Resume(); // the game's own: time, sound and music
        if (_logBudget-- > 0) Plugin.Logger.LogInfo("Pause: the menu is open, but the world goes on for the others.");
    }

    /// <summary>Should losing focus open the pause menu?</summary>
    internal static bool MayPauseOnFocusLoss()
    {
        if (Connected) return false;
        // Disconnected while the menu we resumed behind is still open: it must not be opened a second time.
        return !(_menuOpen && Cursor.lockState != CursorLockMode.Locked);
    }
}

[HarmonyPatch]
internal static class NoPausePatches
{
    [HarmonyPrefix, HarmonyPatch(typeof(WorldService), nameof(WorldService.OnFocusChanged))]
    private static bool BeforeFocusChanged(bool isFocused)
    {
        if (isFocused) return true;
        try { return NoPause.MayPauseOnFocusLoss(); }
        catch { return true; }
    }
}
