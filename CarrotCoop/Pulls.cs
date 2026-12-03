using System;
using System.Collections.Generic;
using QuadrillionCarrots;
using UnityEngine;
using Chunk = QuadrillionCarrots.CarrotManagerBurst.Chunk;

namespace CarrotCoop;

/// <summary>
/// Pull progress, shared: a carrot someone is pulling rises out of the ground in everyone's game as it happens.
///
/// The game keeps each planted carrot's health in its chunk, and draws a carrot higher out of the ground the less it
/// has left (Chunk.UpdateMatrix). Ten times a second each game looks at the carrots around its own player; any that
/// are being pulled (or were and are whole again) are sent with how much they have left. The other games lower theirs
/// to match, never raise it from their own pulling: two players pulling the same carrot add up, and as soon as one
/// of them gets it, harvest sync takes it out of the other games, so it's very hard to both get the same carrot.
/// A carrot is never taken down to nothing here: only the game that pulls it out finishes it.
/// </summary>
internal static unsafe class Pulls
{
    private const double SendEvery = 0.1;
    private const float Step = 0.03f;     // send again when it changed this much
    private const float Ours = 0.015f;    // closer than this to what another player set: their pulling, not ours
    private const float Floor = 0.02f;    // others never take a carrot below this

    private static readonly Dictionary<(int Key, int Id), float> Sent = new();     // what we last said about our pulls
    private static readonly Dictionary<(int Key, int Id), float> Applied = new();  // what we set from others' pulls
    private static readonly Dictionary<int, List<PullRec>> Incoming = new();
    private static readonly HashSet<(int, int)> Seen = new();
    private static double _nextSend;
    private static bool _stopped;
    private static int _errors, _logBudget = 20;
    private static IntPtr _world;

    private static bool Connected => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Plugin.Net.Links.Count > 0;

    public static void Register(ReliableChannel ch) => ch.On(MsgType.PullProgress, p =>
    {
        if (_stopped || !PullWire.TryDecode(p, out int key, out var recs)) return;
        if (!Incoming.TryGetValue(key, out var list)) Incoming[key] = list = new List<PullRec>();
        if (list.Count > 5000) list.Clear();
        list.AddRange(recs);
    });

    public static void Stop() => _stopped = true;

    public static void Tick(PlayerCharacter player)
    {
        if (_stopped) return;
        var world = Game.World;
        var ptr = world != null ? world.Pointer : IntPtr.Zero;
        if (ptr != _world) { _world = ptr; Sent.Clear(); Applied.Clear(); Incoming.Clear(); }
        if (!Connected || Plugin.Net.Mode == NetMode.Echo) { Incoming.Clear(); return; }
        if (Peer.Now < Economy.ReadyAt) return;
        try
        {
            if (Incoming.Count > 0) Apply();
            if (Peer.Now >= _nextSend)
            {
                _nextSend = Peer.Now + SendEvery;
                Scan(player.GetPosition());
            }
        }
        catch (Exception e)
        {
            if (_errors++ < 3) Plugin.Logger.LogError($"Pull progress: {e}");
            if (_errors > 20) { _stopped = true; Plugin.Logger.LogError("Pull progress sharing stopped after repeated errors."); }
        }
    }

    private static void Scan(Vector3 at)
    {
        Seen.Clear();
        foreach (var (key, m) in HarvestSync.AllManagers)
        {
            if (m == null || m.WasCollected) continue;
            List<PullRec> outgoing = null;
            var center = m.WorldToChunk(at);
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            {
                var coord = new Vector2Int(center.x + dx, center.y + dy);
                if (!m._chunks.TryGetValue(coord, out Chunk chunk) || chunk == null) continue;
                HarvestSync.Healths(chunk, out float* h, out float* max, out int n);
                for (int i = 0; i < n; i++)
                {
                    float mx = max[i];
                    if (mx <= 0 || h[i] >= mx * 0.999f) continue;
                    float left = h[i] / mx;
                    int id = HarvestSync.PersistentIdAt(chunk, i);
                    if (id < 0) continue;
                    var k = (key, id);
                    if (Applied.TryGetValue(k, out var theirs) && Math.Abs(theirs - left) < Ours) continue; // not ours
                    Applied.Remove(k);
                    Seen.Add(k);
                    if (Sent.TryGetValue(k, out var last) && Math.Abs(last - left) < Step) continue;
                    Sent[k] = left;
                    (outgoing ??= new List<PullRec>()).Add(new PullRec { Id = id, ChunkX = (short)coord.x, ChunkY = (short)coord.y, Left = left });
                }
            }
            // Ones we were pulling that are whole again (let go and healed) or gone (pulled out: harvest sync says so).
            List<(int, int)> done = null;
            foreach (var k in Sent.Keys)
                if (k.Key == key && !Seen.Contains(k)) (done ??= new List<(int, int)>()).Add(k);
            if (done != null)
                foreach (var k in done)
                {
                    Sent.Remove(k);
                    (outgoing ??= new List<PullRec>()).Add(new PullRec { Id = k.Item2, ChunkX = short.MinValue, ChunkY = short.MinValue, Left = 1f });
                }
            if (outgoing == null) continue;
            foreach (var p in PullWire.Encode(key, outgoing)) Plugin.Reliable.Send(MsgType.PullProgress, p);
        }
    }

    private static void Apply()
    {
        int lowered = 0;
        foreach (var (key, recs) in Incoming)
        {
            CarrotManagerBurst m = null;
            foreach (var (k, mm) in HarvestSync.AllManagers) if (k == key) { m = mm; break; }
            if (m == null || m.WasCollected) continue;
            foreach (var r in recs)
            {
                Chunk chunk = null;
                int idx = -1;
                if (r.ChunkX != short.MinValue && m._chunks.TryGetValue(new Vector2Int(r.ChunkX, r.ChunkY), out chunk) && chunk != null)
                    idx = HarvestSync.IndexOfId(chunk, r.Id);
                else if (Applied.ContainsKey((key, r.Id)))
                    HarvestSync.FindCarrot(m, r.Id, null, out chunk, out idx);
                if (chunk == null || idx < 0) continue; // not loaded here, or already gone
                HarvestSync.Healths(chunk, out float* h, out float* max, out int n);
                if (idx >= n || max[idx] <= 0) continue;
                float mx = max[idx], current = h[idx] / mx;
                var k = (key, r.Id);
                if (r.Left >= 0.999f)
                {
                    // They let go and it healed: undo what we showed of their pull, unless we've been pulling it since.
                    if (Applied.TryGetValue(k, out var shown) && Math.Abs(shown - current) < Ours) h[idx] = mx;
                    else continue;
                    Applied.Remove(k);
                }
                else
                {
                    float target = Math.Max(r.Left, Floor);
                    if (target >= current) continue; // we're further along ourselves
                    h[idx] = target * mx;
                    Applied[k] = target;
                    lowered++;
                }
                chunk.UpdateMatrix(idx);
                HarvestSync.MarkDirty(m, chunk);
            }
        }
        Incoming.Clear();
        if (lowered > 0 && _logBudget-- > 0) Plugin.Logger.LogInfo($"Pull progress: showing {lowered} carrot(s) another player is pulling.");
    }
}
