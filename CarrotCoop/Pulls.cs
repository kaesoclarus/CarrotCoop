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

    private const double Refresh = 3;     // a carrot we left half pulled: say so again this often (others forget after 10 s)

    private sealed class Ours_ { public float Left; public double T; public Vector2Int Chunk; }
    private static readonly Dictionary<(int Key, int Id), Ours_> Sent = new();    // what we last said about our pulls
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
        if (ptr != _world) { _world = ptr; Sent.Clear(); Applied.Clear(); Incoming.Clear(); Showing.Clear(); }
        if (!Connected || Plugin.Net.Mode == NetMode.Echo) { Incoming.Clear(); Showing.Clear(); return; }
        if (Peer.Now < Economy.ReadyAt) return;
        try
        {
            if (Incoming.Count > 0) Apply();
            Animate();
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
                    Report(k, coord, left, ref outgoing);
                }
            }
            // Ones we were pulling and no longer see near us: still half out where we left them (walked away: keep
            // telling the others, or they'd see it sink back), whole again (let go and healed) or gone (pulled out:
            // harvest sync says so).
            List<(int, int)> done = null;
            List<((int, int) K, Vector2Int C, float Left)> away = null;
            foreach (var (k, o) in Sent)
            {
                if (k.Key != key || Seen.Contains(k)) continue;
                if (Math.Abs(o.Chunk.x - center.x) > 1 || Math.Abs(o.Chunk.y - center.y) > 1)
                {
                    float l = LeftOf(m, o.Chunk, k.Item2);
                    if (l > 0 && l < 0.999f) { (away ??= new()).Add((k, o.Chunk, l)); continue; }
                }
                (done ??= new List<(int, int)>()).Add(k);
            }
            if (away != null) foreach (var (k, c, l) in away) Report(k, c, l, ref outgoing);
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

    private static void Report((int Key, int Id) k, Vector2Int coord, float left, ref List<PullRec> outgoing)
    {
        double now = Peer.Now;
        if (Sent.TryGetValue(k, out var last) && Math.Abs(last.Left - left) < Step && now - last.T < Refresh) return;
        Sent[k] = new Ours_ { Left = left, T = now, Chunk = coord };
        (outgoing ??= new List<PullRec>()).Add(new PullRec { Id = k.Id, ChunkX = (short)coord.x, ChunkY = (short)coord.y, Left = left });
    }

    /// <summary>How much this planted carrot has left (0..1), or -1 if it isn't there (pulled out, or not loaded).</summary>
    private static float LeftOf(CarrotManagerBurst m, Vector2Int coord, int id)
    {
        if (!m._chunks.TryGetValue(coord, out Chunk chunk) || chunk == null) return -1;
        int idx = HarvestSync.IndexOfId(chunk, id);
        if (idx < 0) return -1;
        HarvestSync.Healths(chunk, out float* h, out float* max, out int n);
        if (idx >= n || max[idx] <= 0) return -1;
        return h[idx] / max[idx];
    }

    // Carrots another player is pulling, as shown here: eased towards their latest value every frame (updates come
    // ~10 times a second in steps; set straight away the carrot jumps between stages), and held there so our own game
    // doesn't heal it back up in between (which made it bob: healed, lowered again, healed...).
    private sealed class Shown
    {
        public Vector2Int Chunk;
        public float Target, Now, Drawn = -1;
        public double Heard;
    }
    private static readonly Dictionary<(int Key, int Id), Shown> Showing = new();
    private const float Ease = 12f;           // per second, towards the latest value
    private const double Forget = 10;         // no news for this long: they stopped (or left); let it heal

    private static void Apply()
    {
        int added = 0;
        foreach (var (key, recs) in Incoming)
        {
            CarrotManagerBurst m = ManagerOf(key);
            if (m == null) continue;
            foreach (var r in recs)
            {
                var k = (key, r.Id);
                if (!Showing.TryGetValue(k, out var s))
                {
                    if (r.Left >= 0.999f) continue; // healed and we never showed it
                    if (r.ChunkX == short.MinValue) continue;
                    var coord = new Vector2Int(r.ChunkX, r.ChunkY);
                    if (!m._chunks.TryGetValue(coord, out Chunk chunk) || chunk == null) continue;
                    int idx = HarvestSync.IndexOfId(chunk, r.Id);
                    if (idx < 0) continue;
                    HarvestSync.Healths(chunk, out float* h, out float* max, out int n);
                    if (idx >= n || max[idx] <= 0) continue;
                    float current = h[idx] / max[idx];
                    if (Math.Max(r.Left, Floor) >= current) continue; // we're further along ourselves
                    Showing[k] = s = new Shown { Chunk = coord, Now = current };
                    added++;
                }
                else if (r.ChunkX != short.MinValue) s.Chunk = new Vector2Int(r.ChunkX, r.ChunkY);
                s.Target = r.Left >= 0.999f ? 1f : Math.Max(r.Left, Floor);
                s.Heard = Peer.Now;
            }
        }
        Incoming.Clear();
        if (added > 0 && _logBudget-- > 0) Plugin.Logger.LogInfo($"Pull progress: showing {added} carrot(s) another player is pulling.");
    }

    private static CarrotManagerBurst ManagerOf(int key)
    {
        foreach (var (k, mm) in HarvestSync.AllManagers)
            if (k == key) return mm != null && !mm.WasCollected ? mm : null;
        return null;
    }

    private static readonly List<(int, int)> Done = new();
    private static double _nextRedraw;

    /// <summary>Every frame: move each shown carrot a little towards where the other player has it.</summary>
    private static void Animate()
    {
        if (Showing.Count == 0) return;
        float t = Math.Min(1f, Time.deltaTime * Ease);
        bool redraw = Peer.Now >= _nextRedraw; // redrawing a chunk costs; 30 times a second looks smooth
        if (redraw) _nextRedraw = Peer.Now + 1.0 / 30;
        Done.Clear();
        foreach (var (k, s) in Showing)
        {
            var m = ManagerOf(k.Key);
            if (m == null || !m._chunks.TryGetValue(s.Chunk, out Chunk chunk) || chunk == null) { Done.Add(k); continue; }
            int idx = HarvestSync.IndexOfId(chunk, k.Id);
            if (idx < 0) { Done.Add(k); continue; } // pulled out (harvest sync took it away) or gone
            HarvestSync.Healths(chunk, out float* h, out float* max, out int n);
            if (idx >= n || max[idx] <= 0) { Done.Add(k); continue; }
            float mx = max[idx], current = h[idx] / mx;
            if (current < s.Now - Ours) { Done.Add(k); continue; } // we're pulling it ourselves now: ours counts
            if (Peer.Now - s.Heard > Forget) s.Target = 1f;
            float next = s.Now + (s.Target - s.Now) * t;
            if (Math.Abs(s.Target - next) < 0.002f) next = s.Target;
            s.Now = next;
            if (next >= 0.999f) { h[idx] = mx; Done.Add(k); }
            else h[idx] = next * mx;
            Applied[k] = next;
            if ((redraw || next >= 0.999f) && (Math.Abs(s.Drawn - next) > 1e-5f || Math.Abs(current - next) > 1e-4f)) // ours moved, or the game healed it
            {
                s.Drawn = next;
                chunk.UpdateMatrix(idx);
                HarvestSync.MarkDirty(m, chunk);
            }
        }
        foreach (var k in Done) { Showing.Remove(k); Applied.Remove(k); }
    }
}
