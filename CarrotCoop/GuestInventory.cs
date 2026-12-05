using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using QuadrillionCarrots;

namespace CarrotCoop;

/// <summary>
/// What a joiner carries in someone's world (their carrots, by field, and their ultimate charge) is kept for next
/// time they join that host. The co-op world is never saved as the joiner's own, and the team's coins, keys and
/// mandragoras are in the host's save already, so this is all that would otherwise be lost.
///
/// Saved by host (BepInEx\config\CarrotCoop-guest-inventory.txt), every few seconds while connected. Given back once
/// the host's progress has arrived, if we're carrying nothing (a fresh join; not a world reloaded with what we had).
/// If the host has started a new game since (their world's play time went down), it's dropped.
/// </summary>
internal static class GuestInventory
{
    internal static bool Enabled = true;
    private const double SaveEvery = 5;
    private const double WaitForHostClock = 10;   // for the host's play time (from the statistics table)
    private const double NewSaveSlack = 120;

    private sealed class Entry
    {
        public double HostPlay;
        public int Ultimate;
        public int[] ByField = Array.Empty<int>();
        public int Carrots => ByField.Sum();
    }

    private static string _file;
    private static readonly Dictionary<string, Entry> Saved = new();
    private static IntPtr _world;
    private static bool _decided;
    private static double _waitSince, _nextSave;
    private static string _lastWritten;

    public static void Init(string configDir)
    {
        _file = Path.Combine(configDir, "CarrotCoop-guest-inventory.txt");
        try
        {
            if (!File.Exists(_file)) return;
            foreach (var line in File.ReadAllLines(_file))
            {
                if (line.StartsWith("#") || line.Trim().Length == 0) continue;
                var p = line.Split('\t');
                if (p.Length < 4) continue;
                var e = new Entry
                {
                    HostPlay = double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var hp) ? hp : 0,
                    Ultimate = int.TryParse(p[2], out var u) ? u : 0,
                    ByField = p[3].Length == 0 ? Array.Empty<int>() : p[3].Split(',').Select(x => int.TryParse(x, out var n) ? Math.Max(0, n) : 0).ToArray(),
                };
                Saved[p[0]] = e;
            }
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Guest inventory: couldn't read {_file}: {e.Message}"); }
    }

    private static string HostKey()
    {
        var net = Plugin.Net;
        if (net.Mode != NetMode.Join || net.Links.Count == 0) return null;
        var l = net.Links[0];
        return l.Alive && l.RemoteSession != 0 ? l.Key?.ToString() : null;
    }

    public static void Tick()
    {
        if (!Enabled || _file == null) return;
        var w = Game.World;
        var ptr = w != null ? w.Pointer : IntPtr.Zero;
        if (ptr != _world) { _world = ptr; _decided = false; _waitSince = 0; }

        var inv = Economy.LocalInventory;
        string host = HostKey();
        if (inv == null || host == null || !Economy.GotSnapshot) return;
        double now = Peer.Now;

        if (!_decided)
        {
            if (_waitSince == 0) _waitSince = now;
            double hostPlay = Stats.HostPlaySeconds;
            if (hostPlay <= 0 && now - _waitSince < WaitForHostClock) return;
            _decided = true;
            Restore(inv, host, hostPlay);
            _nextSave = now + SaveEvery;
            return;
        }

        if (now < _nextSave) return;
        _nextSave = now + SaveEvery;
        Remember(inv, host);
    }

    private static void Restore(Inventory inv, string host, double hostPlay)
    {
        if (!Saved.TryGetValue(host, out var e)) return;
        if (hostPlay > 0 && e.HostPlay > 0 && hostPlay + NewSaveSlack < e.HostPlay)
        {
            Saved.Remove(host);
            Write();
            Plugin.Logger.LogInfo("Guest inventory: the host started a new game since; what you carried there is dropped.");
            return;
        }
        if (e.Carrots == 0 && (e.Ultimate == 0 || Economy.SoulsShared)) return;
        try
        {
            var s = inv.Capture();
            bool souls = !Economy.SoulsShared; // shared carrot souls are the team's (the host's save has them)
            if (s.Carrots > 0 || (souls && s.UltimatePoints > 0)) { Plugin.Logger.LogInfo("Guest inventory: already carrying something; not adding the saved one."); return; }
            var cur = s.CarrotsByField;
            int len = Math.Max(cur?.Length ?? 0, e.ByField.Length);
            var by = new int[len];
            for (int i = 0; i < len; i++) by[i] = i < e.ByField.Length ? e.ByField[i] : 0;
            s.CarrotsByField = new Il2CppStructArray<int>(by);
            s.Carrots = by.Sum();
            if (souls) s.UltimatePoints = e.Ultimate;
            inv.Restore(s);
            Plugin.Logger.LogInfo($"Guest inventory: gave back {s.Carrots} carrot(s)" + (souls ? $" and {e.Ultimate} carrot soul(s)" : "") + " from last time.");
            if (s.Carrots > 0) Hud.Show($"You have the {s.Carrots} carrot(s) you carried here last time.");
        }
        catch (Exception ex) { Plugin.Logger.LogWarning($"Guest inventory: couldn't give back what you carried: {ex.Message}"); }
    }

    private static void Remember(Inventory inv, string host)
    {
        try
        {
            var by = inv.CarrotsByField;
            var arr = by == null ? Array.Empty<int>() : Enumerable.Range(0, by.Length).Select(i => by[i]).ToArray();
            Saved[host] = new Entry { HostPlay = Stats.HostPlaySeconds, Ultimate = inv.UltimatePoints.Value, ByField = arr };
            Write();
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Guest inventory: couldn't save what you carry: {e.Message}"); }
    }

    /// <summary>Leaving: save what we carry now, while we still know who the host is.</summary>
    public static void Leaving()
    {
        if (!Enabled || !_decided) return;
        var inv = Economy.LocalInventory;
        var host = Plugin.Net.Mode == NetMode.Join && Plugin.Net.Links.Count > 0 ? Plugin.Net.Links[0].Key?.ToString() : null;
        if (inv != null && host != null) Remember(inv, host);
    }

    private static void Write()
    {
        var lines = new List<string> { "# CarrotCoop: what you carried in other players' worlds (host, host's play time, ultimate points, carrots by field)" };
        foreach (var (host, e) in Saved)
            lines.Add($"{host}\t{e.HostPlay.ToString("0", CultureInfo.InvariantCulture)}\t{e.Ultimate}\t{string.Join(",", e.ByField)}");
        var text = string.Join("\n", lines) + "\n";
        if (text == _lastWritten) return;
        try { File.WriteAllText(_file, text); _lastWritten = text; }
        catch (Exception ex) { Plugin.Logger.LogWarning($"Guest inventory: couldn't save {_file}: {ex.Message}"); }
    }
}
