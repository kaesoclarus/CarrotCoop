using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using QuadrillionCarrots;
using UnityEngine;
using Chunk = QuadrillionCarrots.CarrotManagerBurst.Chunk;

namespace CarrotCoop;

/// <summary>
/// The replant lever, together. Alone, the lever plants back every carrot of a field the game can't account for: not
/// growing, not lying loose, not sold, not in a robot, box or drone, not in your inventory. With friends, the carrots
/// in *their* inventories looked lost too, so pulling it planted those again: duplicates. And it picks where to plant
/// at random, so each game would plant different carrots.
/// Now only the host's game replants, once, for everyone:
///   - A joiner's lever asks the host. Joiners tell the host what they carry, so those carrots aren't "lost".
///   - The host's game replants as usual; we see which carrots came back (no longer marked picked) and send that list.
///   - Every other game plants exactly those carrots again, where the game itself would put them.
/// Loose carrots the lever gathers up disappear from the host's world, which loose carrot sharing passes on as usual.
/// </summary>
internal static class Replant
{
    private static readonly Dictionary<uint, int[]> Carried = new(); // host: each joiner's carrots per field
    private static readonly List<(int Key, List<int> Ids)> Incoming = new();
    private static readonly List<uint> Requests = new();
    private static Dictionary<int, Dictionary<int, ulong[]>> _before;
    private static bool _applying;
    private static int[] _lastReport;
    private static double _nextReport;
    private static uint _pulledBy;

    private static ReliableChannel Channel => Plugin.Reliable;
    private static bool IsHost => Plugin.Net.Mode == NetMode.Host;
    private static bool IsJoiner => Plugin.Net.Mode == NetMode.Join;
    private static bool Together => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Plugin.Net.Links.Count > 0;

    public static void Register(Peer net, ReliableChannel ch)
    {
        ch.On(MsgType.ReplantRequest, _ =>
        {
            if (IsHost && Channel.From != null && Requests.Count < 10) Requests.Add(Channel.From.RemoteSession);
        });
        ch.On(MsgType.InventoryReport, p =>
        {
            if (!IsHost || Channel.From == null || p.Length % 4 != 0 || p.Length > 4 * 256) return;
            var counts = new int[p.Length / 4];
            for (int i = 0; i < counts.Length; i++) counts[i] = Math.Max(0, BitConverter.ToInt32(p, i * 4));
            Carried[Channel.From.RemoteSession] = counts;
        });
        ch.On(MsgType.Replanted, p =>
        {
            if (IsHost || p.Length < 4) return;
            uint by = BitConverter.ToUInt32(p, 0);
            if (!LooseWire.TryDecodeIds(p.AsSpan(4).ToArray(), out int key, out var ids)) return;
            if (Incoming.Count < 200) Incoming.Add((key, ids));
            _pulledBy = by;
        });
        net.LinkRemoved += l => Carried.Remove(l.RemoteSession);
        net.LinkSessionChanged += (_, _) => _lastReport = null; // tell the host again
    }

    // ---- Every frame (player update) ---------------------------------------------------------------

    public static void Tick()
    {
        if (!Together) { Carried.Clear(); Incoming.Clear(); Requests.Clear(); return; }
        if (Peer.Now < Economy.ReadyAt) return;

        if (IsJoiner && Peer.Now >= _nextReport)
        {
            _nextReport = Peer.Now + 1;
            var inv = Economy.LocalInventory;
            var counts = inv != null ? inv.CarrotsByField : null;
            if (counts != null)
            {
                var now = new int[counts.Length];
                for (int i = 0; i < now.Length; i++) now[i] = counts[i];
                if (_lastReport == null || !now.AsSpan().SequenceEqual(_lastReport))
                {
                    _lastReport = now;
                    var b = new byte[now.Length * 4];
                    for (int i = 0; i < now.Length; i++) BitConverter.TryWriteBytes(b.AsSpan(i * 4), now[i]);
                    Channel.Send(MsgType.InventoryReport, b);
                }
            }
        }

        if (IsHost && Requests.Count > 0 && Game.World != null)
        {
            uint who = Requests[0];
            Requests.RemoveAt(0);
            _pulledBy = who;
            int n = Game.World.ReplantLostCarrots(); // runs through the patches below, as the host
            Hud.Show(n > 0 ? $"{Connection.NameOf(who)} pulled the replant lever: {n} carrot(s) planted again."
                           : $"{Connection.NameOf(who)} pulled the replant lever: no lost carrots to plant.");
        }

        if (Incoming.Count > 0)
        {
            int total = 0;
            foreach (var (key, ids) in Incoming) total += Apply(key, ids);
            Incoming.Clear();
            if (total > 0) Hud.Show($"Replant lever ({Connection.NameOf(_pulledBy)}): {total} carrot(s) planted again.");
        }
    }

    // ---- The host's lever -----------------------------------------------------------------------------

    internal static bool BeforeReplant(ref int result)
    {
        if (_applying || !Together) return true;
        if (IsJoiner)
        {
            Channel.Send(MsgType.ReplantRequest, Array.Empty<byte>());
            Plugin.Logger.LogInfo("Replant lever: asked the host's game to replant for everyone.");
            result = Math.Max(1, LooseCarrots.CountLying()); // the lever's own message; the host's count follows
            return false;
        }
        if (_pulledBy == 0) _pulledBy = Plugin.Net.LocalSession;
        _before = Snapshot();
        return true;
    }

    internal static void AfterReplant(int result)
    {
        var before = _before;
        _before = null;
        if (before == null) return;
        uint by = _pulledBy;
        _pulledBy = 0;
        int total = 0;
        foreach (var (key, m) in HarvestSync.AllManagers)
        {
            if (m == null || m.WasCollected || !before.TryGetValue(key, out var old)) continue;
            var ids = new List<int>();
            var now = m._collectedCarrots._chunks;
            foreach (var (chunkIndex, words) in old)
            {
                Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<ulong> cur = null;
                if (now.ContainsKey(chunkIndex)) cur = now[chunkIndex];
                for (int w = 0; w < words.Length; w++)
                {
                    ulong gone = words[w] & ~(cur != null && w < cur.Length ? cur[w] : 0UL);
                    for (int bit = 0; gone != 0 && bit < 64; bit++)
                        if ((gone & (1UL << bit)) != 0) ids.Add(chunkIndex * 4096 + w * 64 + bit);
                }
            }
            if (ids.Count == 0) continue;
            total += ids.Count;
            HarvestSync.Unpicked(key, ids);
            foreach (var id in ids) LooseCarrots.Replanted(m, key, id);
            foreach (var p in LooseWire.EncodeIds(key, ids))
            {
                var msg = new byte[4 + p.Length];
                BitConverter.TryWriteBytes(msg, by);
                p.CopyTo(msg, 4);
                Channel.Send(MsgType.Replanted, msg);
            }
        }
        Plugin.Logger.LogInfo($"Replant lever: the game planted {result}; {total} carrot(s) sent to the others to plant too.");
    }

    /// <summary>Host: carrots the joiners carry count as accounted for, like the host's own inventory.</summary>
    internal static void AddCarried(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int> byField)
    {
        if (byField == null || !IsHost || !Together) return;
        foreach (var counts in Carried.Values)
            for (int i = 0; i < counts.Length && i < byField.Length; i++) byField[i] += counts[i];
    }

    private static Dictionary<int, Dictionary<int, ulong[]>> Snapshot()
    {
        var all = new Dictionary<int, Dictionary<int, ulong[]>>();
        foreach (var (key, m) in HarvestSync.AllManagers)
        {
            if (m == null || m.WasCollected) continue;
            var dict = m._collectedCarrots._chunks;
            var copy = new Dictionary<int, ulong[]>();
            foreach (var chunkIndex in dict.Keys)
            {
                var words = dict[chunkIndex];
                var c = new ulong[words.Length];
                for (int i = 0; i < c.Length; i++) c[i] = words[i];
                copy[chunkIndex] = c;
            }
            all[key] = copy;
        }
        return all;
    }

    // ---- Everyone else: plant the same carrots -------------------------------------------------------

    /// <summary>
    /// Plant these carrots again the way the lever does: no longer picked, and where they're in a loaded chunk, added
    /// back exactly where the game generates them (each carrot's ID belongs to one chunk and one spot).
    /// </summary>
    private static int Apply(int key, List<int> ids)
    {
        CarrotManagerBurst m = null;
        foreach (var (k, mm) in HarvestSync.AllManagers) if (k == key) { m = mm; break; }
        if (m == null || m.WasCollected) return 0;
        HarvestSync.EnsureOffsets();
        var wanted = new HashSet<int>(ids);
        HarvestSync.Unpicked(key, ids);
        foreach (var id in ids) LooseCarrots.Replanted(m, key, id); // first: a loose copy may sit in a chunk list

        // Which chunk each carrot belongs to.
        var coords = new Dictionary<Vector2Int, List<int>>();
        var ranges = m._candidateRanges;
        for (int r = 0; r < ranges.Count; r++)
        {
            var range = ranges[r];
            int start = range.Item2, count = range.Item3;
            List<int> mine = null;
            foreach (var id in ids)
                if (id >= start && id < start + count) (mine ??= new List<int>()).Add(id);
            if (mine != null) coords[range.Item1] = mine;
        }

        _applying = true;
        int planted = 0, shown = 0;
        try
        {
            foreach (var id in ids)
            {
                m._collectedCarrots.Remove(id);
                m.ForgetDugUpCarrot(id);
            }
            float health = m._config != null ? m._config.Health : 1f;
            foreach (var (coord, inChunk) in coords)
            {
                m._chunks.TryGetValue(coord, out Chunk real);
                var shell = Shell(m, coord);
                if (shell == null) continue;
                try
                {
                    var list = new Il2CppSystem.Collections.Generic.List<Chunk>();
                    list.Add(shell);
                    var visit = (Action<int, Vector3, Quaternion, float, int>)((id, pos, rot, scale, field) =>
                    {
                        if (!wanted.Remove(id)) return;
                        planted++;
                        try { if (field >= 0 && field < m._fields.Count) m._fields[field].RemovePulled(); } catch { }
                        if (real == null) return; // not loaded here: it grows when the chunk loads, as it's no longer picked
                        real.AddCarrot(pos, rot, scale, field, id, health);
                        shown++;
                    });
                    m.GenerateChunksParallel(list, shell.Placement, visit);
                }
                finally { shell.Dispose(); }
                if (real != null)
                {
                    real.RenderCacheDirty = true;
                    real.SaveDirty = true;
                    HarvestSync.MarkDirty(m, real);
                }
            }
        }
        finally { _applying = false; }
        Plugin.Logger.LogInfo($"Replant lever: planted {planted} of {ids.Count} carrot(s) again ({shown} in view).");
        return planted;
    }

    /// <summary>
    /// An unregistered chunk for a coordinate, to work out where its planted carrots grow. The game's CreateChunk also
    /// registers what it makes (since the 2026-12-04 patch; CreateChunkShell before didn't), so it's taken straight
    /// back out and the real chunk, if loaded, put back.
    /// </summary>
    private static Chunk Shell(CarrotManagerBurst m, Vector2Int coord)
    {
        m._chunks.TryGetValue(coord, out Chunk real);
        if (real != null) m._chunks.Remove(coord);
        Chunk shell = null;
        try { shell = m.CreateChunk(coord, false); }
        finally
        {
            if (shell != null) { m._chunks.Remove(coord); m._chunkList.Remove(shell); }
            if (real != null) m._chunks[coord] = real;
        }
        return shell;
    }
}

[HarmonyPatch]
internal static class ReplantPatches
{
    [HarmonyPrefix, HarmonyPatch(typeof(WorldService), nameof(WorldService.ReplantLostCarrots))]
    private static bool BeforeReplant(ref int __result)
    {
        try { return Replant.BeforeReplant(ref __result); }
        catch (Exception e) { Plugin.Logger.LogError($"Replant lever: {e}"); return true; }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WorldService), nameof(WorldService.ReplantLostCarrots))]
    private static void AfterReplant(int __result)
    {
        try { Replant.AfterReplant(__result); }
        catch (Exception e) { Plugin.Logger.LogError($"Replant lever: {e}"); }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WorldService), "GetCarrotCargoByField")]
    private static void AfterCargo(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<int> __result)
    {
        try { Replant.AddCarried(__result); } catch { }
    }
}
