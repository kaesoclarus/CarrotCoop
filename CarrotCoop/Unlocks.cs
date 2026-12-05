using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// Shared world unlocks: purchases, gates, zones, fields, teleports, tools, robots, sell points, chests, great gates,
/// elevator hatches, field key pillars, carrot vision, each mandragora placed in a teleport stone or teleport, coin
/// piles, shooting targets, safes, cats, reversed gates and propeller boxes.
///
/// Same approach as Economy: poll each object's own "unlocked/open" flag (no hooks), and when one flips on locally,
/// send its stable save ID. The other game finds the object with the same ID and unlocks it through the game's own
/// method. Any coins/keys that method charges are refunded, since the teammate already paid (that arrives as a
/// wallet change).
/// </summary>
internal static class Unlocks
{
    private const double ScanInterval = 10.0;
    private const double PollInterval = 0.5;
    private const int SnapshotChunkBytes = 900; // keep each UDP packet well under the ~1400-byte safe size

    private sealed class Kind
    {
        public byte Code;
        public string Name;
        public Il2CppSystem.Type Type;            // null for non-object kinds (tools, carrot vision)
        public Func<Component, int, bool> IsDone; // int: the slot, for objects with several (-1 otherwise)
        public Action<Component, int> Apply;
        public Func<Component, int> Slots;         // null: one key per object; else one key per slot, "<id>|<slot>"
    }

    private const string SlotMark = "|";

    private static readonly List<Kind> Kinds = new();
    private static readonly Dictionary<byte, Kind> KindByCode = new();
    private static readonly Dictionary<(byte, string), Component> Objects = new();
    private static readonly HashSet<(byte, string)> Done = new();         // unlocked here (seen or applied)
    private static readonly HashSet<(byte, string)> Pending = new();      // from teammate, object not found yet
    private static readonly HashSet<(byte, string)> Live = new();         // of those, ones that just happened (not a join's list)
    private static bool _live; // the unlock being applied just happened in a teammate's game
    private static double _nextScan, _nextPoll;
    private static PlayerCharacter _player;
    private static ToolSelector _tools;
    private static bool _baselined;
    private static int _idSamplesLogged;

    private static bool Echo => Plugin.Net.Mode == NetMode.Echo;

    public static string StatusLine() =>
        $"Unlocks: {Done.Count} done" + (Pending.Count > 0 ? $", {Pending.Count} waiting for their object" : "");

    private static void Add<T>(byte code, string name, Func<T, bool> isDone, Action<T> apply) where T : Component
    {
        var k = new Kind
        {
            Code = code, Name = name, Type = Il2CppType.Of<T>(),
            IsDone = (c, _) => isDone(c.Cast<T>()),
            Apply = (c, _) => apply(c.Cast<T>()),
        };
        Kinds.Add(k);
        KindByCode[code] = k;
    }

    /// <summary>
    /// An object that fills up step by step (mandragoras placed in a teleport one at a time). Each step is shared
    /// like an unlock of its own: step i is done once the object has more than i, and applying it raises it to i+1.
    /// </summary>
    private static void AddSlots<T>(byte code, string name, Func<T, int> slots, Func<T, int> filled, Action<T, int> fillTo)
        where T : Component
    {
        var k = new Kind
        {
            Code = code, Name = name, Type = Il2CppType.Of<T>(),
            Slots = c => slots(c.Cast<T>()),
            IsDone = (c, slot) => filled(c.Cast<T>()) > slot,
            Apply = (c, slot) => fillTo(c.Cast<T>(), slot + 1),
        };
        Kinds.Add(k);
        KindByCode[code] = k;
    }

    private static int SlotOf(string id)
    {
        int i = id.LastIndexOf(SlotMark, StringComparison.Ordinal);
        return i >= 0 && int.TryParse(id.AsSpan(i + 1), out var n) ? n : -1;
    }

    public static void Register(ReliableChannel ch)
    {
        Add<Purchasable>(1, "purchase", p => p._isUnlocked, p => p.Unlock());
        // The game tells the tutorial about a gate straight from Gate.Interact (not through TutorialService.Record),
        // so a gate opened in another game has to be reported here too, or "unlock a gate" never completes.
        Add<Gate>(2, "gate", g => g.IsUnlocked, g =>
        {
            g.Unlock();
            try { Game.World?.Tutorial?.GateUnlocked(g); } catch { }
        });
        Add<Zone>(3, "zone", z => z.IsUnlocked, z => z.Unlock());
        Add<Field>(4, "field", f => f.IsUnlocked, f => f.Unlock());
        // Stone teleports open by themselves once their stones are lit (shared below); this catches up one that opened
        // in another game: the flag, then the blockers, as Teleport.CompleteUnlock does.
        Add<Teleport>(5, "teleport", t => t._isUnlocked, t =>
        {
            t._isUnlocked = true;
            t.SetBlocker(t.IsBlocked);
            var to = t.Target;
            if (to != null) to.SetBlocker(to.IsBlocked);
        });
        Add<TeleportPurchasable>(6, "teleport-purchase", t => t._isPurchased, t => t.Purchase());
        Add<ToolPurchaseSlot>(7, "tool-slot", t => t._isPurchased, t => t.SetPurchased());
        Add<Robot>(8, "robot", r => r.IsPurchased, r => r.Purchase());
        // UnlockInstantly: the flag, the open animation state and colliders, then the "sell points changed" notice.
        Add<SellPoint>(9, "sell-point", s => s._isUnlocked, s => s.UnlockInstantly());
        Add<Chest>(10, "chest", c => c._isOpen, c => c.RestoreOpen());
        Add<GreatGate>(11, "great-gate", g => g.IsOpen, g => g.RestoreOpen());
        Add<ElevatorHatch>(12, "hatch", h => h.IsOpen, h => h.RestoreOpen());
        Add<FieldKeyPillar>(13, "key-pillar", k => k._isCollected, k => k.Restore(true));
        // One-off world objects that get used up. "Done" = gone for good; applied through the game's own
        // save-loading path (Restore), which doesn't pay out again: the reward already reached the team wallet.
        Add<PullableProp>(14, "pullable-prop", p => p.IsHarvested, p =>
        {
            var s = new PullablePropSave();
            s.Health = 0;
            s.Harvested = true;
            p.Restore(s);
        });
        // Matched by position in the scene, which is only a guess for creatures: Creatures does it properly.
        if (!Plugin.CreaturesEnabled) Add<ExplosiveCarrot>(15, "explosive-carrot", e => e.Capture().Removed, e =>
        {
            var s = e.Capture();
            s.Removed = true;
            e.Restore(s);
        });
        if (!Plugin.CreaturesEnabled) Add<Mandragora>(16, "mandragora", m => m.IsCollected || m.IsDead, m =>
        {
            var s = m.Capture();
            s.Removed = true;
            m.Restore(s);
        });
        // Teleports opened with mandragoras, one placed at a time: a stone each, or several into one teleport. The
        // teleport itself opens by itself once all are in (stones) or is shared as kind 6 (purchasable).
        Add<TeleportStone>(17, "teleport-stone", s => s.IsActivated, s => s.ApplyState(true));
        AddSlots<TeleportPurchasable>(18, "teleport-mandragora",
            t => t._activations?.Length ?? 0,
            t => t._isPurchased ? int.MaxValue : t._mandragoraCount,
            (t, n) =>
            {
                // What the game does when loading a save with n placed, minus buying it (kind 6 shares that).
                var acts = t._activations;
                if (t._isPurchased || acts == null || t._mandragoraCount >= n) return;
                t._mandragoraCount = Math.Min(n, acts.Length);
                for (int i = 0; i < acts.Length; i++)
                    if (acts[i] != null) acts[i].SetActive(i < t._mandragoraCount);
            });
        // Full-game world objects. Each is applied the way the game restores it from a save, so nothing pays out twice.
        // Coin piles: the coins themselves reach the team wallet through Economy; here the pile just goes away.
        Add<CoinPile>(19, "coin-pile", c => c.IsCollected, c => c.RestoreCoinPickup(true, 100000));
        // Shooting targets. One a teammate just broke breaks here the game's own way (effects, and the target counter's
        // "targets broken" message, as for whoever broke it); ones already broken when we join are restored quietly,
        // as on loading. Either way the counter counts it. The last one turns the grenade launcher gold for everyone.
        Add<ShatterableTarget>(20, "target", t => t.IsShattered, t =>
        {
            if (_live) t.SetShattered(true); else t.RestoreShattered();
            GoldenLauncher();
        });
        // Safes (their code is the host's, see WorldExtras) and cats: through their own world-loaded handler.
        Add<Safe>(21, "safe", s => s.IsOpen, s =>
        {
            var save = WorldExtras.EmptySave();
            save.OpenSafes.Add(IdOf(s));
            s.OnWorldLoaded(save);
        });
        Add<CatCompanion>(22, "cat", c => c.IsBefriended, c =>
        {
            var save = WorldExtras.EmptySave();
            save.BefriendedCats.Add(IdOf(c));
            c.OnWorldLoaded(save);
        });
        // A gate opened from the far side swings the other way.
        Add<Gate>(23, "gate-reversed", g => g._isReversed, g => g.SetReversed(true));
        // A field's propeller box: one propeller for the team, whoever picks it up.
        Add<PropellerBox>(24, "propeller-box", b => b.IsCollected, b =>
        {
            if (!b._isOpen)
            {
                b._isOpen = true;
                if (b._lid != null) b._lid.localRotation = b.GetOpenLidRotation();
            }
            var p = b._propeller;
            if (p != null && !p.IsCarried && !p.IsInstalled) { Object.Destroy(p.gameObject); b._propeller = null; }
            b.MarkCollected();
        });
        // Non-object kinds: handled specially in Poll/ApplyOne.
        KindByCode[100] = new Kind { Code = 100, Name = "tool" };
        KindByCode[101] = new Kind { Code = 101, Name = "carrot-vision" };

        ch.On(MsgType.Unlock, OnUnlock);
        ch.On(MsgType.Hello, OnHello);
        ch.On(MsgType.UnlockSnapshot, OnSnapshot);
    }

    // ---- Discovery -----------------------------------------------------------------------------

    internal static string IdOf(Component c)
    {
        try
        {
            var id = WorldSaveId.For(c);
            if (!string.IsNullOrEmpty(id)) return id;
        }
        catch { /* fall through */ }
        // Fallback: hierarchy path with sibling indices. Same scene on both machines, so it matches.
        var sb = new StringBuilder();
        for (var t = c.transform; t != null; t = t.parent) sb.Insert(0, $"/{t.name}#{t.GetSiblingIndex()}");
        return sb.ToString();
    }

    private static int _scanKind;

    /// <summary>
    /// Look for objects of every kind (the first time), or of the next kind in turn: each kind's search goes through
    /// everything loaded, so after the first they're spread out instead of all landing on one frame (a hitch).
    /// </summary>
    private static void Scan(bool every = true)
    {
        int found = 0;
        // Already tracked and still there: no need to work out its id again (the costly part).
        var tracked = new HashSet<(byte, IntPtr)>();
        foreach (var (key, c) in Objects) if (c != null && !c.WasCollected) tracked.Add((key.Item1, c.Pointer));
        IEnumerable<Kind> kinds = Kinds;
        if (!every && Kinds.Count > 0) { _scanKind = (_scanKind + 1) % Kinds.Count; kinds = new[] { Kinds[_scanKind] }; }
        foreach (var k in kinds)
        {
            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<Object> all;
            try { all = Resources.FindObjectsOfTypeAll(k.Type); }
            catch (Exception e) { Plugin.Logger.LogWarning($"Unlocks: scan of {k.Name} failed: {e.Message}"); continue; }

            foreach (var o in all)
            {
                var c = o.TryCast<Component>();
                if (c == null || (k.Slots == null && tracked.Contains((k.Code, c.Pointer))) || !c.gameObject.scene.IsValid()) continue; // skip prefabs/assets
                string id = IdOf(c);
                int slots = k.Slots == null ? 1 : Math.Clamp(SafeInt(() => k.Slots(c)), 0, 64);
                for (int slot = k.Slots == null ? -1 : 0; slot < (k.Slots == null ? 0 : slots); slot++)
                {
                    var key = (k.Code, slot < 0 ? id : id + SlotMark + slot);
                    if (Objects.TryGetValue(key, out var old) && old != null && !old.WasCollected && old.Pointer == c.Pointer) continue;
                    Objects[key] = c;
                    found++;
                    // New object: record its current state without sending (that's the save loading, not a purchase).
                    int s = slot;
                    if (Safe(() => k.IsDone(c, s))) Done.Add(key);
                }
            }
        }
        if (found > 0)
        {
            var byKind = new Dictionary<string, int>();
            foreach (var key in Objects.Keys)
            {
                var name = KindByCode.TryGetValue(key.Item1, out var k) ? k.Name : key.Item1.ToString();
                byKind[name] = byKind.TryGetValue(name, out var n) ? n + 1 : 1;
            }
            var parts = new List<string>();
            foreach (var (name, n) in byKind) parts.Add($"{n} {name}");
            Plugin.Logger.LogInfo($"Unlocks: tracking {Objects.Count} objects (+{found}): {string.Join(", ", parts)}.");
            if (_idSamplesLogged < 3)
                foreach (var key in Objects.Keys)
                    if (key.Item1 >= 14 && _idSamplesLogged++ < 3) Plugin.Logger.LogInfo($"Unlocks: sample id ({KindByCode[key.Item1].Name}): {key.Item2}");
        }
    }

    private static bool Safe(Func<bool> f) { try { return f(); } catch { return false; } }
    private static int SafeInt(Func<int> f) { try { return f(); } catch { return 0; } }

    /// <summary>The local player's selected tool, or null.</summary>
    internal static Tool CurrentTool()
    {
        try { return _player != null && !_player.WasCollected ? FindTools()?.Selected : null; }
        catch { return null; }
    }

    /// <summary>The local player's copy of a tool, or null.</summary>
    internal static Tool ToolOf(ToolType type)
    {
        try { return _player != null && !_player.WasCollected ? FindTools()?.GetTool(type) : null; }
        catch { return null; }
    }

    private static ToolSelector FindTools()
    {
        if (_tools != null && !_tools.WasCollected) return _tools;
        _tools = _player.GetComponent<ToolSelector>() ?? _player.GetComponentInChildren<ToolSelector>();
        if (_tools == null)
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<ToolSelector>()))
            {
                var t = o.TryCast<ToolSelector>();
                if (t != null && t.gameObject.scene.IsValid()) { _tools = t; break; }
            }
        return _tools;
    }

    // ---- Per frame -----------------------------------------------------------------------------

    public static void Tick(PlayerCharacter player)
    {
        if (_player == null || _player.Pointer != player.Pointer)
        {
            // New player object = a world (re)load. Re-baseline everything.
            _player = player;
            _tools = null;
            Objects.Clear();
            Done.Clear();
            _baselined = false;
            _nextScan = 0;
        }

        double now = Peer.Now;
        if (now < Economy.ReadyAt) return; // let the save finish loading first (same window as the wallet)

        if (now >= _nextScan)
        {
            _nextScan = now + (_baselined ? ScanInterval / Math.Max(1, Kinds.Count) : ScanInterval);
            Scan(every: !_baselined);
            if (!_baselined)
            {
                _baselined = true;
                BaselineSpecial();
            }
        }
        ServePending();

        if (now < _nextPoll) return;
        _nextPoll = now + PollInterval;

        foreach (var (key, c) in Objects)
        {
            if (Done.Contains(key) || c == null || c.WasCollected) continue;
            var k = KindByCode[key.Item1];
            int slot = k.Slots == null ? -1 : SlotOf(key.Item2);
            if (!Safe(() => k.IsDone(c, slot))) continue;
            Done.Add(key);
            Announce(key);
        }
        PollSpecial();

        if (Pending.Count > 0)
            foreach (var key in new List<(byte, string)>(Pending))
                if (ApplyOne(key)) Pending.Remove(key);
    }

    private static void BaselineSpecial()
    {
        var tools = FindTools();
        if (tools != null)
            foreach (ToolType t in Enum.GetValues(typeof(ToolType)))
                if (Safe(() => tools.IsUnlocked(t))) Done.Add((100, t.ToString()));
        if (_player.CarrotVisionUnlocked) Done.Add((101, "on"));
    }

    private static void PollSpecial()
    {
        var tools = FindTools();
        if (tools != null)
            foreach (ToolType t in Enum.GetValues(typeof(ToolType)))
            {
                var key = ((byte)100, t.ToString());
                if (!Done.Contains(key) && Safe(() => tools.IsUnlocked(t))) { Done.Add(key); Announce(key); }
            }
        var cv = ((byte)101, "on");
        if (!Done.Contains(cv) && _player.CarrotVisionUnlocked) { Done.Add(cv); Announce(cv); }
    }

    private static void Announce((byte, string) key)
    {
        var name = KindByCode[key.Item1].Name;
        if (Echo) { Log($"Unlock (echo, not shared): {name} {key.Item2}"); return; }
        Plugin.Reliable.Send(MsgType.Unlock, Encode(key));
        Log($"Unlock shared: {name} {key.Item2}");
    }

    // ---- Remote side ---------------------------------------------------------------------------

    private static byte[] Encode((byte, string) key)
    {
        var id = Encoding.UTF8.GetBytes(key.Item2);
        var b = new byte[1 + id.Length];
        b[0] = key.Item1;
        id.CopyTo(b, 1);
        return b;
    }

    private static void OnUnlock(byte[] p)
    {
        if (p.Length < 1 || Echo) return;
        var key = (p[0], Encoding.UTF8.GetString(p, 1, p.Length - 1));
        Live.Add(key);
        if (!ApplyOne(key)) Pending.Add(key);
    }

    /// <returns>false if the object isn't loaded here yet (retry later).</returns>
    private static bool ApplyOne((byte, string) key)
    {
        if (_player == null || !_baselined) return false;
        if (Done.Contains(key)) { Live.Remove(key); return true; }
        if (!KindByCode.TryGetValue(key.Item1, out var k)) return true; // unknown kind (newer mod version): ignore

        Action apply;
        if (key.Item1 == 100)
        {
            var tools = FindTools();
            if (tools == null || !Enum.TryParse<ToolType>(key.Item2, out var t)) return false;
            apply = () => tools.Unlock(t);
        }
        else if (key.Item1 == 101) apply = () => _player.UnlockCarrotVision();
        else
        {
            if (!Objects.TryGetValue(key, out var c) || c == null || c.WasCollected) return false;
            int slot = k.Slots == null ? -1 : SlotOf(key.Item2);
            apply = () => k.Apply(c, slot);
        }

        _live = Live.Remove(key);
        try { Economy.WithoutCharges(apply); }
        catch (Exception e) { Plugin.Logger.LogWarning($"Unlock {k.Name} {key.Item2} failed: {e.Message}"); }
        finally { _live = false; }
        Done.Add(key);
        Log($"Unlock from teammate: {k.Name} {key.Item2}");
        return true;
    }

    // ---- Join snapshot -------------------------------------------------------------------------

    private static readonly HashSet<uint> Served = new();

    private static void OnHello(byte[] hello) => QueueHello(hello);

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

    private static bool ReadyToServe() => _baselined;

    private static void Serve(Link to)
    {
        // Everything unlocked here, split into packets of ~900 bytes: count, then (kind, id) pairs.
        var batch = new List<(byte, string)>();
        int size = 0, packets = 0;
        void Flush()
        {
            if (batch.Count == 0) return;
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write(batch.Count);
            foreach (var (kind, id) in batch) { w.Write(kind); w.Write(id); }
            Plugin.Reliable.SendTo(to, MsgType.UnlockSnapshot, ms.ToArray());
            batch.Clear(); size = 0; packets++;
        }
        foreach (var key in Done)
        {
            int len = 2 + Encoding.UTF8.GetByteCount(key.Item2) + 2;
            if (size + len > SnapshotChunkBytes) Flush();
            batch.Add(key); size += len;
        }
        Flush();
        Plugin.Logger.LogInfo($"Unlocks: sent {Done.Count} unlocks to joiner in {packets} packet(s).");
    }

    private static void OnSnapshot(byte[] p)
    {
        if (Plugin.Net.Mode != NetMode.Join) return;
        using var r = new BinaryReader(new MemoryStream(p));
        int n = r.ReadInt32(), applied = 0;
        for (int i = 0; i < n; i++)
        {
            var key = (r.ReadByte(), r.ReadString());
            if (ApplyOne(key)) applied++; else Pending.Add(key);
        }
        Plugin.Logger.LogInfo($"Unlocks: host snapshot part with {n} unlocks ({applied} applied now, rest when loaded).");
    }

    private static void GoldenLauncher()
    {
        try
        {
            var w = Game.World;
            if (w != null && w.IsLoaded && w.AllTargetsShattered) w.TryUnlockGoldenGrenadeLauncher();
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Golden grenade launcher: {e.Message}"); }
    }

    private static int _logBudget = 80;
    private static void Log(string s) { if (_logBudget-- > 0) Plugin.Logger.LogInfo(s); }
}
