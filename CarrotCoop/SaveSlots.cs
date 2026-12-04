using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using QuadrillionCarrots;
using QuadrillionCarrots.UI;
using UnityEngine.InputSystem;
using Key = UnityEngine.InputSystem.Key;

namespace CarrotCoop;

/// <summary>
/// Several worlds instead of one. The game keeps a single world save (Game\World.bin, plus its New Game+ file once
/// there is one), and reads it when you press Continue. On the main menu, F11 lists the slots; picking one puts the
/// current world away in its slot folder and lays the chosen one where the game looks, so Continue (or New Game, for an
/// empty slot) plays that world. Slots are picked with the number keys (Enter would also press the menu's highlighted
/// button). In game everything is as before: the game saves to its usual file, which is the
/// active slot's.
///
/// Slots live in the save folder under CarrotCoop\Slots\Slot1..SlotN (the active one's folder holds an older copy,
/// written when you last switched away from it). Settings and the game's global file are shared by every slot.
/// Not while you've joined someone this session: your own save is set aside then (SaveGuard), so switch after the
/// next start.
/// </summary>
internal static class SaveSlots
{
    public static bool Enabled = true;
    public static int Count = 5;
    internal static Key ToggleKey = Key.F11;

    // The game's files that belong to one world; everything else in Game\ (settings, global) is shared.
    private static readonly string[] Shared = { "Settings.u.json", "Global.ns.json", "steam_autocloud.vdf" };

    private static string _gameDir, _slotsDir;
    private static int _active = 1;
    private static bool _open, _failed, _shown;
    private static double _nextDraw;
    private static MenuScreen _menu;
    private static double _nextLook;

    private static string ActiveFile => Path.Combine(_slotsDir, "active.txt");
    private static string SlotDir(int n) => Path.Combine(_slotsDir, $"Slot{n}");

    public static void SetKey(string name)
    {
        if (Enum.TryParse<Key>(name?.Trim(), true, out var k) && k != Key.None) ToggleKey = k;
        else Plugin.Logger.LogWarning($"SaveSlotsKey '{name}' isn't a key name; using F11.");
    }

    public static void Startup(string persistentDataPath)
    {
        _gameDir = Path.Combine(persistentDataPath, "Game");
        _slotsDir = Path.Combine(persistentDataPath, "CarrotCoop", "Slots");
        Directory.CreateDirectory(_slotsDir);
        if (File.Exists(ActiveFile) && int.TryParse(File.ReadAllText(ActiveFile).Trim(), out var a) && a >= 1) _active = a;
        Count = Math.Clamp(Count, 2, 9);
        if (_active > Count) Count = _active; // never hide the slot being played
        Plugin.Logger.LogInfo($"Save slots: playing slot {_active} of {Count}.");
    }

    /// <summary>Which slot is being played (for the log and the stats).</summary>
    public static int Active => _active;

    // ---- The files ---------------------------------------------------------------------------------------

    private static IEnumerable<string> WorldFiles(string dir) =>
        Directory.Exists(dir)
            ? Directory.GetFiles(dir).Where(f => !Shared.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                                                && !Path.GetFileName(f).Equals("slot.txt", StringComparison.OrdinalIgnoreCase))
            : Enumerable.Empty<string>();

    private static bool HasWorld(int n) =>
        n == _active ? File.Exists(Path.Combine(_gameDir, "World.bin")) : File.Exists(Path.Combine(SlotDir(n), "World.bin"));

    private static DateTime? LastPlayed(int n)
    {
        var f = n == _active ? Path.Combine(_gameDir, "World.bin") : Path.Combine(SlotDir(n), "World.bin");
        return File.Exists(f) ? File.GetLastWriteTime(f) : null;
    }

    /// <summary>Put the current world in its slot and lay slot n's where the game reads it.</summary>
    private static void Switch(int n)
    {
        if (n == _active) return;
        // 1. Keep the current world (its whole set of files) in its slot folder.
        var from = SlotDir(_active);
        Directory.CreateDirectory(from);
        foreach (var f in WorldFiles(from)) File.Delete(f);
        foreach (var f in WorldFiles(_gameDir)) File.Copy(f, Path.Combine(from, Path.GetFileName(f)), overwrite: true);
        File.WriteAllText(Path.Combine(from, "slot.txt"), $"Slot {_active}, put away {DateTime.Now:u}\n");

        // 2. The chosen world where the game looks (nothing there: an empty slot, so New Game).
        foreach (var f in WorldFiles(_gameDir)) File.Delete(f);
        var to = SlotDir(n);
        foreach (var f in WorldFiles(to)) File.Copy(f, Path.Combine(_gameDir, Path.GetFileName(f)), overwrite: true);

        _active = n;
        File.WriteAllText(ActiveFile, n.ToString());
        try { Stats.UseSlot(n); } catch (Exception e) { Plugin.Logger.LogWarning($"Save slots: statistics: {e.Message}"); }
        Plugin.Logger.LogInfo($"Save slots: switched to slot {n} ({(HasWorld(n) ? "has a world" : "empty: New Game")}).");
        RefreshMenu();
    }

    /// <summary>The menu decided whether to offer Continue when it opened; tell it again for the world now there.</summary>
    private static void RefreshMenu()
    {
        try
        {
            var cont = _menu?._continue;
            if (cont == null) return;
            bool has = HasWorld(_active);
            cont.gameObject.SetActive(has);
            cont.interactable = has;
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Save slots: couldn't refresh the menu's Continue button: {e.Message}"); }
    }

    // ---- On the main menu ----------------------------------------------------------------------------------

    private static bool InWorld => UnityEngine.Time.frameCount - PlayerUpdatePatch.LastFrame <= 2;

    internal static void MenuTick()
    {
        if (!Enabled || _failed || _slotsDir == null) return;
        try
        {
            if (InWorld)
            {
                if (_shown) { HudView.SetStats(""); _shown = false; }
                _open = false;
                _menu = null;
                return;
            }
            double now = Peer.Now;
            if (now >= _nextLook)
            {
                _nextLook = now + 0.5;
                _menu = UnityEngine.Object.FindObjectOfType<MenuScreen>();
                if (_menu != null && !_menu.isActiveAndEnabled) _menu = null;
            }
            if (_menu == null)
            {
                if (_shown) { HudView.SetStats(""); _shown = false; }
                _open = false;
                return;
            }
            if (!HudView.Ready && !HudView.Build()) return;

            var kb = Keyboard.current;
            if (kb != null && Keys.Pressed(kb[ToggleKey])) { _open = !_open; _nextDraw = 0; }
            if (_open && kb != null)
            {
                int pick = 0;
                for (int n = 1; n <= Count; n++)
                    if (Keys.Pressed(kb[Key.Digit1 + (n - 1)]) || Keys.Pressed(kb[Key.Numpad1 + (n - 1)])) pick = n;
                if (pick > 0)
                {
                    if (SaveGuard.Joined)
                        Hud.Show("You joined someone this session, so your own save is set aside. Restart the game to change slots.", warn: true);
                    else if (pick != _active)
                    {
                        Switch(pick);
                        Hud.Show(HasWorld(pick) ? $"Slot {pick}: press Continue to play it." : $"Slot {pick} is empty: press New Game to start a world in it.", seconds: 8);
                    }
                    _open = false;
                    _nextDraw = 0;
                }
            }
            Hud.Tick(); // notices ("Slot 2: press Continue") show on the menu too
            if (now < _nextDraw) return;
            _nextDraw = now + 1;
            HudView.SetStats(Compose());
            _shown = true;
        }
        catch (Exception e)
        {
            _failed = true;
            Plugin.Logger.LogError($"Save slots stopped: {e}");
            try { HudView.SetStats(""); } catch { }
        }
    }

    private static string Compose()
    {
        var sb = new StringBuilder();
        void Line(string s, string color = "FFFFFF") => sb.Append($"<mark=#000000BB padding=\"14,14,5,5\"><color=#{color}>{s}</color></mark>\n");
        if (!_open)
        {
            Line($"Save slot {_active}{(HasWorld(_active) ? "" : " (empty)")}   ({ToggleKey}: change slot)", "9BE37B");
            return sb.ToString();
        }
        Line($"Save slots: press 1-{Count} to pick one   ({ToggleKey}: close)", "9BE37B");
        for (int n = 1; n <= Count; n++)
        {
            var when = LastPlayed(n);
            string what = when.HasValue ? $"last played {when.Value:d MMM, HH:mm}" : "empty";
            Line(n == _active ? $"{n}  Slot {n}: {what}  (selected)" : $"{n}  Slot {n}: {what}", n == _active ? "FFD966" : "FFFFFF");
        }
        return sb.ToString();
    }
}
