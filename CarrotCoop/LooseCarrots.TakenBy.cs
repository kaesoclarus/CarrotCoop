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

    private struct Pose { public Vector3 P; public Quaternion Q; public float S; public int Field; public double T; }

    private static readonly Dictionary<(int Key, int Id), Pose> GonePose = new();       // taken here, taker not known yet
    private static readonly Dictionary<(int Key, int Id), (uint Who, double T)> Takers = new(); // taker known, not gone here yet
    private static readonly Dictionary<(int Key, int Id), Pose> ProxyPose = new();      // a flying copy that just ended

    /// <summary>Taker: of these carrots our game reports as taken, the ones it showed flying into us.</summary>
    private static void SendTakenBy(int key, List<int> ids, List<Vector3> where)
    {
        List<int> mine = null;
        for (int i = 0; i < ids.Count; i++)
            if (PullFx.PickedHere(where[i], PickRadius)) (mine ??= new List<int>()).Add(ids[i]);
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
        if (!PoseOf(m, s, id, out var pose)) { Takers.Remove(k); return; }
        pose.T = now;
        if (Takers.Remove(k, out var t)) { if (now - t.T < TakenMemory) FlyPose(m, pose, t.Who); }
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

    private static void ClearTakenBy() { GonePose.Clear(); Takers.Clear(); ProxyPose.Clear(); }
}
