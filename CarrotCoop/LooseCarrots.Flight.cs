using System;
using System.Collections.Generic;
using QuadrillionCarrots;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// Loose carrots in flight, seen live: a carrot flying here (dug out with the pitchfork, hit by a rake, blown about)
/// is sent 15 times a second while it moves, and the other games show a copy of it flying the same way. Each game's
/// carrot physics are its own, so the copy is only a picture: when the carrot comes to rest the usual "landed" message
/// lays the real one down there, and if it's collected mid-air the copy just goes.
/// A carrot resting in our game that another player sets moving is taken away here while they move it.
/// </summary>
internal static partial class LooseCarrots
{
    private const double FlightEvery = 1.0 / 15;
    private const double ShowBehind = 0.12;   // show flights this far in the past, so there's always a next pose
    private const double ProxyTimeout = 1.5;  // nothing heard about a flight this long: drop its copy
    private const double IgnoreAfterEnd = 0.4;

    private sealed class Sample { public double T; public Vector3 P; public Quaternion Q; }

    private sealed class Proxy
    {
        public GameObject Go;
        public readonly List<Sample> Samples = new();
        public double Last;
    }

    private static readonly Dictionary<(int Key, int Id), Proxy> Proxies = new();
    private static readonly Dictionary<(int Key, int Id), double> Ended = new();
    private static readonly List<LooseRec> FlightOut = new();
    private static readonly HashSet<int> FlightSeen = new();
    private static int _flightsShown;

    // ---- Sending ---------------------------------------------------------------------------------------

    private static void SendFlights(CarrotManagerBurst m, int key, Share s)
    {
        FlightOut.Clear();
        FlightSeen.Clear();
        bool host = IsHost;
        var dyn = m._interactableCarrots;
        int n = dyn != null ? dyn.Count : 0;
        for (int i = 0; i < n; i++)
        {
            var c = dyn[i];
            if (c == null) continue;
            int id = c.PersistentId;
            if (id < 0 || c.IsCollected || s.Withdraw.ContainsKey(id)) continue;
            if (c.Settled)
            {
                if (s.Streamed.Remove(id)) s.ForceLanded.Add(id); // came to rest: the next poll says exactly where
                FlightSeen.Add(id);
                continue;
            }
            if (!(host || s.DugHere.Contains(id) || s.Shared.ContainsKey(id) || s.Streamed.Contains(id))) continue;
            FlightSeen.Add(id);
            s.Streamed.Add(id);
            FlightOut.Add(RecOf(c));
        }
        // Streamed ones that went without landing (collected, or out of the world): their copies go too.
        List<int> gone = null;
        foreach (var id in s.Streamed) if (!FlightSeen.Contains(id)) (gone ??= new List<int>()).Add(id);
        if (gone != null)
            foreach (var id in gone)
            {
                s.Streamed.Remove(id);
                FlightOut.Add(new LooseRec { Id = id, Scale = 0 });
            }
        if (FlightOut.Count == 0) return;
        foreach (var p in LooseWire.EncodeFlight(key, FlightOut)) Plugin.Net.Broadcast(p);
    }

    // ---- Receiving (every frame, from the player update) -------------------------------------------------

    private static void TickFlights(bool connected)
    {
        var q = Plugin.Net.LooseFlights;
        if (!connected || _world == IntPtr.Zero)
        {
            q.Clear();
            if (Proxies.Count > 0) ClearProxies();
            return;
        }
        double now = Peer.Now;
        while (q.Count > 0)
        {
            var (from, data) = q.Dequeue();
            if (IsHost && Plugin.Net.Links.Count > 1) Plugin.Net.Broadcast(data, except: from); // pass on to the others
            if (!LooseWire.TryDecodeFlight(data, out int key, out var recs)) continue;
            foreach (var r in recs) OnFlight(key, r, now);
        }
        if (Proxies.Count == 0) return;

        List<(int, int)> stale = null;
        double t = now - ShowBehind;
        foreach (var (k, p) in Proxies)
        {
            if (now - p.Last > ProxyTimeout || p.Go == null || p.Go.WasCollected) { (stale ??= new()).Add(k); continue; }
            var smp = p.Samples;
            while (smp.Count > 2 && smp[1].T <= t) smp.RemoveAt(0);
            Vector3 pos; Quaternion rot;
            if (smp.Count >= 2 && t > smp[0].T)
            {
                float f = Mathf.Clamp01((float)((t - smp[0].T) / Math.Max(1e-4, smp[1].T - smp[0].T)));
                pos = Vector3.Lerp(smp[0].P, smp[1].P, f);
                rot = Quaternion.Slerp(smp[0].Q, smp[1].Q, f);
            }
            else { pos = smp[0].P; rot = smp[0].Q; }
            p.Go.transform.SetPositionAndRotation(pos, rot);
        }
        if (stale != null) foreach (var k in stale) EndProxy(k.Item1, k.Item2);
    }

    private static void OnFlight(int key, in LooseRec r, double now)
    {
        var k = (key, r.Id);
        if (r.Scale <= 0) { EndProxy(key, r.Id); return; }
        if (Ended.TryGetValue(k, out var until))
        {
            if (now < until) return; // a late flight packet for one that already landed or went
            Ended.Remove(k);
        }
        var q = new Quaternion(r.Qx, r.Qy, r.Qz, r.Qw);
        if (q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w < 0.5f) q = Quaternion.identity;
        if (!Proxies.TryGetValue(k, out var p))
        {
            var go = MakeCopy(key, r.Scale);
            if (go == null) return;
            Proxies[k] = p = new Proxy { Go = go };
            Get(key).Hide.Add(r.Id);
            if (_flightsShown++ < 3) Log("Loose carrots: showing a carrot another player set flying.");
        }
        p.Last = now;
        p.Samples.Add(new Sample { T = now, P = new Vector3(r.X, r.Y, r.Z), Q = q });
        if (p.Samples.Count > 16) p.Samples.RemoveAt(0);
    }

    /// <summary>After the carrot manager's update: take away our resting copies of carrots someone else moves.</summary>
    private static void HideMoved(CarrotManagerBurst m, Share s)
    {
        foreach (var id in s.Hide)
        {
            var dyn = m._interactableCarrots;
            bool ownFlight = false;
            for (int i = (dyn != null ? dyn.Count : 0) - 1; i >= 0; i--)
            {
                var c = dyn[i];
                if (c != null && c.PersistentId == id && !c.Settled && !c.IsCollected) { ownFlight = true; break; }
            }
            if (ownFlight) continue; // we're moving it ourselves too: leave ours be
            Vector3? near = null;
            if (s.Shared.TryGetValue(id, out var e)) near = e.Pos;
            s.Shared.Remove(id);  // not ours to report as taken: the mover says where it lands, or who took it
            s.Moving.Remove(id);
            RemoveFromWorld(m, id, near);
        }
        s.Hide.Clear();
    }

    private static void EndProxy(int key, int id)
    {
        var k = (key, id);
        if (Proxies.Remove(k, out var p) && p.Go != null && !p.Go.WasCollected && p.Go) { NoteProxyEnd(key, id, p); Object.Destroy(p.Go); }
        Ended[k] = Peer.Now + IgnoreAfterEnd;
        if (Ended.Count > 2000) Ended.Clear();
    }

    private static void ClearProxies()
    {
        foreach (var p in Proxies.Values)
            if (p.Go != null && !p.Go.WasCollected && p.Go) Object.Destroy(p.Go);
        Proxies.Clear();
        Ended.Clear();
        ClearTakenBy();
    }

    // ---- The copy -----------------------------------------------------------------------------------------

    private static Mesh _mesh;
    private static Material _material;
    private static bool _lookTried;

    /// <summary>A carrot drawn the way the game draws its closest loose carrots (its own mesh and material).</summary>
    private static GameObject MakeCopy(int key, float scale)
    {
        if (!_lookTried)
        {
            _lookTried = true;
            try
            {
                foreach (var (_, m) in HarvestSync.AllManagers)
                {
                    if (m == null || m.WasCollected) continue;
                    var lods = m._levelsOfDetail;
                    if (lods == null || lods.Length == 0) continue;
                    _mesh = lods[0].Mesh;
                    _material = lods[0].Material;
                    if (_mesh != null && _material != null) break;
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning($"Loose carrots: no carrot look for flying copies ({e.Message}); using a plain shape."); }
        }
        var go = new GameObject("CarrotCoop flying carrot");
        if (_mesh != null && _material != null)
        {
            go.AddComponent<MeshFilter>().sharedMesh = _mesh;
            go.AddComponent<MeshRenderer>().sharedMaterial = _material;
        }
        else
        {
            var part = Ghost.Part(PrimitiveType.Capsule, go.transform, Vector3.zero, new Vector3(0.12f, 0.15f, 0.12f));
            part.transform.localRotation = Quaternion.Euler(90, 0, 0);
            Ghost.Tint(part, new Color(1f, 0.5f, 0.1f));
        }
        go.transform.localScale = Vector3.one * Mathf.Clamp(scale, 0.05f, 20f);
        return go;
    }
}
