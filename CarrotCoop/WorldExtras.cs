using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using QuadrillionCarrots;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// Bits of the full game's world that aren't a simple "done" flag:
///  - The safe code. Every world rolls its own code and picks its own sell points to show the clues on, so a joiner
///    would be hunting for a different code than the host. The host's code and clue spots are sent over, and the
///    joiner's game loads them the way it would from its own save.
///  - Loose keys lying in the world (no save id, just a position). Whoever picks one up takes it out of everyone's
///    world; the key itself reaches the team through Economy's shared key count.
/// </summary>
internal static class WorldExtras
{
    private const double SafeResendInterval = 15.0;
    private const double KeyPollInterval = 0.5;
    private const float KeyMatchDistance = 4f;

    // What the game last loaded the safe code with (captured from SafeService.Load), to load it again.
    private static SafeCodeConfig _safeConfig;
    private static WorldSave _safeSave;
    private static Il2CppSystem.Collections.Generic.IReadOnlyList<Zone> _safeZones;
    // Each sell point's own material in the clue slot, before any clue went on it.
    private static readonly Dictionary<IntPtr, (SellPoint Point, Material Material)> CluePlain = new();
    private static string _sentCode, _appliedCode;
    private static int _sentLinks;
    private static double _nextSafeSend;

    private static IntPtr _world;
    private static readonly Dictionary<IntPtr, (QuadrillionCarrots.Key Key, Vector3 Pos)> Keys = new();
    private static readonly HashSet<IntPtr> RemovedHere = new();
    /// <summary>Where loose keys were that other players picked up (this world), for the tutorial.</summary>
    internal static readonly List<Vector3> TakenByOthers = new();
    private static double _nextKeyPoll;
    private static bool _loggedSafeError, _loggedKeyError;

    public static void Register(ReliableChannel ch)
    {
        ch.On(MsgType.SafeCode, OnSafeCode);
        ch.On(MsgType.KeyTaken, OnKeyTaken);
    }

    /// <summary>A blank world save to hand to a world object's own "loaded" handler.</summary>
    internal static WorldSave EmptySave()
    {
        var s = new WorldSave();
        s.OpenSafes ??= new Il2CppSystem.Collections.Generic.HashSet<string>();
        s.BefriendedCats ??= new Il2CppSystem.Collections.Generic.HashSet<string>();
        return s;
    }

    public static void Tick()
    {
        var world = Game.World;
        var ptr = world != null ? world.Pointer : IntPtr.Zero;
        if (ptr != _world)
        {
            _world = ptr;
            Keys.Clear();
            RemovedHere.Clear();
            TakenByOthers.Clear();
            _sentCode = _appliedCode = null;
            _sentLinks = 0;
        }
        if (world == null || Plugin.Net.Mode == NetMode.Echo) return;
        try { TickSafe(world); }
        catch (Exception e) { if (!_loggedSafeError) { _loggedSafeError = true; Plugin.Logger.LogWarning($"Safe code sync: {e.Message}"); } }
        try { TickKeys(); }
        catch (Exception e) { if (!_loggedKeyError) { _loggedKeyError = true; Plugin.Logger.LogWarning($"Loose key sync: {e.Message}"); } }
    }

    // ---- Safe code -------------------------------------------------------------------------------

    internal static void BeforeSafeLoad()
    {
        var stale = new List<IntPtr>();
        foreach (var (id, e) in CluePlain) if (e.Point == null) stale.Add(id);
        foreach (var id in stale) CluePlain.Remove(id);
        foreach (var sp in Resources.FindObjectsOfTypeAll<SellPoint>())
        {
            if (sp == null || CluePlain.ContainsKey(sp.Pointer)) continue;
            var r = sp._safeCodeRenderer;
            if (r == null) continue;
            var mats = r.sharedMaterials;
            int slot = sp._safeCodeMaterialSlot;
            if (slot >= 0 && slot < mats.Length) CluePlain[sp.Pointer] = (sp, mats[slot]);
        }
    }

    internal static void AfterSafeLoad(SafeCodeConfig config, WorldSave save, Il2CppSystem.Collections.Generic.IReadOnlyList<Zone> zones)
    {
        _safeConfig = config;
        _safeSave = save;
        _safeZones = zones;
    }

    private static string Encode(int[] code, string[] ids) => string.Join(",", code) + "|" + string.Join(",", ids);

    private static void TickSafe(WorldService world)
    {
        var net = Plugin.Net;
        if (net.Mode != NetMode.Host || _safeSave == null) return;
        int links = net.Links.Count;
        if (links == 0) { _sentLinks = 0; return; }
        double now = Peer.Now;
        var code = ReadCode(world);
        var ids = _safeSave.SafeClueSellPointIds;
        if (code == null || code.Length == 0 || ids == null) return;
        var idList = new string[ids.Length];
        for (int i = 0; i < ids.Length; i++) idList[i] = ids[i] ?? "";
        var enc = Encode(code, idList);
        if (enc == _sentCode && links <= _sentLinks && now < _nextSafeSend) return;
        _sentCode = enc;
        _sentLinks = links;
        _nextSafeSend = now + SafeResendInterval;

        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write((byte)code.Length);
            foreach (var d in code) w.Write((byte)d);
            w.Write((byte)idList.Length);
            foreach (var id in idList) w.Write(id);
        }
        Plugin.Reliable.Send(MsgType.SafeCode, ms.ToArray());
    }

    private static int[] ReadCode(WorldService world)
    {
        // The code the game loaded is written back into the save it loaded from (rolled there if it was new).
        var arr = _safeSave?.SafeCode;
        if (world.Safe == null || arr == null) return null;
        var c = new int[arr.Length];
        for (int i = 0; i < c.Length; i++) c[i] = arr[i];
        return c;
    }

    private static void OnSafeCode(byte[] p)
    {
        if (Plugin.Net.Mode != NetMode.Join) return;
        try
        {
            using var r = new BinaryReader(new MemoryStream(p));
            var code = new int[r.ReadByte()];
            for (int i = 0; i < code.Length; i++) code[i] = r.ReadByte();
            var ids = new string[r.ReadByte()];
            for (int i = 0; i < ids.Length; i++) ids[i] = r.ReadString();
            var enc = Encode(code, ids);
            if (enc == _appliedCode) return;

            var world = Game.World;
            if (world?.Safe == null || _safeSave == null || _safeConfig == null || _safeZones == null) return; // next resend
            var mine = ReadCode(world);
            var myIds = _safeSave.SafeClueSellPointIds;
            bool same = mine != null && Encode(mine, myIds == null ? Array.Empty<string>() : ToArray(myIds)) == enc;
            if (!same)
            {
                // Take the old clues off, then load the host's code and clue spots as if from our own save.
                foreach (var (sp, mat) in CluePlain.Values)
                    if (sp != null && mat != null) sp.SetSafeCodeMaterial(mat);
                _safeSave.SafeCode = new Il2CppStructArray<int>(code);
                _safeSave.SafeClueSellPointIds = new Il2CppStringArray(ids);
                world.Safe.Clear();
                world.Safe.Load(_safeConfig, _safeSave, _safeZones);
                Plugin.Logger.LogInfo("Safe code: using the host's code and clues.");
            }
            _appliedCode = enc;
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Safe code sync: {e.Message}"); }
    }

    private static string[] ToArray(Il2CppStringArray a)
    {
        var s = new string[a.Length];
        for (int i = 0; i < s.Length; i++) s[i] = a[i] ?? "";
        return s;
    }

    // ---- Loose keys ------------------------------------------------------------------------------

    private static void TickKeys()
    {
        double now = Peer.Now;
        if (now < _nextKeyPoll) return;
        _nextKeyPoll = now + KeyPollInterval;
        if (Plugin.Net.Links.Count == 0) { Keys.Clear(); return; }

        var seen = new HashSet<IntPtr>();
        foreach (var k in Object.FindObjectsOfType<QuadrillionCarrots.Key>())
        {
            if (k == null) continue;
            var id = k.Pointer;
            if (k._collected)
            {
                // Picked up here (not by our own sync): take it out of everyone's world.
                if (Keys.TryGetValue(id, out var was) && !RemovedHere.Contains(id)) SendTaken(was.Pos);
                Keys.Remove(id);
                RemovedHere.Add(id);
                continue;
            }
            seen.Add(id);
            Keys[id] = (k, k.transform.position);
        }
        // Gone without being seen collected (picked up between polls): still a pick-up.
        var gone = new List<IntPtr>();
        foreach (var (id, e) in Keys) if (!seen.Contains(id)) gone.Add(id);
        foreach (var id in gone)
        {
            if (!RemovedHere.Contains(id)) SendTaken(Keys[id].Pos);
            Keys.Remove(id);
        }
    }

    private static void SendTaken(Vector3 pos)
    {
        var w = new byte[12];
        BitConverter.TryWriteBytes(w.AsSpan(0), pos.x);
        BitConverter.TryWriteBytes(w.AsSpan(4), pos.y);
        BitConverter.TryWriteBytes(w.AsSpan(8), pos.z);
        Plugin.Reliable.Send(MsgType.KeyTaken, w);
    }

    private static void OnKeyTaken(byte[] p)
    {
        if (p.Length < 12) return;
        var pos = new Vector3(BitConverter.ToSingle(p, 0), BitConverter.ToSingle(p, 4), BitConverter.ToSingle(p, 8));
        QuadrillionCarrots.Key best = null;
        float bestDist = KeyMatchDistance;
        foreach (var k in Object.FindObjectsOfType<QuadrillionCarrots.Key>())
        {
            if (k == null || k._collected) continue;
            float d = Vector3.Distance(k.transform.position, pos);
            if (d < bestDist) { bestDist = d; best = k; }
        }
        if (best == null) return;
        TakenByOthers.Add(best.transform.position);
        RemovedHere.Add(best.Pointer);
        Keys.Remove(best.Pointer);
        best._collected = true;
        Object.Destroy(best.gameObject);
    }
}

[HarmonyPatch(typeof(SafeService), nameof(SafeService.Load))]
internal static class WorldExtrasPatches
{
    private static void Prefix()
    {
        try { WorldExtras.BeforeSafeLoad(); }
        catch (Exception e) { Plugin.Logger.LogWarning($"Safe code sync: {e.Message}"); }
    }

    private static void Postfix(SafeCodeConfig config, WorldSave save, Il2CppSystem.Collections.Generic.IReadOnlyList<Zone> zones) =>
        WorldExtras.AfterSafeLoad(config, save, zones);
}
