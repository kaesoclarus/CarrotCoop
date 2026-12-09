using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using QuadrillionCarrots;
using UnityEngine;
using Chunk = QuadrillionCarrots.CarrotManagerBurst.Chunk;
using DynamicCarrot = QuadrillionCarrots.CarrotManagerBurst.DynamicCarrot;

namespace CarrotCoop;

/// <summary>
/// Loose carrots, shared: what one player digs up lies on the ground in every game, and whoever collects a carrot
/// takes it for everyone (one player digs with the pitchfork, another vacuums up behind them).
///
/// A dug-up carrot keeps the permanent ID of the planted carrot it came from, and the game saves and restores loose
/// carrots by that ID (DugUpCarrotSave). So:
///   - Each game looks at its loose carrots four times a second. One that has landed and was dug here while connected
///     (the host: any of its own) is sent with where it lies. One that ended up somewhere else is sent again.
///   - The other games lay it down through the game's own restore path (RestoreLooseCarrot), as if loaded from a save.
///   - A shared carrot that's gone from a game (collected, sold, picked up by a robot) is reported as taken. Taking is
///     instant everywhere, so the host decides: the first report keeps it, a second player who also grabbed it is
///     refunded (one carrot back out of their inventory).
///   - A joiner gets the host's loose carrots when they arrive.
/// Carrots a game had lying around before connecting (a joiner's own world) and carrots without an ID (knocked out of
/// someone's inventory) stay that player's own, as before.
///
/// The work runs right after the carrot manager's own update, so nothing changes under the game mid-simulation.
/// </summary>
internal static partial class LooseCarrots
{
    private const double PollEvery = 0.25;
    private const float MovedSqr = 0.25f; // a carrot more than half a metre from where we last said is sent again
    private const int GoneAfter = 1;    // polls a shared carrot has to be missing before it counts as taken (we look
                                        // right after the game's carrot update, so nothing is half-moved then)
    private const int MaxQueued = 20000;

    private sealed class Entry
    {
        public LooseRec Rec;
        public Vector3 Pos;
        public Vector2Int Chunk;
        public int Missing;
        public bool FromHere; // first laid down by this game (not placed from another player's)
    }

    /// <summary>One carrot manager's share (the game has several; IDs are per manager).</summary>
    private sealed class Share
    {
        public int Key;
        public readonly Dictionary<int, Entry> Shared = new();
        public readonly HashSet<int> DugHere = new();
        public readonly List<LooseRec> Incoming = new();
        public readonly HashSet<int> IncomingGone = new();
        public readonly Dictionary<int, DynamicCarrot> Moving = new(); // shared carrots that are dynamic here, watched every frame
        public readonly HashSet<int> Streamed = new();    // in flight here, being shown to the others
        public readonly HashSet<int> ForceLanded = new(); // streamed and now resting: say where, even if it's close
        public readonly List<int> Hide = new();           // others are moving these: take our resting copy away
        public readonly Dictionary<int, double> Withdraw = new(); // picked here after another player had it: goes back
        public double NextPoll, NextFlight;
    }

    private static readonly Dictionary<int, Share> ByKey = new();
    private static readonly LooseClaims Claims = new();
    private static readonly List<Link> SnapshotFor = new();
    private static bool _stopped, _asked, _wasConnected;
    private static int _refund;
    private static IntPtr _world;
    private static int _logBudget = 60, _errors;
    private static int _sent, _placed, _taken, _removed, _refunded, _conflicts;
    private static double _nextSummary;

    private static ReliableChannel Channel => Plugin.Reliable;
    private static bool IsHost => Plugin.Net.Mode == NetMode.Host;
    private static bool Connected => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Plugin.Net.Links.Count > 0;

    private static Share Get(int key)
    {
        if (!ByKey.TryGetValue(key, out var s)) ByKey[key] = s = new Share { Key = key };
        return s;
    }

    private static void Log(string s)
    {
        if (_logBudget-- > 0) Plugin.Logger.LogInfo(s);
    }

    public static void Stop() => _stopped = true;

    public static string StatusLine() =>
        $"Loose carrots: {_sent} sent, {_placed} laid down from others, {_taken} taken here, {_removed} taken by others, {_refunded} refunded" +
        (_conflicts > 0 ? $", {_conflicts} taken by two players at once (host decided)" : "") + RobotStatus();

    public static void Register(ReliableChannel ch)
    {
        ch.On(MsgType.LooseLanded, p => Guard(OnLanded, p));
        ch.On(MsgType.LooseGone, p => Guard(OnGone, p));
        ch.On(MsgType.LooseTakenBy, p => Guard(OnTakenBy, p));
        ch.On(MsgType.LooseTakenByRobot, p => Guard(OnTakenByRobot, p));
        ch.On(MsgType.LooseRefund, p => Guard(OnRefund, p));
        ch.On(MsgType.LooseSync, p => Guard(_ => { if (IsHost && Channel.From != null && !SnapshotFor.Contains(Channel.From)) SnapshotFor.Add(Channel.From); }, p));
    }

    private static void Guard(Action<byte[]> f, byte[] p)
    {
        if (_stopped) return;
        try { f(p); }
        catch (Exception e) { Fail("message", e); }
    }

    private static void Fail(string where, Exception e)
    {
        _errors++;
        if (_errors <= 3) Plugin.Logger.LogError($"Loose carrots ({where}): {e}");
        if (_errors >= 20)
        {
            _stopped = true;
            Plugin.Logger.LogError("Loose carrot sharing stopped after repeated errors; loose carrots are each player's own again.");
            Hud.Show("CarrotCoop: loose carrot sharing stopped after an error (see log).", warn: true, seconds: 15);
        }
    }

    // Every shared carrot taken while playing together, per manager. A world that reloads goes back to its last save,
    // which can bring taken carrots back; they're taken out again from this.
    private static readonly Dictionary<int, HashSet<int>> Ledger = new();

    private static void NoteTaken(int key, IEnumerable<int> ids)
    {
        if (!Ledger.TryGetValue(key, out var set)) Ledger[key] = set = new HashSet<int>();
        set.UnionWith(ids);
    }

    private static void Reset()
    {
        ByKey.Clear();
        Claims.Clear();
        SnapshotFor.Clear();
        _asked = false;
        _refund = 0;
    }

    /// <summary>A new world, or the same one reloaded. While playing together, what was taken stays taken.</summary>
    private static void WorldChanged()
    {
        bool together = Connected && Plugin.Net.Mode != NetMode.Echo;
        ByKey.Clear();
        SnapshotFor.Clear();
        _asked = false;
        if (!together) { Reset(); Ledger.Clear(); return; }
        int n = 0;
        foreach (var (key, ids) in Ledger) { Get(key).IncomingGone.UnionWith(ids); n += ids.Count; }
        if (n > 0) Plugin.Logger.LogInfo($"Loose carrots: world reloaded while playing together; {n} taken this session stay taken.");
    }

    // ---- Per frame (player update) -------------------------------------------------------------------

    public static void Tick()
    {
        if (_stopped) return;
        var world = Game.World;
        var ptr = world != null ? world.Pointer : IntPtr.Zero;
        if (ptr != _world) { _world = ptr; WorldChanged(); }

        bool connected = Connected && Plugin.Net.Mode != NetMode.Echo;
        TickFlights(connected);
        if (!connected)
        {
            if (_wasConnected) Reset(); // alone again: nothing to keep in step; start afresh with the next player
            _wasConnected = false;
            return;
        }
        _wasConnected = true;
        if (world == null || Peer.Now < Economy.ReadyAt) return;

        if (!IsHost && !_asked)
        {
            _asked = true;
            Channel.Send(MsgType.LooseSync, Array.Empty<byte>());
        }
        if (IsHost && SnapshotFor.Count > 0) ServeSnapshots();

        if (_refund > 0)
        {
            Refunds.Owe(_refund); // out of the inventory now, or the next carrots picked up
            _refunded += _refund;
            _refund = 0;
        }

        if (Peer.Now >= _nextSummary)
        {
            _nextSummary = Peer.Now + 60;
            if (_sent + _placed + _taken + _removed > 0) Plugin.Logger.LogInfo(StatusLine());
        }
    }

    /// <summary>The game recorded a carrot as collected here (newly dug or picked): it may land loose.</summary>
    internal static void OnDug(int key, int id)
    {
        if (_stopped || !Connected) return;
        var s = Get(key);
        if (s.DugHere.Count >= MaxQueued) s.DugHere.Clear();
        s.DugHere.Add(id);
    }

    // ---- After a carrot manager's update ---------------------------------------------------------------

    internal static void AfterManagerUpdate(CarrotManagerBurst m, int key)
    {
        if (_stopped || !_wasConnected || Peer.Now < Economy.ReadyAt) return;
        try
        {
            var s = Get(key);
            if (s.IncomingGone.Count > 0) ApplyGone(m, s);
            if (s.Incoming.Count > 0) ApplyLanded(m, s);
            if (Peer.Now >= s.NextPoll)
            {
                s.NextPoll = Peer.Now + PollEvery;
                Poll(m, key, s);
            }
            else if (s.Moving.Count > 0) WatchMoving(key, s);
            if (s.Hide.Count > 0) HideMoved(m, s);
            if (s.Withdraw.Count > 0) ApplyWithdraw(m, s);
            if (Peer.Now >= s.NextFlight)
            {
                s.NextFlight = Peer.Now + FlightEvery;
                SendFlights(m, key, s);
            }
        }
        catch (Exception e) { Fail("update", e); }
    }

    private static LooseRec RecOf(DynamicCarrot c)
    {
        var p = c.Position;
        var q = c.Rotation;
        return new LooseRec
        {
            Id = c.PersistentId, Field = (short)c.FieldId, X = p.x, Y = p.y, Z = p.z,
            Qx = q.x, Qy = q.y, Qz = q.z, Qw = q.w, Scale = c.Scale.x,
        };
    }

    private static Vector3 PosOf(in LooseRec r) => new(r.X, r.Y, r.Z);

    private static Entry Remember(CarrotManagerBurst m, Share s, in LooseRec r)
    {
        if (!s.Shared.TryGetValue(r.Id, out var e)) s.Shared[r.Id] = e = new Entry();
        e.Rec = r;
        e.Pos = PosOf(r);
        e.Chunk = m.WorldToChunk(e.Pos);
        e.Missing = 0;
        return e;
    }

    // Per-poll caches.
    private static readonly HashSet<int> Present = new();
    private static readonly Dictionary<Vector2Int, HashSet<int>> ChunkIds = new();
    private static readonly List<LooseRec> Out = new();
    private static readonly List<int> Gone = new();

    private static HashSet<int> IdsInChunk(CarrotManagerBurst m, Vector2Int coord)
    {
        if (ChunkIds.TryGetValue(coord, out var ids)) return ids;
        ids = null;
        if (m._chunks.TryGetValue(coord, out Chunk chunk) && chunk != null)
        {
            ids = new HashSet<int>();
            HarvestSync.IdsIn(chunk, ids);
        }
        ChunkIds[coord] = ids; // null: not loaded here, so nothing can have happened to what lies there
        return ids;
    }

    private static void Poll(CarrotManagerBurst m, int key, Share s)
    {
        Present.Clear();
        ChunkIds.Clear();
        Out.Clear();
        Gone.Clear();
        s.Moving.Clear();
        bool host = IsHost;

        // Landed (or moved) carrots to tell the others about.
        var dyn = m._interactableCarrots;
        int n = dyn != null ? dyn.Count : 0;
        for (int i = 0; i < n; i++)
        {
            var c = dyn[i];
            if (c == null) continue;
            int id = c.PersistentId;
            if (id < 0) continue;
            Present.Add(id);
            if (c.IsCollected)
            {
                // Collected here (its pickup animation is still playing): say so now, not once it's finished, so the
                // others' copies go sooner and nobody else grabs it meanwhile.
                if (s.Shared.ContainsKey(id) && !s.Withdraw.ContainsKey(id))
                {
                    s.Moving[id] = c; // so it's reported where it was caught (a vacuum pulls it far from where it lay)
                    Gone.Add(id);
                }
                continue;
            }
            if (s.Withdraw.ContainsKey(id)) continue;
            if (s.Shared.ContainsKey(id)) s.Moving[id] = c;
            if (!c.Settled) continue;
            if (s.Shared.TryGetValue(id, out var e))
            {
                if (s.ForceLanded.Remove(id) || (c.Position - e.Pos).sqrMagnitude > MovedSqr) Out.Add(Remember(m, s, RecOf(c)).Rec);
            }
            else if (host || s.DugHere.Remove(id))
            {
                var mine = Remember(m, s, RecOf(c));
                mine.FromHere = true;
                Out.Add(mine.Rec);
            }
        }

        // Shared carrots that are gone from this game: someone here took them.
        foreach (var (id, e) in s.Shared)
        {
            if (Present.Contains(id)) { e.Missing = 0; continue; }
            var ids = IdsInChunk(m, e.Chunk);
            if (ids == null || ids.Contains(id)) { e.Missing = 0; continue; } // not loaded here, or tucked into its chunk
            if (m._savedDugUpCarrots.ContainsKey(id)) { e.Missing = 0; continue; } // waiting for its chunk to load
            if (++e.Missing < GoneAfter) continue;
            if (HarvestSync.FindCarrot(m, id, null, out _, out _)) { e.Missing = 0; continue; } // in some other chunk
            Gone.Add(id);
        }

        if (Out.Count > 0)
        {
            foreach (var p in LooseWire.EncodeLanded(key, Out)) Channel.Send(MsgType.LooseLanded, p);
            _sent += Out.Count;
            Log($"Loose carrots: {Out.Count} landed here, sent.");
        }
        if (Gone.Count > 0) ReportTaken(key, s, Gone);
    }

    /// <summary>Every frame between polls: has one of the shared carrots moving here just been collected?</summary>
    private static void WatchMoving(int key, Share s)
    {
        Gone.Clear();
        List<int> drop = null;
        foreach (var (id, c) in s.Moving)
        {
            if (c == null || c.PersistentId != id) (drop ??= new List<int>()).Add(id); // reused for another carrot
            else if (c.IsCollected && s.Shared.ContainsKey(id)) Gone.Add(id);
        }
        if (drop != null) foreach (var id in drop) s.Moving.Remove(id);
        if (Gone.Count > 0) ReportTaken(key, s, Gone);
    }

    private static void ReportTaken(int key, Share s, List<int> gone)
    {
        var where = new List<Vector3>(gone.Count);
        foreach (var id in gone)
        {
            Vector3 at = default;
            if (s.Moving.TryGetValue(id, out var mc) && mc != null && mc.PersistentId == id) at = mc.Position;
            else if (s.Shared.TryGetValue(id, out var se)) at = se.Pos;
            where.Add(at);
        }
        foreach (var id in gone) { s.Shared.Remove(id); s.Moving.Remove(id); }
        NoteTaken(key, gone);
        _taken += gone.Count;
        if (IsHost)
        {
            var kept = new List<int>(gone.Count);
            uint me = Plugin.Net.LocalSession;
            foreach (var id in gone)
            {
                if (Claims.Claim(key, id, me)) kept.Add(id);
                else { _refund++; _conflicts++; } // a joiner's report got here first
            }
            foreach (var p in LooseWire.EncodeIds(key, kept)) Channel.Send(MsgType.LooseGone, p);
            var keptWhere = new List<Vector3>(kept.Count);
            for (int i = 0, j = 0; i < gone.Count && j < kept.Count; i++) if (gone[i] == kept[j]) { keptWhere.Add(where[i]); j++; }
            SendTakenBy(key, kept, keptWhere);
            SendTakenByRobot(key, kept, keptWhere);
        }
        else
        {
            foreach (var p in LooseWire.EncodeIds(key, gone)) Channel.Send(MsgType.LooseGone, p);
            SendTakenBy(key, gone, where);
        }
        Log($"Loose carrots: {gone.Count} taken here.");
        gone.Clear();
    }

    // ---- Applying what others did ----------------------------------------------------------------------

    private static void ApplyGone(CarrotManagerBurst m, Share s)
    {
        int done = 0;
        foreach (var id in s.IncomingGone)
        {
            NoteGone(m, s, id); // first: it finds a resting carrot (tucked into its chunk) through its shared entry
            s.Shared.Remove(id);
            s.Moving.Remove(id);
            for (int i = s.Incoming.Count - 1; i >= 0; i--) if (s.Incoming[i].Id == id) s.Incoming.RemoveAt(i);
            EndProxy(s.Key, id);
            if (RemoveFromWorld(m, id, null)) done++;
        }
        _removed += s.IncomingGone.Count;
        Log($"Loose carrots: {s.IncomingGone.Count} taken by another player ({done} were lying here).");
        s.IncomingGone.Clear();
    }

    private static void ApplyLanded(CarrotManagerBurst m, Share s)
    {
        var dyn = m._interactableCarrots;
        var here = new Dictionary<int, DynamicCarrot>();
        int n = dyn != null ? dyn.Count : 0;
        for (int i = 0; i < n; i++)
        {
            var c = dyn[i];
            if (c != null && c.PersistentId >= 0) here[c.PersistentId] = c;
        }

        int placed = 0, moved = 0, stale = 0;
        Ledger.TryGetValue(s.Key, out var taken);
        foreach (var r in s.Incoming)
        {
            // Already taken (here or by someone else) since that was sent: it would come back as a second carrot.
            if (taken != null && taken.Contains(r.Id)) { stale++; continue; }
            var pos = PosOf(r);
            Vector3? lies = null;
            if (here.TryGetValue(r.Id, out var c)) lies = c.Position;
            else
            {
                var coord = m.WorldToChunk(pos);
                if (m._chunks.TryGetValue(coord, out Chunk chunk) && chunk != null)
                {
                    int idx = HarvestSync.IndexOfId(chunk, r.Id);
                    if (idx >= 0 && m._collectedCarrots.Contains(r.Id)) lies = HarvestSync.PositionAt(chunk, idx);
                }
            }

            if (lies.HasValue)
            {
                if ((lies.Value - pos).sqrMagnitude <= MovedSqr)
                {
                    // Already here. It's the other player's carrot too now: if ours goes back (we picked it second),
                    // this copy stays.
                    Remember(m, s, r).FromHere = false;
                    EndProxy(s.Key, r.Id);
                    continue;
                }
                RemoveFromWorld(m, r.Id, lies.Value);
                moved++;
            }
            else placed++;
            Place(m, r);
            EndProxy(s.Key, r.Id);
            var e = Remember(m, s, r);
            e.FromHere = false;
            here.Remove(r.Id);
            e.Missing = 0;
        }
        _placed += placed;
        if (stale > 0) Log($"Loose carrots: ignored {stale} already taken.");
        if (placed + moved > 0) Log($"Loose carrots: laid down {placed} from another player" + (moved > 0 ? $", moved {moved}." : "."));
        s.Incoming.Clear();
    }

    /// <summary>
    /// Lay a loose carrot down the way the game does when loading a save: as a resting carrot in its chunk, exactly where
    /// it lies in the other game. Touching it (vacuum, rake, explosion) turns it into a moving carrot as usual.
    /// </summary>
    private static void Place(CarrotManagerBurst m, in LooseRec r)
    {
        HarvestSync.EnsureCollected(m, r.Id); // the planted carrot it came from is gone here too
        var pos = PosOf(r);
        var save = new DugUpCarrotSave
        {
            PersistentId = r.Id,
            FieldId = r.Field,
            Position = new SerializableVector3 { X = r.X, Y = r.Y, Z = r.Z },
            Rotation = new SerializableQuaternion { X = r.Qx, Y = r.Qy, Z = r.Qz, W = r.Qw },
            Scale = r.Scale > 0 ? r.Scale : 1f,
            IsInstanced = true, // resting exactly where it lies in the other game (no physics settling it elsewhere)
        };
        m._savedDugUpCarrots[r.Id] = save;
        // The game's own load path (since the 2026-12-04 patch): straight into the loose-carrot chunk there.
        m.RestoreLooseCarrot(save, r.Id);
        var chunk = m.GetOrCreateLooseCarrotChunk(pos);
        if (chunk != null)
        {
            chunk.RenderCacheDirty = true;
            chunk.SaveDirty = true;
            HarvestSync.MarkDirty(m, chunk);
        }
    }

    /// <summary>Take a loose carrot out of this game quietly (another player has it).</summary>
    /// <summary>The replant lever planted this carrot again: any loose copy of it goes, and it's no longer "taken".</summary>
    internal static void Replanted(CarrotManagerBurst m, int key, int id)
    {
        if (ByKey.TryGetValue(key, out var s)) { s.Shared.Remove(id); s.Moving.Remove(id); s.Streamed.Remove(id); s.Withdraw.Remove(id); }
        if (Ledger.TryGetValue(key, out var taken)) taken.Remove(id);
        Claims.Release(key, id);
        EndProxy(key, id);
        RemoveFromWorld(m, id, null);
    }

    /// <summary>Loose carrots lying in this game (for the lever's message on a joiner's side).</summary>
    internal static int CountLying()
    {
        int n = 0;
        foreach (var s in ByKey.Values) n += s.Shared.Count;
        return n;
    }

    /// <summary>
    /// We picked a planted carrot another player already had (the host decided): in a moment, once it has reached our
    /// inventory or the ground, it goes back. Meanwhile it isn't shared.
    /// </summary>
    internal static void NotOurs(int key, int id)
    {
        var s = Get(key);
        s.DugHere.Remove(id);
        s.Withdraw[id] = Peer.Now + WithdrawAfter;
    }

    private const double WithdrawAfter = 1.0;

    private static void ApplyWithdraw(CarrotManagerBurst m, Share s)
    {
        List<int> due = null;
        foreach (var (id, at) in s.Withdraw) if (Peer.Now >= at) (due ??= new List<int>()).Add(id);
        if (due == null) return;
        foreach (var id in due)
        {
            s.Withdraw.Remove(id);
            if (s.Shared.TryGetValue(id, out var e) && !e.FromHere) continue; // the other player's copy replaced ours
            s.Shared.Remove(id);
            s.Moving.Remove(id);
            s.ForceLanded.Remove(id);
            bool lying = RemoveFromWorld(m, id, e?.Pos);
            if (!lying) _refund++; // it went into the inventory: one carrot back out
            Log($"Loose carrots: gave back carrot {id} another player picked first ({(lying ? "from the ground" : "from the inventory")}).");
        }
    }

    private static bool RemoveFromWorld(CarrotManagerBurst m, int id, Vector3? near)
    {
        bool found = false;
        var dyn = m._interactableCarrots;
        for (int i = (dyn != null ? dyn.Count : 0) - 1; i >= 0; i--)
        {
            var c = dyn[i];
            if (c == null || c.PersistentId != id) continue;
            m.RemoveDynamicCarrot(c);
            found = true;
            break;
        }
        if (!found)
        {
            Chunk chunk = null;
            int idx = -1;
            if (near.HasValue && m._chunks.TryGetValue(m.WorldToChunk(near.Value), out chunk) && chunk != null)
                idx = HarvestSync.IndexOfId(chunk, id);
            if (idx < 0 && m._collectedCarrots.Contains(id)) HarvestSync.FindCarrot(m, id, null, out chunk, out idx);
            if (chunk != null && idx >= 0)
            {
                HarvestSync.RemoveFromChunk(m, chunk, idx);
                found = true;
            }
        }
        m.ForgetDugUpCarrot(id); // and never restore it from what was saved
        return found;
    }

    // ---- Messages --------------------------------------------------------------------------------------

    private static void OnLanded(byte[] p)
    {
        if (!_wasConnected || !LooseWire.TryDecodeLanded(p, out int key, out var recs)) return;
        if (IsHost)
        {
            var from = Channel.From;
            // Already taken: too late to lay down. Or picked by that player after someone else had it: not real.
            recs.RemoveAll(r => Claims.IsTaken(key, r.Id) || (from != null && HarvestSync.LostPick(key, r.Id, from.RemoteSession)));
            if (recs.Count == 0) return;
            foreach (var packet in LooseWire.EncodeLanded(key, recs)) Channel.Broadcast(MsgType.LooseLanded, packet, except: from);
        }
        var s = Get(key);
        if (s.Incoming.Count + recs.Count > MaxQueued) s.Incoming.Clear();
        s.Incoming.AddRange(recs);
    }

    private static void OnGone(byte[] p)
    {
        if (!_wasConnected || !LooseWire.TryDecodeIds(p, out int key, out var ids)) return;
        var s = Get(key);
        if (IsHost)
        {
            var from = Channel.From;
            if (from == null) return;
            var kept = new List<int>(ids.Count);
            int refused = 0;
            foreach (var id in ids)
            {
                if (Claims.Claim(key, id, from.RemoteSession)) kept.Add(id);
                else refused++;
            }
            if (refused > 0)
            {
                _conflicts += refused;
                Channel.SendTo(from, MsgType.LooseRefund, BitConverter.GetBytes(refused));
                Log($"Loose carrots: {refused} taken by two players at once; the later one gives theirs back.");
            }
            foreach (var packet in LooseWire.EncodeIds(key, kept)) Channel.Broadcast(MsgType.LooseGone, packet, except: from);
            ids = kept;
        }
        foreach (var id in ids) s.IncomingGone.Add(id);
        NoteTaken(key, ids);
    }

    private static void OnRefund(byte[] p)
    {
        if (p == null || p.Length < 4) return;
        int n = BitConverter.ToInt32(p, 0);
        if (n > 0 && n < 100000) _refund += n;
    }

    /// <summary>Host: everything lying loose in this world, for a player who just arrived.</summary>
    private static void ServeSnapshots()
    {
        var links = new List<Link>(SnapshotFor);
        SnapshotFor.Clear();
        links.RemoveAll(l => !Plugin.Net.Links.Contains(l));
        if (links.Count == 0) return;
        int total = 0;
        foreach (var (key, m) in HarvestSync.AllManagers)
        {
            if (m == null || m.WasCollected) continue;
            var s = Get(key);
            AdoptAll(m, s);
            var recs = new List<LooseRec>(s.Shared.Count);
            foreach (var e in s.Shared.Values) recs.Add(e.Rec);
            if (recs.Count == 0) continue;
            foreach (var packet in LooseWire.EncodeLanded(key, recs))
                foreach (var l in links) Channel.SendTo(l, MsgType.LooseLanded, packet);
            total += recs.Count;
        }
        Log($"Loose carrots: sent {total} lying in the world to {links.Count} arriving player(s).");
    }

    /// <summary>Host: start sharing every loose carrot in its world (flying, waiting to load, or tucked into chunks).</summary>
    private static void AdoptAll(CarrotManagerBurst m, Share s)
    {
        var dyn = m._interactableCarrots;
        int n = dyn != null ? dyn.Count : 0;
        for (int i = 0; i < n; i++)
        {
            var c = dyn[i];
            if (c != null && c.PersistentId >= 0 && !c.IsCollected && !s.Shared.ContainsKey(c.PersistentId)) Remember(m, s, RecOf(c));
        }

        foreach (var save in m._savedDugUpCarrots.Values)
        {
            if (save == null || save.PersistentId < 0 || s.Shared.ContainsKey(save.PersistentId)) continue;
            var p = save.Position;
            var q = save.Rotation;
            Remember(m, s, new LooseRec
            {
                Id = save.PersistentId, Field = (short)save.FieldId, X = p.X, Y = p.Y, Z = p.Z,
                Qx = q.X, Qy = q.Y, Qz = q.Z, Qw = q.W, Scale = save.Scale,
            });
        }

        // Loose carrots tucked into loaded chunks: those whose ID is already collected (planted ones aren't).
        var chunks = m._chunkList;
        var ids = new HashSet<int>();
        for (int ci = 0; ci < chunks.Count; ci++)
        {
            var chunk = chunks[ci];
            if (chunk == null || chunk.LooseCount <= 0) continue;
            int count = HarvestSync.CountIn(chunk);
            for (int i = 0; i < count; i++)
            {
                int id = HarvestSync.PersistentIdAt(chunk, i);
                if (id < 0 || s.Shared.ContainsKey(id) || !m._collectedCarrots.Contains(id)) continue;
                Remember(m, s, HarvestSync.EntryAt(chunk, i));
            }
        }
    }
}
