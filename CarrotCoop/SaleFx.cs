using System;
using System.Collections.Generic;
using QuadrillionCarrots;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// Carrots leaving someone's inventory (or box) for a sell point, seen by everyone. When a game sells, the sell point
/// flies the carrots in from where they came (SellPoint.SpawnSaleCarrot -> CarrotPickupBatch.AddSale); only that game
/// showed it. Now each carrot's start, size and arc are sent, and the other games fly the same carrots into the same
/// sell point with a batch of our own that has no arrival callback: a picture only, the sale and its coins happen
/// once, where they did (the team wallet shares the coins as before).
/// </summary>
internal static class SaleFx
{
    private const int PerSecond = 300;
    private const float MaxView = 150f;

    private struct Fly { public Vector3 From; public float Scale, EndScale; }

    private sealed class Batch { public Vector3 Target; public float Height, Arc; public readonly List<Fly> Carrots = new(); }

    private static readonly Dictionary<IntPtr, Batch> Out = new();         // by the sell point's target transform
    private static readonly Dictionary<IntPtr, SellPoint> TargetOf = new(); // target transform -> its sell point
    private static readonly HashSet<IntPtr> NotSale = new();                // targets that aren't a sell point's
    private static List<SellPoint> _points = new();
    private static double _pointsAt;
    private static CarrotPickupBatch _batch;
    private static IntPtr _world;
    private static int _budget = PerSecond, _shown;
    private static double _budgetAt;
    private static bool _loggedShow, _loggedSend;

    public static void Register(ReliableChannel ch) => ch.On(MsgType.SaleCarrots, p => { try { OnSale(p); } catch (Exception e) { Plugin.Logger.LogWarning($"Sale animation: {e.Message}"); } });

    private static bool Sharing => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Connection.Connected;

    public static bool IsOurs(CarrotPickupBatch b) => _batch != null && b != null && b.Pointer == _batch.Pointer;

    // ---- Our sales -------------------------------------------------------------------------------------

    /// <summary>From the patch on AddSale: one carrot flying into a sell point here.</summary>
    internal static void Note(CarrotPickupBatch b, Transform target, Vector3 from, Vector3 scale, Vector3 endScale, float height, float arc)
    {
        if (target == null || IsOurs(b) || !Sharing) return;
        if (!IsSellPointTarget(target)) return; // drones' and other transfers aren't sales
        if (!Out.TryGetValue(target.Pointer, out var o))
            Out[target.Pointer] = o = new Batch { Target = target.position, Height = height, Arc = arc };
        if (o.Carrots.Count < 400) o.Carrots.Add(new Fly { From = from, Scale = Max(scale), EndScale = Max(endScale) });
    }

    private static float Max(Vector3 v) => Math.Max(v.x, Math.Max(v.y, v.z));

    private static bool IsSellPointTarget(Transform t)
    {
        if (TargetOf.TryGetValue(t.Pointer, out var sp) && sp != null && !sp.WasCollected && sp) return true;
        if (NotSale.Contains(t.Pointer)) return false;
        RefreshPoints(force: true);
        if (TargetOf.ContainsKey(t.Pointer)) return true;
        if (NotSale.Count > 200) NotSale.Clear();
        NotSale.Add(t.Pointer);
        return false;
    }

    private static void Send()
    {
        foreach (var o in Out.Values)
        {
            for (int start = 0; start < o.Carrots.Count; start += 40)
            {
                int n = Math.Min(40, o.Carrots.Count - start);
                var b = new byte[4 + 12 + 8 + 2 + n * 20];
                BitConverter.TryWriteBytes(b.AsSpan(0), Plugin.Reliable.Session);
                Put(b, 4, o.Target);
                BitConverter.TryWriteBytes(b.AsSpan(16), o.Height);
                BitConverter.TryWriteBytes(b.AsSpan(20), o.Arc);
                BitConverter.TryWriteBytes(b.AsSpan(24), (ushort)n);
                for (int i = 0; i < n; i++)
                {
                    var c = o.Carrots[start + i];
                    int at = 26 + i * 20;
                    Put(b, at, c.From);
                    BitConverter.TryWriteBytes(b.AsSpan(at + 12), c.Scale);
                    BitConverter.TryWriteBytes(b.AsSpan(at + 16), c.EndScale);
                }
                Plugin.Reliable.Send(MsgType.SaleCarrots, b);
            }
        }
        if (!_loggedSend) { _loggedSend = true; Plugin.Logger.LogInfo("Sale animation: showing our sales to the other players."); }
        Out.Clear();
    }

    private static void Put(byte[] b, int at, Vector3 v)
    {
        BitConverter.TryWriteBytes(b.AsSpan(at), v.x);
        BitConverter.TryWriteBytes(b.AsSpan(at + 4), v.y);
        BitConverter.TryWriteBytes(b.AsSpan(at + 8), v.z);
    }

    private static Vector3 Get(byte[] b, int at) =>
        new(BitConverter.ToSingle(b, at), BitConverter.ToSingle(b, at + 4), BitConverter.ToSingle(b, at + 8));

    // ---- Others' sales ---------------------------------------------------------------------------------

    private static void OnSale(byte[] p)
    {
        if (p.Length < 26) return;
        if (BitConverter.ToUInt32(p, 0) == Plugin.Reliable.Session) return;
        var target = Get(p, 4);
        float height = BitConverter.ToSingle(p, 16), arc = BitConverter.ToSingle(p, 20);
        int n = BitConverter.ToUInt16(p, 24);
        if (p.Length < 26 + n * 20 || !float.IsFinite(target.x + target.y + target.z + height + arc)) return;
        var cam = Camera.main;
        if (cam != null && (cam.transform.position - target).sqrMagnitude > MaxView * MaxView) return;
        var sp = PointAt(target);
        if (sp == null) return;
        Transform to;
        AnimationCurve curve;
        try { to = sp._carrotTarget; curve = sp._sellCurve; } catch { return; }
        if (to == null) return;
        CarrotLodProfile profile = null;
        Terrain terrain = null;
        foreach (var (_, m) in HarvestSync.AllManagers)
            if (m != null && !m.WasCollected && m.SelectedLodProfile != null) { profile = m.SelectedLodProfile; terrain = m._terrain; break; }
        if (profile == null) return;
        if (Peer.Now >= _budgetAt) { _budgetAt = Peer.Now + 1; _budget = PerSecond; }
        _batch ??= new CarrotPickupBatch(null);
        for (int i = 0; i < n && _budget > 0; i++)
        {
            int at = 26 + i * 20;
            var from = Get(p, at);
            float sc = BitConverter.ToSingle(p, at + 12), end = BitConverter.ToSingle(p, at + 16);
            if (!float.IsFinite(from.x + from.y + from.z + sc + end)) continue;
            if (sc <= 0.01f) sc = 1f;
            _batch.AddSale(profile, null, to, from, UnityEngine.Random.rotation, Vector3.one * sc, Vector3.one * Math.Max(end, 0f), 0, curve, height, arc);
            _budget--;
            _shown++;
        }
        if (!_loggedShow) { _loggedShow = true; Plugin.Logger.LogInfo("Sale animation: showing another player's sale."); }
    }

    private static SellPoint PointAt(Vector3 target)
    {
        RefreshPoints(force: false);
        SellPoint best = null;
        float bestD = 4f * 4f;
        foreach (var sp in _points)
        {
            if (sp == null || sp.WasCollected || !sp) continue;
            Transform t;
            try { t = sp._carrotTarget; } catch { continue; }
            if (t == null) continue;
            float d = (t.position - target).sqrMagnitude;
            if (d < bestD) { best = sp; bestD = d; }
        }
        return best;
    }

    private static void RefreshPoints(bool force)
    {
        if (!force && Peer.Now < _pointsAt) return;
        if (force && Peer.Now < _pointsAt - 9) return; // looked a moment ago
        _pointsAt = Peer.Now + 10;
        _points = new List<SellPoint>();
        TargetOf.Clear();
        NotSale.Clear();
        foreach (var sp in Object.FindObjectsOfType<SellPoint>())
        {
            if (sp == null) continue;
            _points.Add(sp);
            try { var t = sp._carrotTarget; if (t != null) TargetOf[t.Pointer] = sp; } catch { }
        }
    }

    /// <summary>Every frame: send this frame's sales, fly the others'.</summary>
    public static void Tick()
    {
        var w = Game.World;
        var ptr = w != null ? w.Pointer : IntPtr.Zero;
        if (ptr != _world) { Clear(); _world = ptr; }
        if (Out.Count > 0) { if (Sharing) Send(); else Out.Clear(); }
        if (_batch != null) _batch.Update(Time.deltaTime, true);
    }

    public static void Clear()
    {
        try { _batch?.Dispose(); } catch { }
        _batch = null;
        Out.Clear();
        TargetOf.Clear();
        _points = new List<SellPoint>();
        _pointsAt = 0;
    }
}

/// <summary>Our game's sell points flying carrots in (see SaleFx).</summary>
[HarmonyLib.HarmonyPatch]
internal static class SaleFxPatch
{
    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(CarrotPickupBatch), nameof(CarrotPickupBatch.AddSale),
        new[] { typeof(CarrotLodProfile), typeof(Terrain), typeof(Transform), typeof(Vector3), typeof(Quaternion), typeof(Vector3),
                typeof(Vector3), typeof(int), typeof(AnimationCurve), typeof(float), typeof(float) })]
    private static void AfterAddSale(CarrotPickupBatch __instance, Transform target, Vector3 position, Vector3 scale, Vector3 endScale, float height, float arcHeight)
    {
        try { SaleFx.Note(__instance, target, position, scale, endScale, height, arcHeight); } catch { }
    }
}
