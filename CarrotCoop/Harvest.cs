using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using UnityEngine;
using Chunk = QuadrillionCarrots.CarrotManagerBurst.Chunk;

namespace CarrotCoop;

/// <summary>
/// Harvest sync, v1: planted carrots only.
/// Every planted carrot has a permanent ID. When the game records one as collected locally (CarrotBitSet.Add on a
/// manager's collected set), we send its ID to the other player; when we receive one, we find that carrot in our world and remove it
/// through the same game method. Loose/dug-up carrots, damage and money are not synced yet.
/// </summary>
internal static unsafe class HarvestSync
{
    private const float EchoMatchRadius = 1.2f;

    private static readonly Dictionary<int, CarrotManagerBurst> Managers = new();

    private static readonly List<HarvestMsg> Waiting = new(); // received before the manager existed

    private static bool _applying;
    private static int _logBudget = 40;

    // Raw field offsets inside the IL2CPP Chunk object (read from the game's metadata at runtime).
    private static int _offPersistentId = -1, _offQueryPositions = -1, _offFieldId = -1, _offRotation = -1, _offScale = -1,
                       _offHealth = -1, _offMaxHealth = -1, _offMatrices = -1;

    private static int FieldOffset(Type t, string field)
    {
        var f = t.GetField("NativeFieldInfoPtr_" + field, BindingFlags.NonPublic | BindingFlags.Static);
        return (int)IL2CPP.il2cpp_field_get_offset((IntPtr)f.GetValue(null));
    }

    internal static void EnsureOffsets()
    {
        if (_offPersistentId >= 0) return;
        _offPersistentId = FieldOffset(typeof(Chunk), "PersistentId");
        _offQueryPositions = FieldOffset(typeof(Chunk), "QueryPositions");
        _offFieldId = FieldOffset(typeof(Chunk), "FieldId");
        _offRotation = FieldOffset(typeof(Chunk), "Rotation");
        _offScale = FieldOffset(typeof(Chunk), "Scale");
        _offHealth = FieldOffset(typeof(Chunk), "Health");
        _offMaxHealth = FieldOffset(typeof(Chunk), "MaxHealth");
        _offMatrices = FieldOffset(typeof(Chunk), "Matrices");
        Plugin.Logger.LogInfo($"Chunk offsets: PersistentId=0x{_offPersistentId:X} QueryPositions=0x{_offQueryPositions:X}");
    }

    // A NativeList<T> field is a pointer to an UnsafeList { T* Ptr; int Length; ... }.
    private static (IntPtr Ptr, int Length) NativeList(Chunk chunk, int offset)
    {
        var list = *(IntPtr*)(chunk.Pointer + offset);
        if (list == IntPtr.Zero) return (IntPtr.Zero, 0);
        return (*(IntPtr*)list, *(int*)(list + 8));
    }

    internal static int PersistentIdAt(Chunk chunk, int index)
    {
        var (p, n) = NativeList(chunk, _offPersistentId);
        return p != IntPtr.Zero && index >= 0 && index < n ? ((int*)p)[index] : -1;
    }

    /// <summary>The carrot's pose as the game draws it (raised as far as it has been pulled).</summary>
    internal static bool MatrixAt(Chunk chunk, int index, out Matrix4x4 m)
    {
        m = default;
        var (p, n) = NativeList(chunk, _offMatrices);
        if (p == IntPtr.Zero || index < 0 || index >= n) return false;
        m = ((Matrix4x4*)p)[index];
        return true;
    }

    internal static int FieldIdAt(Chunk chunk, int index)
    {
        var (p, n) = NativeList(chunk, _offFieldId);
        return p != IntPtr.Zero && index >= 0 && index < n ? ((int*)p)[index] : 0;
    }

    internal static Vector3 PositionAt(Chunk chunk, int index)
    {
        var (p, n) = NativeList(chunk, _offQueryPositions);
        if (p == IntPtr.Zero || index < 0 || index >= n) return default;
        var f = (float*)p + index * 3;
        return new Vector3(f[0], f[1], f[2]);
    }

    /// <summary>A carrot stored in a chunk, as a loose carrot record (field, pose, size).</summary>
    internal static LooseRec EntryAt(Chunk chunk, int index)
    {
        EnsureOffsets();
        var pos = PositionAt(chunk, index);
        var r = new LooseRec { Id = PersistentIdAt(chunk, index), X = pos.x, Y = pos.y, Z = pos.z, Qw = 1, Scale = 1 };
        var (fp, fn) = NativeList(chunk, _offFieldId);
        if (fp != IntPtr.Zero && index < fn) r.Field = (short)((int*)fp)[index];
        var (rp, rn) = NativeList(chunk, _offRotation);
        if (rp != IntPtr.Zero && index < rn)
        {
            var q = (float*)rp + index * 4;
            r.Qx = q[0]; r.Qy = q[1]; r.Qz = q[2]; r.Qw = q[3];
        }
        var (sp, sn) = NativeList(chunk, _offScale);
        if (sp != IntPtr.Zero && index < sn) r.Scale = ((float*)sp)[index];
        return r;
    }

    /// <summary>A chunk's carrot health arrays (how far each carrot has been pulled), raw; n = 0 if unavailable.</summary>
    internal static void Healths(Chunk chunk, out float* health, out float* max, out int n)
    {
        EnsureOffsets();
        var (h, hn) = NativeList(chunk, _offHealth);
        var (m, mn) = NativeList(chunk, _offMaxHealth);
        health = (float*)h; max = (float*)m;
        n = h == IntPtr.Zero || m == IntPtr.Zero ? 0 : Math.Min(hn, mn);
    }

    internal static void MarkDirty(CarrotManagerBurst m, Chunk chunk)
    {
        chunk.RenderCacheDirty = true;
        chunk.SaveDirty = true;
        DirtyChunks.Add((m, chunk));
    }

    internal static int CountIn(Chunk chunk)
    {
        EnsureOffsets();
        return NativeList(chunk, _offPersistentId).Length;
    }

    internal static IEnumerable<KeyValuePair<int, CarrotManagerBurst>> AllManagers => Managers;

    /// <summary>The IDs of every carrot stored in a chunk (planted, and loose ones tucked away there).</summary>
    internal static void IdsIn(Chunk chunk, HashSet<int> into)
    {
        EnsureOffsets();
        var (p, n) = NativeList(chunk, _offPersistentId);
        for (int i = 0; i < n; i++) into.Add(((int*)p)[i]);
    }

    /// <summary>
    /// Make sure a carrot counts as collected here without telling anyone: take it out of the field if it's still
    /// planted, else just mark it. For a loose carrot from another game, whose dig we may not have heard of yet.
    /// </summary>
    internal static void EnsureCollected(CarrotManagerBurst m, int id)
    {
        EnsureOffsets();
        if (m._collectedCarrots.Contains(id)) return;
        if (FindCarrot(m, id, null, out var chunk, out var index)) RemoveFromChunk(m, chunk, index);
        else
        {
            _applying = true;
            try { m._collectedCarrots.Add(id); }
            finally { _applying = false; }
        }
    }

    /// <summary>Take a carrot out of a chunk quietly (marked collected, chunk redrawn).</summary>
    internal static void RemoveFromChunk(CarrotManagerBurst m, Chunk chunk, int index)
    {
        RemoveQuietly(m, chunk, index);
        chunk.RenderCacheDirty = true;
        chunk.SaveDirty = true;
        DirtyChunks.Add((m, chunk));
    }

    // Stable across processes (string.GetHashCode is randomized per run in .NET).
    internal static int KeyOf(CarrotManagerBurst m)
    {
        unchecked
        {
            int h = (int)2166136261;
            foreach (var c in m.gameObject.name) h = (h ^ c) * 16777619;
            return h;
        }
    }

    private static readonly HashSet<IntPtr> Known = new();

    // Every carrot picked while playing together (here, by others, or in the host's snapshot), per manager. A world
    // that reloads goes back to its last save, which can bring picked carrots back: they're taken out again from this.
    private static readonly Dictionary<int, HashSet<int>> Ledger = new();

    private static bool Together => Plugin.Net != null && Plugin.Net.Mode is NetMode.Host or NetMode.Join && Plugin.Net.Links.Count > 0;

    private static void Note(int key, int id)
    {
        if (!Ledger.TryGetValue(key, out var ids)) Ledger[key] = ids = new HashSet<int>();
        ids.Add(id);
    }

    /// <summary>These carrots were planted again (the replant lever): no longer picked.</summary>
    internal static void Unpicked(int key, IEnumerable<int> ids)
    {
        if (Ledger.TryGetValue(key, out var set)) set.ExceptWith(ids);
        foreach (var id in ids)
        {
            if (PickedBy.Remove((key, id), out var by)) LostPicks.RemoveWhere(l => l.Key == key && l.Id == id);
        }
    }

    // ---- Who picked it first (host) ---------------------------------------------------------------------
    // Two players can finish the same planted carrot within a moment of each other (pulling it together, or two
    // rakes or grenades over the same patch): each game gives it to its own player before hearing about the other's.
    // With more players, and joiners hearing of each other's picks only through the host, that window grows. So the
    // host keeps who picked each carrot first; a later picker is told, and gives theirs back (the loose carrot it left
    // on the ground, or one carrot out of their inventory).

    private static readonly Dictionary<(int Key, int Id), uint> PickedBy = new();
    private static readonly HashSet<(int Key, int Id, uint Session)> LostPicks = new();
    private static readonly List<(int Key, int Id, double At)> GiveBack = new(); // loose sync off: from the inventory
    private const double GiveBackAfter = 1.0; // the carrot has reached the inventory or the ground by then
    private static int _lostPicks;

    /// <returns>true if this player keeps it (the first to pick it, or the same player again).</returns>
    private static bool ClaimPick(int key, int id, uint session)
    {
        if (PickedBy.TryGetValue((key, id), out var s))
        {
            if (s == session) return true;
            LostPicks.Add((key, id, session));
            _lostPicks++;
            return false;
        }
        PickedBy[(key, id)] = session;
        return true;
    }

    /// <summary>Host: this player picked that carrot after someone else, so what it left on their ground isn't real.</summary>
    internal static bool LostPick(int key, int id, uint session) => LostPicks.Contains((key, id, session));

    /// <summary>We picked a carrot someone else already had: give it back.</summary>
    private static int _gaveBack;

    private static void Lose(int key, int id)
    {
        _gaveBack++;
        Log($"Harvest: carrot {id} was picked by another player first; giving ours back.");
        if (Plugin.LooseEnabled) LooseCarrots.NotOurs(key, id);
        else GiveBack.Add((key, id, Peer.Now + GiveBackAfter));
    }

    /// <summary>Joiner: the host says another player picked this one first.</summary>
    internal static void OnLostMessage(byte[] p)
    {
        if (Plugin.Net.Mode != NetMode.Join || p == null || p.Length < 8) return;
        Lose(BitConverter.ToInt32(p, 0), BitConverter.ToInt32(p, 4));
    }

    private static void TickGiveBack()
    {
        Refunds.Tick(Together);
        if (!Together) { PickedBy.Clear(); LostPicks.Clear(); GiveBack.Clear(); return; }
        for (int i = GiveBack.Count - 1; i >= 0; i--)
        {
            if (Peer.Now < GiveBack[i].At) continue;
            GiveBack.RemoveAt(i);
            Refunds.Owe(1); // out of the inventory now, or the next carrot picked up
        }
    }

    private static void Register(CarrotManagerBurst m)
    {
        if (Known.Contains(m.Pointer)) return;
        Known.Add(m.Pointer);
        int key = KeyOf(m);
        if (Managers.TryGetValue(key, out var old) && old.Pointer == m.Pointer) return;
        bool reloaded = old != null;
        Managers[key] = m;
        Plugin.Logger.LogInfo($"Carrot manager registered: '{m.gameObject.name}' key={key}");
        if (!reloaded) return;
        if (!Together) { Ledger.Remove(key); return; } // playing alone: the save is the truth
        if (Ledger.TryGetValue(key, out var picked) && picked.Count > 0)
        {
            if (!Bulk.TryGetValue(key, out var ids)) Bulk[key] = ids = new List<int>();
            ids.AddRange(picked);
            Plugin.Logger.LogInfo($"Harvest: world reloaded while playing together; taking out again {picked.Count} carrot(s) already picked this session.");
        }
    }

    private static void Log(string s)
    {
        if (_logBudget-- > 0) Plugin.Logger.LogInfo(s);
    }

    // Separate allowance for picks coming from other players, so our own picks can't use it all up.
    private static int _applyLogBudget = 150;
    private static void LogApply(string s)
    {
        if (_applyLogBudget-- > 0) Plugin.Logger.LogInfo(s);
    }

    // Counters for a periodic summary, so a long session's log still says what happened after the detailed lines stop.
    private static int _sent, _removed, _marked, _already, _notFound;
    private static double _nextSummary;
    private static string _lastSummary;

    public static string StatusLine() =>
        $"Carrots: {_sent} picked here; from others {_removed} removed, {_marked} marked, {_already} already gone, {_notFound} not found";

    private static void Summary()
    {
        if (Peer.Now < _nextSummary) return;
        _nextSummary = Peer.Now + 30;
        var s = $"Harvest so far: {_sent} sent; from others {_removed} removed, {_marked} marked collected (not loaded), " +
                $"{_already} already collected, {_notFound} not found" +
                (_lostPicks > 0 ? $"; {_lostPicks} picked by two players at once (host decided)" : "") +
                (_gaveBack > 0 ? $"; {_gaveBack} of ours given back" : "");
        if (s == _lastSummary) return;
        _lastSummary = s;
        Plugin.Logger.LogInfo(s);
    }

    // ---- Local side -------------------------------------------------------------------------

    // Hooking RemoveCarrotAt itself made the game's own calls to it throw inside native code, so instead we
    // watch the moment a carrot ID is recorded in a manager's "collected" set (CarrotBitSet.Add).
    private static CarrotManagerBurst _pendingManager;
    private static Chunk _pendingChunk;
    private static int _pendingIndex = -1;

    private static CarrotManagerBurst ManagerOwning(CarrotBitSet set)
    {
        foreach (var m in Managers.Values)
        {
            var s = m._collectedCarrots;
            if (s != null && s.Pointer == set.Pointer) return m;
        }
        return null;
    }

    /// <summary>Find a planted carrot by ID in the loaded chunks (raw memory scan; fast).</summary>
    internal static bool FindCarrot(CarrotManagerBurst m, int id, Vector2Int? hint, out Chunk chunk, out int index)
    {
        chunk = null; index = -1;
        if (hint.HasValue)
        {
            var c = FindChunk(m, hint.Value);
            if (c != null && (index = IndexOfId(c, id)) >= 0) { chunk = c; return true; }
        }
        var list = m._chunkList;
        for (int i = 0; i < list.Count; i++)
        {
            var c = list[i];
            if ((index = IndexOfId(c, id)) >= 0) { chunk = c; return true; }
        }
        return false;
    }

    internal static int IndexOfId(Chunk c, int id)
    {
        var (p, n) = NativeList(c, _offPersistentId);
        for (int i = 0; i < n; i++) if (((int*)p)[i] == id) return i;
        return -1;
    }

    /// <summary>Prefix of CarrotBitSet.Add: if it's a manager's collected set, note where that carrot is.</summary>
    internal static void BeforeBitAdd(CarrotBitSet set, int id)
    {
        _pendingManager = null;
        if (_applying || Plugin.Net == null) return;
        var m = ManagerOwning(set);
        if (m == null) return;
        EnsureOffsets();
        _pendingManager = m;
        FindCarrot(m, id, null, out _pendingChunk, out _pendingIndex);
    }

    /// <summary>Postfix of CarrotBitSet.Add: the carrot was newly collected here, tell the other player.</summary>
    internal static void AfterBitAdd(int id, bool added)
    {
        var m = _pendingManager;
        _pendingManager = null;
        if (m == null || !added) return;

        var chunk = _pendingChunk;
        var pos = chunk != null ? PositionAt(chunk, _pendingIndex) : default;
        var coord = chunk != null ? chunk.Coordinate : new Vector2Int(int.MinValue, int.MinValue);
        _pendingChunk = null;
        SendHarvest(m, id, coord, pos);
        if (Plugin.LooseEnabled) { try { LooseCarrots.OnDug(KeyOf(m), id); } catch { } }
    }

    private static void SendHarvest(CarrotManagerBurst manager, int id, Vector2Int coord, Vector3 pos)
    {
        if (Together && Plugin.Net.Mode == NetMode.Host && !ClaimPick(KeyOf(manager), id, Plugin.Net.LocalSession))
        {
            // A joiner's pick got here first: everyone else already has it gone; ours goes back.
            Note(KeyOf(manager), id);
            Lose(KeyOf(manager), id);
            return;
        }
        var msg = new HarvestMsg
        {
            ManagerKey = KeyOf(manager),
            ChunkX = coord.x, ChunkY = coord.y, PersistentId = id,
            Px = pos.x, Py = pos.y, Pz = pos.z,
        };
        if (Together) Note(msg.ManagerKey, id);
        // Sent once this frame's work is done: by then the game has shown whether the carrot flew into our player
        // (picked, so the others show it flying into our figure) or was knocked loose (it flies about on its own).
        Outgoing.Add(msg);
        if (Outgoing.Count > 5000) FlushOutgoing();
    }

    private static readonly List<HarvestMsg> Outgoing = new();

    private static void FlushOutgoing()
    {
        if (Outgoing.Count == 0) return;
        uint me = Plugin.Net.LocalSession;
        foreach (var h in Outgoing)
        {
            var msg = h;
            if (msg.ChunkX != int.MinValue && PullFx.PickedHere(new Vector3(msg.Px, msg.Py, msg.Pz), 0.6f)) msg.Session = me;
            uint eid = Plugin.Reliable.Send(MsgType.Harvest, msg.Encode());
            _sent++;
            Log($"Harvest sent #{eid}: carrot {msg.PersistentId} chunk ({msg.ChunkX},{msg.ChunkY}) at ({msg.Px:0.#}, {msg.Py:0.#}, {msg.Pz:0.#})");
        }
        Outgoing.Clear();
    }

    /// <summary>Reliable-channel handler for incoming harvests.</summary>
    internal static void OnHarvestMessage(byte[] payload)
    {
        if (!HarvestMsg.TryDecode(payload, out var h)) return;
        var from = Plugin.Reliable.From;
        if (Plugin.Net.Mode == NetMode.Host && from != null && Together && !ClaimPick(h.ManagerKey, h.PersistentId, from.RemoteSession))
        {
            // Someone picked it first: it's already gone everywhere. Don't pass this on; the sender gives theirs back.
            Plugin.Reliable.Veto = true;
            var lost = new byte[8];
            BitConverter.TryWriteBytes(lost.AsSpan(0), h.ManagerKey);
            BitConverter.TryWriteBytes(lost.AsSpan(4), h.PersistentId);
            Plugin.Reliable.SendTo(from, MsgType.HarvestLost, lost);
            Log($"Harvest: carrot {h.PersistentId} picked by two players at once; the later one gives theirs back.");
            return;
        }
        Waiting.Add(h);
    }

    // ---- Every frame (main thread) ----------------------------------------------------------

    internal static void Tick()
    {
        FlushOutgoing();
        PullFx.Tick();
        TickGiveBack();
        ServePending();
        Summary();
        TickBulk();
        for (int i = 0; i < Waiting.Count; i++)
        {
            bool done;
            _step = "start";
            try { done = TryApply(Waiting[i]); }
            catch (Exception e)
            {
                // Drop this one message rather than stopping harvest sync altogether.
                _applying = false;
                LogApplyError(_step, Waiting[i].PersistentId, e);
                done = true;
            }
            if (done) { Waiting.RemoveAt(i); i--; }
        }
        if (Waiting.Count > 500) Waiting.RemoveRange(0, Waiting.Count - 500);

        // Rebuild each touched chunk's draw list once per frame.
        if (DirtyChunks.Count > 0)
        {
            var done = new HashSet<IntPtr>();
            foreach (var (m, c) in DirtyChunks)
            {
                if (!done.Add(c.Pointer)) continue;
                try
                {
                    m.RebuildRenderCache(c);
                    m._renderChunksDirty = true;
                }
                catch (Exception e) { LogApplyError("RebuildRenderCache", 0, e); }
            }
            DirtyChunks.Clear();
        }
    }

    private static readonly List<(CarrotManagerBurst, Chunk)> DirtyChunks = new();

    /// <summary>
    /// Another player picked this carrot: it just disappears here. Not RemoveCarrotAt: that's the game's own pick,
    /// which puts the carrot in our inventory (paid twice) or, with some tools, drops it loose on the ground here
    /// (a carrot that never goes away for us). Instead: take it out of the field and remember it's collected.
    /// The caller flags the chunk for redrawing.
    /// </summary>
    private static void RemoveQuietly(CarrotManagerBurst m, Chunk chunk, int index)
    {
        int id = PersistentIdAt(chunk, index);
        _applying = true;
        try
        {
            chunk.RemoveAt(index);
            m._collectedCarrots.Add(id);
        }
        finally { _applying = false; }
    }

    // Which native call TryApply was in, for the error log (the exception's stack doesn't say).
    private static string _step = "";
    private static int _applyErrors;
    private static void LogApplyError(string step, int id, Exception e)
    {
        _applyErrors++;
        if (_applyErrors <= 3)
            Plugin.Logger.LogError($"Harvest apply failed at '{step}' (carrot {id}): {e}");
        else if (_applyErrors % 50 == 0)
            Plugin.Logger.LogError($"Harvest apply has failed {_applyErrors} times (latest at '{step}').");
    }

    // ---- Remote side ------------------------------------------------------------------------

    /// <returns>false if it should be retried later (manager not loaded yet).</returns>
    private static bool TryApply(HarvestMsg h)
    {
        if (!Managers.TryGetValue(h.ManagerKey, out var m) || m == null || m.WasCollected) return false;
        EnsureOffsets();

        bool echo = Plugin.Net.Mode == NetMode.Echo;
        Chunk chunk;
        int index = -1;

        if (echo)
        {
            // Single-PC test: remove the planted carrot nearest the same spot shifted by the ghost offset,
            // so you can watch a carrot next to the ghost disappear when you pick one.
            if (h.ChunkX == int.MinValue)
            {
                Log($"Harvest: echo test skipped (sender didn't know the carrot's position)");
                return true;
            }
            var target = new Vector3(h.Px, h.Py, h.Pz) + Ghosts.EchoOffset;
            _step = "WorldToChunk";
            var cc = m.WorldToChunk(target);
            _step = "FindChunk";
            chunk = FindChunk(m, cc);
            if (chunk != null)
            {
                _step = "read positions";
                var (p, n) = NativeList(chunk, _offQueryPositions);
                float best = EchoMatchRadius * EchoMatchRadius;
                for (int i = 0; i < n; i++)
                {
                    var f = (float*)p + i * 3;
                    float dx = f[0] - target.x, dz = f[2] - target.z;
                    float d = dx * dx + dz * dz;
                    if (d < best) { best = d; index = i; }
                }
            }
        }
        else
        {
            Note(h.ManagerKey, h.PersistentId);
            Vector2Int? hint = null;
            if (h.ChunkX != int.MinValue) hint = new Vector2Int(h.ChunkX, h.ChunkY);
            _step = "FindCarrot";
            FindCarrot(m, h.PersistentId, hint, out chunk, out index);
        }

        if (chunk != null && index >= 0)
        {
            int removedId = PersistentIdAt(chunk, index);
            if (!echo && h.Session != 0) { _step = "pull animation"; PullFx.Play(m, chunk, index, h.Session); }
            _step = "RemoveQuietly";
            RemoveQuietly(m, chunk, index);
            // RemoveCarrotAt only changes the data; the game's own callers also flag the chunk so its
            // cached draw list and save state get rebuilt. Without this the carrot stays visible.
            _step = "flag chunk";
            chunk.RenderCacheDirty = true;
            chunk.SaveDirty = true;
            DirtyChunks.Add((m, chunk));
            _removed++;
            LogApply($"Harvest applied: removed carrot {removedId} in chunk ({chunk.Coordinate.x},{chunk.Coordinate.y})");
        }
        else if (!echo)
        {
            // Not in any loaded chunk: mark it collected so it never spawns when its chunk streams in.
            // (If it was already collected, Add just returns false.)
            bool added;
            _applying = true;
            try { added = m._collectedCarrots.Add(h.PersistentId); }
            finally { _applying = false; }
            if (added) _marked++; else _already++;
            LogApply(added ? $"Harvest applied: carrot {h.PersistentId} marked collected (not loaded here)"
                      : $"Harvest: carrot {h.PersistentId} already collected");
        }
        else
        {
            _notFound++;
            LogApply($"Harvest: carrot {h.PersistentId} not found (already gone)");
        }
        return true;
    }

    internal static Chunk FindChunk(CarrotManagerBurst m, Vector2Int coord)
    {
        var list = m._chunkList;
        for (int i = 0; i < list.Count; i++)
        {
            var c = list[i];
            var cc = c.Coordinate;
            if (cc.x == coord.x && cc.y == coord.y) return c;
        }
        return null;
    }

    internal static void OnManagerUpdate(CarrotManagerBurst m)
    {
        Register(m);
        try { FlushOutgoing(); } catch (Exception e) { LogApplyError("send", 0, e); } // before any loose-carrot news about them
        if (Plugin.LooseEnabled) LooseCarrots.AfterManagerUpdate(m, KeyOf(m)); // catches its own errors
    }

    // ---- Join snapshot: the host's whole collected set -------------------------------------------
    //
    // CarrotBitSet stores collected IDs as 4096-bit chunks (64 words of 64 bits): id = chunk*4096 + word*64 + bit.
    // The host sends every non-zero word; the joiner turns them back into IDs and removes those carrots in
    // batches, so a big save doesn't freeze the game for a frame.

    private const int BitsPerChunk = 4096, WordsPerChunk = 64;
    private const int SnapshotBytes = 900;
    private const int BulkPerFrame = 3000;
    private static readonly Dictionary<int, List<int>> Bulk = new(); // managerKey -> ids still to apply

    private static readonly HashSet<uint> Served = new();

    internal static void OnHello(byte[] hello) => QueueHello(hello);

    // A joiner's Hello can arrive while our world is still loading. Remember who asked and answer once we're ready;
    // only then is the request marked as served.
    private static readonly List<(Link To, byte[] Hello)> PendingHellos = new();

    private static void QueueHello(byte[] hello)
    {
        var from = Plugin.Reliable.From;
        if (Plugin.Net.Mode != NetMode.Host || from == null || !Economy.IsNewJoiner(hello, Served)) return;
        if (PendingHellos.Exists(p => p.To == from && p.Hello.AsSpan().SequenceEqual(hello))) return;
        PendingHellos.Add((from, hello));
        ServePending();
    }

    private static void ServePending()
    {
        if (PendingHellos.Count == 0 || !ReadyToServe()) return;
        foreach (var (to, hello) in PendingHellos.ToArray())
        {
            PendingHellos.Remove((to, hello));
            if (!Plugin.Net.Links.Contains(to) || !Economy.IsNewJoiner(hello, Served)) continue;
            Serve(to);
            Economy.MarkServed(hello, Served);
        }
    }

    private static bool ReadyToServe()
    {
        if (Managers.Count == 0 || Peer.Now < Economy.ReadyAt) return false;
        foreach (var m in Managers.Values)
            if (m == null || m.WasCollected || m._collectedCarrots == null || m._collectedCarrots._chunks == null) return false;
        return true;
    }

    private static void Serve(Link to)
    {
        int packets = 0, total = 0;
        foreach (var (key, m) in Managers)
        {
            if (m == null || m.WasCollected) continue;
            var dict = m._collectedCarrots._chunks;
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            int count = 0;
            void Flush()
            {
                if (count == 0) return;
                var body = ms.ToArray();
                var msg = new byte[8 + body.Length];
                BitConverter.TryWriteBytes(msg.AsSpan(0), key);
                BitConverter.TryWriteBytes(msg.AsSpan(4), count);
                body.CopyTo(msg, 8);
                Plugin.Reliable.SendTo(to, MsgType.HarvestSnapshot, msg);
                packets++;
                ms = new MemoryStream(); w = new BinaryWriter(ms); count = 0;
            }

            foreach (var chunkIndex in dict.Keys)
            {
                var words = dict[chunkIndex];
                int nonZero = 0;
                for (int i = 0; i < words.Length; i++) if (words[i] != 0) nonZero++;
                if (nonZero == 0) continue;
                if (ms.Length + 5 + nonZero * 9 > SnapshotBytes) Flush();
                w.Write(chunkIndex);
                w.Write((byte)nonZero);
                for (int i = 0; i < words.Length; i++)
                {
                    ulong word = words[i];
                    if (word == 0) continue;
                    w.Write((byte)i);
                    w.Write(word);
                    total += System.Numerics.BitOperations.PopCount(word);
                }
                count++;
            }
            Flush();
        }
        Plugin.Logger.LogInfo($"Harvest: sent {total} collected carrots to joiner in {packets} packet(s).");
    }

    internal static void OnSnapshotMessage(byte[] p)
    {
        if (Plugin.Net.Mode != NetMode.Join || p.Length < 8) return;
        int key = BitConverter.ToInt32(p, 0), count = BitConverter.ToInt32(p, 4);
        using var r = new BinaryReader(new MemoryStream(p, 8, p.Length - 8));
        if (!Bulk.TryGetValue(key, out var ids)) Bulk[key] = ids = new List<int>();
        for (int c = 0; c < count; c++)
        {
            int chunkIndex = r.ReadInt32();
            int n = r.ReadByte();
            for (int i = 0; i < n; i++)
            {
                int wordIndex = r.ReadByte();
                ulong word = r.ReadUInt64();
                for (int bit = 0; bit < 64; bit++)
                    if ((word & (1UL << bit)) != 0)
                    {
                        int id = chunkIndex * BitsPerChunk + wordIndex * 64 + bit;
                        ids.Add(id);
                        Note(key, id);
                    }
            }
        }
    }

    private static void TickBulk()
    {
        if (Bulk.Count == 0) return;
        foreach (var key in new List<int>(Bulk.Keys))
        {
            if (!Managers.TryGetValue(key, out var m) || m == null || m.WasCollected) continue; // not loaded yet
            if (Peer.Now < Economy.ReadyAt) return;
            EnsureOffsets();
            var ids = Bulk[key];
            int take = Math.Min(BulkPerFrame, ids.Count);
            var want = new HashSet<int>(ids.GetRange(ids.Count - take, take));
            ids.RemoveRange(ids.Count - take, take);
            if (ids.Count == 0) Bulk.Remove(key);

            // One pass over the loaded chunks; remove matches from the highest index down so indices stay valid.
            int removed = 0, marked = 0;
            var list = m._chunkList;
            var hits = new List<int>();
            for (int ci = 0; ci < list.Count && want.Count > 0; ci++)
            {
                var chunk = list[ci];
                var (ptr, n) = NativeList(chunk, _offPersistentId);
                hits.Clear();
                for (int i = 0; i < n; i++)
                    if (want.Remove(((int*)ptr)[i])) hits.Add(i);
                if (hits.Count == 0) continue;
                for (int h = hits.Count - 1; h >= 0; h--) RemoveQuietly(m, chunk, hits[h]);
                chunk.RenderCacheDirty = true;
                chunk.SaveDirty = true;
                DirtyChunks.Add((m, chunk));
                removed += hits.Count;
            }
            // The rest aren't in a loaded chunk: mark them collected so they never spawn.
            _applying = true;
            try { foreach (var id in want) if (m._collectedCarrots.Add(id)) marked++; }
            finally { _applying = false; }
            Plugin.Logger.LogInfo($"Harvest snapshot: removed {removed}, marked {marked} collected" +
                                  (Bulk.ContainsKey(key) ? $", {Bulk[key].Count} to go" : ""));
        }
    }
}

[HarmonyPatch]
internal static class HarvestPatches
{
    private static bool _failed;

    [HarmonyPrefix, HarmonyPatch(typeof(CarrotBitSet), nameof(CarrotBitSet.Add))]
    private static void BeforeBitAdd(CarrotBitSet __instance, int bitIndex)
    {
        if (_failed) return;
        try { HarvestSync.BeforeBitAdd(__instance, bitIndex); }
        catch (Exception e) { _failed = true; Plugin.Logger.LogError($"Harvest sync (send) stopped: {e}"); }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(CarrotBitSet), nameof(CarrotBitSet.Add))]
    private static void AfterBitAdd(int bitIndex, bool __result)
    {
        if (_failed) return;
        try { HarvestSync.AfterBitAdd(bitIndex, __result); }
        catch (Exception e) { _failed = true; Plugin.Logger.LogError($"Harvest sync (send) stopped: {e}"); }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(CarrotManagerBurst), "Update")]
    private static void AfterManagerUpdate(CarrotManagerBurst __instance)
    {
        if (_failed) return;
        try { HarvestSync.OnManagerUpdate(__instance); }
        catch (Exception e) { _failed = true; Plugin.Logger.LogError($"Harvest sync (register) stopped: {e}"); }
    }
}
