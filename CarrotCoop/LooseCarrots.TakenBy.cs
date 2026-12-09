using System;
using System.Collections.Generic;
using QuadrillionCarrots;
using UnityEngine;
using Chunk = QuadrillionCarrots.CarrotManagerBurst.Chunk;

namespace CarrotCoop;

/// <summary>
/// Loose carrots someone collected (vacuumed up, picked up, caught mid-air) fly into that player's figure in the other
/// games, the way they flew into them, instead of just vanishing. "Taken" already says which carrots are gone; this
/// says by whom, for the picture only: the player who took them sends their ids (only ones their own game showed
/// flying into them), the host passes on only those it gave that player, and each game flies its copy from where it
/// lay (or was flying) to the taker. Older mods don't send or read this message: their carrots just vanish, as before.
/// </summary>
internal static partial class LooseCarrots
{
    private const double TakenMemory = 2.0;
    private const float PickRadius = 2.5f;
    private const float PickRadiusFar = 10f; // the game reports some only where they lay; a long vacuum reaches this far

    private struct Pose { public Vector3 P; public Quaternion Q; public float S; public int Field; public double T; }

    private static readonly Dictionary<(int Key, int Id), Pose> GonePose = new();       // taken here, taker not known yet
    private static readonly Dictionary<(int Key, int Id), (uint Who, double T)> Takers = new(); // taker known, not gone here yet
    private static readonly Dictionary<(int Key, int Id), Pose> ProxyPose = new();      // a flying copy that just ended

    /// <summary>Taker: of these carrots our game reports as taken, the ones it showed flying into us.</summary>
    private static void SendTakenBy(int key, List<int> ids, List<Vector3> where)
    {
        List<int> mine = null;
        for (int i = 0; i < ids.Count; i++)
            if (PullFx.PickedHere(where[i], PickRadius) || (PullFx.PickedHere(where[i], PickRadiusFar) && RobotAt(where[i]) == 0))
                (mine ??= new List<int>()).Add(ids[i]);
        if (mine == null) return;
        foreach (var p in LooseWire.EncodeTakenBy(key, Plugin.Net.LocalSession, mine)) Channel.Send(MsgType.LooseTakenBy, p);
    }

    private static void OnTakenBy(byte[] p)
    {
        if (!_wasConnected || !LooseWire.TryDecodeTakenBy(p, out int key, out uint who, out var ids)) return;
        if (IsHost)
        {
            var from = Channel.From;
            if (from == null || from.RemoteSession != who) return;
            ids.RemoveAll(id => !Claims.IsBy(key, id, who)); // someone else had it first: it's theirs
            if (ids.Count == 0) return;
            foreach (var packet in LooseWire.EncodeTakenBy(key, who, ids)) Channel.Broadcast(MsgType.LooseTakenBy, packet, except: from);
        }
        double now = Peer.Now;
        CarrotManagerBurst m = null;
        foreach (var (k, mm) in HarvestSync.AllManagers) if (k == key) { m = mm; break; }
        foreach (var id in ids)
        {
            var k = (key, id);
            if (GonePose.Remove(k, out var pose)) { if (now - pose.T < TakenMemory) FlyPose(m, pose, who); }
            else Takers[k] = (who, now);
        }
        if (Takers.Count > 2000) Prune(now);
    }

    /// <summary>Another player took this carrot: just before it's removed here, see where it is (and fly it if we know who).</summary>
    private static void NoteGone(CarrotManagerBurst m, Share s, int id)
    {
        var k = (s.Key, id);
        double now = Peer.Now;
        if (!PoseOf(m, s, id, out var pose)) { Takers.Remove(k); if (RobotTakers.Remove(k)) _robotNoPose++; return; }
        pose.T = now;
        if (Takers.Remove(k, out var t)) { if (now - t.T < TakenMemory) FlyPose(m, pose, t.Who); }
        else if (RobotTakers.Remove(k, out var rt)) { if (now - rt.T < TakenMemory) FlyRobot(m, pose, rt.Robot); }
        else GonePose[k] = pose;
        if (GonePose.Count > 2000) Prune(now);
    }

    private static bool PoseOf(CarrotManagerBurst m, Share s, int id, out Pose pose)
    {
        pose = default;
        int field = s.Shared.TryGetValue(id, out var e) ? e.Rec.Field : 0;
        // A flying copy of it here (or one that just ended): that's where we see it.
        if (Proxies.TryGetValue((s.Key, id), out var px) && px.Go != null && !px.Go.WasCollected && px.Go)
        {
            var tr = px.Go.transform;
            pose = new Pose { P = tr.position, Q = tr.rotation, S = tr.localScale.x, Field = field };
            return true;
        }
        if (ProxyPose.Remove((s.Key, id), out var last) && Peer.Now - last.T < TakenMemory) { pose = last; pose.Field = field; return true; }
        // Moving or lying in our world.
        var dyn = m._interactableCarrots;
        for (int i = (dyn != null ? dyn.Count : 0) - 1; i >= 0; i--)
        {
            var c = dyn[i];
            if (c == null || c.PersistentId != id || c.IsCollected) continue;
            var sc = c.Scale;
            pose = new Pose { P = c.Position, Q = c.Rotation, S = Math.Max(sc.x, Math.Max(sc.y, sc.z)), Field = c.FieldId };
            return true;
        }
        Chunk chunk = null;
        int idx = -1;
        if (e != null && m._chunks.TryGetValue(m.WorldToChunk(e.Pos), out chunk) && chunk != null) idx = HarvestSync.IndexOfId(chunk, id);
        if (chunk != null && idx >= 0 && HarvestSync.MatrixAt(chunk, idx, out var mx))
        {
            pose = new Pose { P = new Vector3(mx.m03, mx.m13, mx.m23), Q = mx.rotation, S = mx.lossyScale.x, Field = HarvestSync.FieldIdAt(chunk, idx) };
            return true;
        }
        return false;
    }

    /// <summary>From EndProxy: the copy is going, remember where it was in case "taken by" follows.</summary>
    private static void NoteProxyEnd(int key, int id, Proxy p)
    {
        if (p?.Go == null || p.Go.WasCollected || !p.Go) return;
        var tr = p.Go.transform;
        ProxyPose[(key, id)] = new Pose { P = tr.position, Q = tr.rotation, S = tr.localScale.x, T = Peer.Now };
        if (ProxyPose.Count > 2000) Prune(Peer.Now);
    }

    private static void FlyPose(CarrotManagerBurst m, Pose pose, uint who)
    {
        if (m == null || m.WasCollected) return;
        float sc = pose.S > 0.01f ? pose.S : 1f;
        PullFx.Fly(m, pose.P, pose.Q, Vector3.one * sc, pose.Field, who);
    }

    private static void Prune(double now)
    {
        var drop = new List<(int, int)>();
        foreach (var (k, v) in GonePose) if (now - v.T > TakenMemory) drop.Add(k);
        foreach (var k in drop) GonePose.Remove(k);
        drop.Clear();
        foreach (var (k, v) in Takers) if (now - v.T > TakenMemory) drop.Add(k);
        foreach (var k in drop) Takers.Remove(k);
        drop.Clear();
        foreach (var (k, v) in ProxyPose) if (now - v.T > TakenMemory) drop.Add(k);
        foreach (var k in drop) ProxyPose.Remove(k);
    }

    private static void ClearTakenBy() { GonePose.Clear(); Takers.Clear(); ProxyPose.Clear(); RobotTakers.Clear(); RobotWork.Clear(); }

    // ---- Robots: a collector's carrots fly into it on joiners too ------------------------------------
    // Only the host's game runs robots. It notes where each collector is vacuuming (the game's own collect call); a
    // carrot it reports as taken near one is said to be that robot's, and each joiner plays the game's own robot pickup
    // animation (Robot.AnimateCollectedCarrot) on its copy. A picture only: what's in the robot comes from the host.

    private const double RobotMemory = 2.0;
    private const float RobotReachSlack = 2.5f;
    private static readonly Dictionary<int, (Vector3 At, float Radius, double T)> RobotWork = new();
    private static readonly Dictionary<(int Key, int Id), (int Robot, double T)> RobotTakers = new();
    private static int _robotAnimErrors, _robotNoId;
    private static int _robotFlights, _robotCollectCalls, _robotSentIds, _robotHeardIds, _robotNoRobot, _robotTooFar, _robotNoPose;

    private static string RobotStatus() =>
        _robotCollectCalls + _robotSentIds + _robotHeardIds == 0 ? "" :
        IsHost ? $"; robots: {_robotCollectCalls} collect calls, {_robotSentIds} carrots shown going into them"
               : $"; robots: {_robotHeardIds} carrots heard going into them, {_robotFlights} shown, {_robotNoPose} not lying here, {_robotNoRobot} robot not found, {_robotTooFar} too far";

    /// <summary>Host, from the patch on the game's robot collect: this robot is collecting around here now.</summary>
    internal static void NoteRobotCollecting(QuadrillionCarrots.AI.Robot r, float radius)
    {
        if (!IsHost || !_wasConnected || r == null) return;
        int id = Robots.IdOf(r);
        if (id == 0) { if (_robotNoId++ == 0) Plugin.Logger.LogInfo($"Loose carrots: '{r.gameObject.name}' is collecting but isn't a robot we know."); return; }
        if (_robotCollectCalls == 0) Plugin.Logger.LogInfo($"Loose carrots: '{r.gameObject.name}' is collecting (radius {radius:0.0}); others will see it.");
        Vector3 at;
        try { at = r.CollectorPickupCenter; } catch { at = r.transform.position; }
        RobotWork[id] = (at, radius, Peer.Now);
        _robotCollectCalls++;
    }

    private static void SendTakenByRobot(int key, List<int> ids, List<Vector3> where)
    {
        if (RobotWork.Count == 0 || ids.Count == 0) return;
        Dictionary<int, List<int>> by = null;
        for (int i = 0; i < ids.Count && i < where.Count; i++)
        {
            int best = RobotAt(where[i]);
            if (best == 0) continue;
            by ??= new Dictionary<int, List<int>>();
            if (!by.TryGetValue(best, out var list)) by[best] = list = new List<int>();
            list.Add(ids[i]);
        }
        if (by == null) return;
        foreach (var (rid, list) in by)
        {
            _robotSentIds += list.Count;
            foreach (var packet in LooseWire.EncodeTakenBy(key, unchecked((uint)rid), list)) Channel.Send(MsgType.LooseTakenByRobot, packet);
        }
    }

    /// <summary>Host: the collector robot vacuuming at this spot just now (0: none).</summary>
    private static int RobotAt(Vector3 p)
    {
        if (RobotWork.Count == 0) return 0;
        double now = Peer.Now;
        int best = 0;
        float bestD = float.MaxValue;
        foreach (var (rid, w) in RobotWork)
        {
            if (now - w.T > RobotMemory) continue;
            float dx = w.At.x - p.x, dz = w.At.z - p.z, d = dx * dx + dz * dz, reach = w.Radius + RobotReachSlack;
            if (d <= reach * reach && Math.Abs(w.At.y - p.y) < 4f && d < bestD) { best = rid; bestD = d; }
        }
        return best;
    }

    private static void OnTakenByRobot(byte[] p)
    {
        if (IsHost || !_wasConnected || !LooseWire.TryDecodeTakenBy(p, out int key, out uint robot, out var ids)) return;
        int rid = unchecked((int)robot);
        double now = Peer.Now;
        _robotHeardIds += ids.Count;
        CarrotManagerBurst m = null;
        foreach (var (k, mm) in HarvestSync.AllManagers) if (k == key) { m = mm; break; }
        foreach (var id in ids)
        {
            var k = (key, id);
            if (GonePose.Remove(k, out var pose)) { if (now - pose.T < TakenMemory) FlyRobot(m, pose, rid); }
            else RobotTakers[k] = (rid, now);
        }
        if (RobotTakers.Count > 2000)
        {
            var drop = new List<(int, int)>();
            foreach (var (k, v) in RobotTakers) if (now - v.T > TakenMemory) drop.Add(k);
            foreach (var k in drop) RobotTakers.Remove(k);
        }
    }

    private static void FlyRobot(CarrotManagerBurst m, Pose pose, int robotId)
    {
        if (m == null || m.WasCollected) return;
        var r = Robots.Find(robotId);
        if (r == null) { _robotNoRobot++; return; }
        var cam = Camera.main;
        if (cam != null && (cam.transform.position - pose.P).sqrMagnitude > 150f * 150f) { _robotTooFar++; return; }
        var profile = m.SelectedLodProfile;
        if (profile == null) return;
        float sc = pose.S > 0.01f ? pose.S : 1f;
        try { r.AnimateCollectedCarrot(profile, m._terrain, pose.P, pose.Q, Vector3.one * sc); }
        catch (Exception e) { if (_robotAnimErrors++ < 3) Plugin.Logger.LogWarning($"Loose carrots: robot pickup animation: {e.Message}"); return; }
        if (_robotFlights++ == 0) Plugin.Logger.LogInfo("Loose carrots: showing a robot collecting the host's way.");
    }
}

/// <summary>Host: where each collector robot is vacuuming (see LooseCarrots.NoteRobotCollecting).</summary>
[HarmonyLib.HarmonyPatch]
internal static class RobotCollectPatch
{
    [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(CarrotManagerBurst), nameof(CarrotManagerBurst.CollectLooseCarrots),
        new[] { typeof(QuadrillionCarrots.AI.Robot), typeof(float), typeof(int) },
        new[] { HarmonyLib.ArgumentType.Normal, HarmonyLib.ArgumentType.Normal, HarmonyLib.ArgumentType.Ref })]
    private static void BeforeCollect(QuadrillionCarrots.AI.Robot robot, float radius)
    {
        try { LooseCarrots.NoteRobotCollecting(robot, radius); } catch { }
    }
}
