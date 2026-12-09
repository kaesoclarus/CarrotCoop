using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityEngine;

namespace CarrotCoop;

/// <summary>
/// Robots exist in every player's world (buying one is shared), so if every game ran them, each copy would pluck and
/// sell on its own and the team would earn several times over. Instead only the host's game runs robots: on joiners
/// they're switched off (no thinking, moving, plucking or selling) and become puppets that follow the host's robots,
/// whose positions the host sends ~5 times a second. What the host's robots pluck is shared like any harvest, and
/// what they sell arrives through the team wallet.
///
/// Puppets stay switched on (so they can be looked at and used: name, price and "pet" show as usual), only their
/// thinking is skipped (RobotPatches). Petting or waking one is passed to the host, whose robot reacts for everyone;
/// whether a robot is asleep or angry comes back with its position.
/// </summary>
internal static class Robots
{
    private const double SendInterval = 0.2;
    private const double ScanInterval = 10;
    private const float FollowSpeed = 8f;      // how quickly a puppet catches up with the host's position (no path yet)
    private const double ShowBehind = 0.25;    // puppets move along the host's path this far behind: always smooth
    private const float SnapDistance = 12f;    // farther than this from where it should be: jump (teleported, carried...)

    private sealed class Entry
    {
        public Robot Robot;
        public int Id;
        public bool Puppet;                    // switched off here, following the host
        public byte Flags;                     // the host's last flags for it
        public bool HasFlags;
        public Vector3 Target;
        public bool Digging;
        public float Speed;                    // how fast the puppet moves (for its wheels, engine sound, dust)
        public Vector3 LastPos;
        public float TargetYaw;
        public bool HasTarget;
        public readonly List<(double T, Vector3 P, float Yaw)> Path = new(); // the host's last positions, as heard
        public RobotLooks.Look Look;           // the host's robot's looks (animator, face, boxes...), once heard
        public double NextMapRefresh;
    }

    private static readonly Dictionary<IntPtr, Entry> ByPtr = new();

    private static readonly Dictionary<int, Entry> All = new();
    private static double _nextScan, _nextSend;
    private static readonly List<ObjectPose> Outgoing = new();
    private static double _appliedPosesTime;
    private static int _logBudget = 20;

    // Pose flags (byte): 1 active, 2 digging, 4 asleep, 8 angry, 16 owned, 32 propeller, 64 busy (loading or selling a
    // box: can't be picked up), 128 carried (by someone).
    private const byte FActive = 1, FDigging = 2, FSleeping = 4, FAngry = 8, FOwned = 16, FPropeller = 32, FBusy = 64, FCarried = 128;

    /// <summary>Joiner: robots here are puppets of the host's (their own thinking is skipped).</summary>
    internal static bool PuppetsHere => Plugin.RobotsEnabled && Plugin.Net.Mode == NetMode.Join;

    public static void Register(ReliableChannel ch)
    {
        ch.On(MsgType.RobotInteract, p => OnInteract(ch, p));
        ch.On(MsgType.RobotPropeller, p => OnPropeller(ch, p));
        ch.On(MsgType.BeaconPlace, OnBeacon);
        RobotLooks.Register(ch);
    }

    private static void OnInteract(ReliableChannel ch, byte[] p)
    {
        var from = ch.From;
        if (Plugin.Net.Mode != NetMode.Host || from == null) return;
        int id = unchecked((int)CreatureWire.Decode(p).Value);
        var r = Find(id);
        if (r == null) return;
        try
        {
            if (!r.IsPurchased && !r.IsSleeping) return; // buying goes through unlocks and the wallet
            var who = Ghosts.RootOf(from.RemoteSession);
            if (who == null) { r.PlayPetAnimation(); return; }
            if (!r.CanInteract(who.gameObject)) return;
            r.Interact(new InteractionData(who.gameObject, default));
            if (_logBudget-- > 0) Plugin.Logger.LogInfo($"Robots: {Connection.NameOf(from.RemoteSession)} used '{r.gameObject.name}'.");
        }
        catch (Exception e) { if (_logBudget-- > 0) Plugin.Logger.LogWarning($"Robots: couldn't pass on a pet: {e.Message}"); }
    }

    // ---- Propellers ---------------------------------------------------------------------------------

    /// <summary>Joiner: we put a propeller on a robot (the game did it here). The host's robot gets it too.</summary>
    internal static void PropellerInstalled(Robot r)
    {
        if (!PuppetsHere || r == null) return;
        int id = IdOf(r);
        if (id == 0) return;
        Plugin.Reliable.Send(MsgType.RobotPropeller, CreatureWire.Encode("", unchecked((uint)id)));
        if (All.TryGetValue(id, out var e)) e.Puppet = false; // installing switches its navigation on: off again
    }

    private static void OnPropeller(ReliableChannel ch, byte[] p)
    {
        if (Plugin.Net.Mode != NetMode.Host || ch.From == null) return;
        var r = Find(unchecked((int)CreatureWire.Decode(p).Value));
        if (r == null) return;
        try
        {
            bool ok = r._hasPropeller || r.TryInstallPropeller();
            if (_logBudget-- > 0) Plugin.Logger.LogInfo($"Robots: {Connection.NameOf(ch.From.RemoteSession)} put a propeller on '{r.gameObject.name}'{(ok ? "" : " (it couldn't take one here)")}.");
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Robots: couldn't add a propeller: {e.Message}"); }
    }

    /// <summary>Joiner: the host's robot has a propeller and ours doesn't yet (joined later): put one on.</summary>
    private static void SyncPropeller(Entry e, bool has)
    {
        var r = e.Robot;
        if (!has || r._hasPropeller) return;
        try
        {
            r.InstallPropeller(false);
            e.Puppet = false; // its navigation got switched on: off again next frame
        }
        catch (Exception ex)
        {
            r._hasPropeller = true; // don't try again every update
            if (_logBudget-- > 0) Plugin.Logger.LogWarning($"Robots: couldn't show a propeller: {ex.Message}");
        }
    }

    // ---- The beacon: one for the whole team ---------------------------------------------------------

    private static bool _placingBeacon;

    /// <summary>Someone placed their beacon (Harmony postfix): everyone's goes there, so the host's robots follow it.</summary>
    internal static void BeaconPlaced(Beacon b, Vector3 position)
    {
        if (_placingBeacon || Plugin.Net.Mode == NetMode.Echo || Plugin.Net.Links.Count == 0) return;
        var w = new byte[12];
        BitConverter.TryWriteBytes(w.AsSpan(0), position.x);
        BitConverter.TryWriteBytes(w.AsSpan(4), position.y);
        BitConverter.TryWriteBytes(w.AsSpan(8), position.z);
        Plugin.Reliable.Send(MsgType.BeaconPlace, w);
    }

    private static void OnBeacon(byte[] p)
    {
        if (p.Length != 12) return;
        var pos = new Vector3(BitConverter.ToSingle(p, 0), BitConverter.ToSingle(p, 4), BitConverter.ToSingle(p, 8));
        if (!float.IsFinite(pos.x + pos.y + pos.z)) return;
        Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<UnityEngine.Object> found;
        try { found = Resources.FindObjectsOfTypeAll(Il2CppType.Of<Beacon>()); }
        catch (Exception e) { Plugin.Logger.LogWarning($"Robots: beacon search failed: {e.Message}"); return; }
        foreach (var o in found)
        {
            var b = o.TryCast<Beacon>();
            if (b == null || !b.gameObject.scene.IsValid()) continue;
            try
            {
                _placingBeacon = true;
                if (!b.TryResolvePlacement(pos, out var spawn, out var zone)) { spawn = pos; zone = null; }
                Economy.WithoutCharges(() => b.Place(spawn, zone));
                if (_logBudget-- > 0) Plugin.Logger.LogInfo($"Robots: beacon placed by another player at {spawn}.");
            }
            catch (Exception e) { Plugin.Logger.LogWarning($"Robots: couldn't place the beacon: {e.Message}"); }
            finally { _placingBeacon = false; }
            return; // one beacon tool per game
        }
    }

    /// <summary>Joiner: we used a robot (the game's own Interact runs here too, for the reaction). Tell the host.</summary>
    internal static void Interacted(Robot r)
    {
        if (!PuppetsHere || r == null) return;
        if (!r.IsPurchased && !r.IsSleeping) return; // a purchase: unlock sync and the wallet carry it
        int id = IdOf(r);
        if (id == 0) { Scan(); id = IdOf(r); }
        if (id != 0) Plugin.Reliable.Send(MsgType.RobotInteract, CreatureWire.Encode("", unchecked((uint)id)));
    }

    public static string StatusLine()
    {
        var net = Plugin.Net;
        if (net.Mode == NetMode.Join)
        {
            int puppets = 0; foreach (var e in All.Values) if (e.Puppet) puppets++;
            string age = net.ObjectPosesTime > 0 ? $"{Peer.Now - net.ObjectPosesTime:0.0} s ago" : "none yet";
            return $"Robots: {puppets} following the host (last update {age})";
        }
        return $"Robots: {All.Count} (run by this game)";
    }

    public static void Tick()
    {
        var net = Plugin.Net;
        if (net.Mode == NetMode.Echo) return;
        double now = Peer.Now;
        if (now >= _nextScan) { _nextScan = now + ScanInterval; Scan(); }

        if (net.Mode == NetMode.Host) TickHost(now);
        else if (net.Mode == NetMode.Join) TickJoiner();
    }

    /// <summary>Joiner: can this robot copy be picked up? The copy's own robot brain is switched off here (its state
    /// stays wherever it was when we joined), so ask what the host's robot is doing instead. Null: leave the game's answer.</summary>
    internal static bool? PuppetCanBeCarried(Robot r)
    {
        if (!PuppetsHere || r == null) return null;
        int id = IdOf(r);
        if (id == 0 || !All.TryGetValue(id, out var e) || !e.Puppet || !e.HasFlags) return null;
        if (Plugin.RobotCarryEnabled && RobotCarry.IsMine(id)) return null;
        byte f = e.Flags;
        return (f & FOwned) != 0 && (f & (FSleeping | FAngry | FBusy | FCarried)) == 0 && !r.IsCarried;
    }

    /// <summary>Joiner, just before the game picks up a copy: if its frozen brain is stuck in a box-handling state (which
    /// the game won't pick up from), put it in its idle state. The host's robot is the one really working.</summary>
    internal static void UnfreezeForCarry(Robot r)
    {
        var m = r.Machine;
        var cur = m?.Current;
        if (cur == null) return;
        if (cur.TryCast<QuadrillionCarrots.AI.RobotStates.PickupBoxState>() == null
            && cur.TryCast<QuadrillionCarrots.AI.RobotStates.SellBoxState>() == null) return;
        foreach (var kv in m._stateMap)
            if (kv.Value != null && kv.Value.TryCast<QuadrillionCarrots.AI.RobotStates.IdleState>() != null)
            {
                m.Current = kv.Value;
                if (_logBudget-- > 0) Plugin.Logger.LogInfo($"Robots: '{r.gameObject.name}' set idle here so it can be picked up.");
                return;
            }
    }

    internal static Robot Find(int id) =>
        All.TryGetValue(id, out var e) && e.Robot != null && !e.Robot.WasCollected && e.Robot ? e.Robot : null;

    internal static int IdOf(Robot r)
    {
        foreach (var e in All.Values) if (e.Robot != null && e.Robot.Pointer == r.Pointer) return e.Id;
        return 0;
    }

    /// <summary>Joiner: we put a robot down (or had to let go of it); it follows the host's again.</summary>
    internal static void Placed(int id)
    {
        if (!All.TryGetValue(id, out var e) || Find(id) == null) return;
        e.Puppet = false; // switched off again next frame: letting go switches parts of it on
        var t = e.Robot.transform;
        e.Target = t.position;
        e.TargetYaw = t.eulerAngles.y;
    }

    private static void Scan()
    {
        Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<UnityEngine.Object> found;
        try { found = Resources.FindObjectsOfTypeAll(Il2CppType.Of<Robot>()); }
        catch (Exception e) { Plugin.Logger.LogWarning($"Robot scan failed: {e.Message}"); return; }

        // Drop robots whose objects are gone (world reloaded).
        var gone = new List<int>();
        foreach (var (id, e) in All) if (e.Robot == null || e.Robot.WasCollected || !e.Robot) gone.Add(id);
        foreach (var id in gone) All.Remove(id);
        if (gone.Count > 0) RobotLooks.Clear();
        ByPtr.Clear();
        foreach (var e in All.Values) ByPtr[e.Robot.Pointer] = e;

        int added = 0;
        foreach (var o in found)
        {
            var r = o.TryCast<Robot>();
            if (r == null || !r.gameObject.scene.IsValid()) continue;
            string key;
            try { key = WorldSaveId.For(r); } catch { key = null; }
            if (string.IsNullOrEmpty(key)) key = Path(r.transform);
            int id = Hash(key);
            if (All.ContainsKey(id)) continue;
            All[id] = new Entry { Robot = r, Id = id };
            ByPtr[r.Pointer] = All[id];
            added++;
        }
        if (added > 0) Plugin.Logger.LogInfo($"Robots: tracking {All.Count} (+{added}).");
    }

    // ---- Host: run them, tell the joiners where they are ---------------------------------------------

    private static void TickHost(double now)
    {
        if (now < _nextSend || Plugin.Net.Links.Count == 0) return;
        _nextSend = now + SendInterval;
        Outgoing.Clear();
        foreach (var e in All.Values)
        {
            var r = e.Robot;
            if (r == null || r.WasCollected || !r || !(r.IsPurchased || r.IsSleeping)) continue;
            var t = r.transform;
            var p = t.position;
            byte flags = (byte)(r.gameObject.activeSelf ? FActive : 0);
            if (IsDigging(r)) flags |= FDigging;
            if (r.IsSleeping) flags |= FSleeping;
            if (r.IsAngry) flags |= FAngry;
            if (r.IsPurchased) flags |= FOwned;
            try { if (r._hasPropeller) flags |= FPropeller; } catch { }
            if (r.IsCarried || RobotCarry.HeldByJoiner(e.Id)) flags |= FCarried;
            else if (r.IsPurchased && !r.IsSleeping && !r.IsAngry)
                try { if (!r.CanBeCarried) flags |= FBusy; } catch { }
            Outgoing.Add(new ObjectPose { Id = e.Id, X = p.x, Y = p.y, Z = p.z, Yaw = t.eulerAngles.y, Flags = flags });
        }
        if (Outgoing.Count > 0) Plugin.Net.Broadcast(ObjectPose.Encode(Outgoing));
        RobotLooks.TickHost(Owned());
    }

    private static IEnumerable<(int, Robot)> Owned()
    {
        foreach (var e in All.Values)
        {
            var r = e.Robot;
            if (r != null && !r.WasCollected && r && (r.IsPurchased || r.IsSleeping)) yield return (e.Id, r);
        }
    }

    /// <summary>Joiner: the host's robot looks like this now.</summary>
    internal static void SetLook(int id, RobotLooks.Look look)
    {
        if (!All.TryGetValue(id, out var e) || Find(id) == null) return;
        if (Plugin.RobotCarryEnabled && RobotCarry.IsMine(id)) { e.Look = look; return; } // in our hands: the game shows it
        RobotLooks.ApplyNow(e.Robot, look, e.Look);
        e.Look = look;
    }

    // ---- Joiner: switch them off and follow the host ----------------------------------------------

    private static void TickJoiner()
    {
        foreach (var e in All.Values)
        {
            var r = e.Robot;
            if (r == null || r.WasCollected || !r) continue;
            if (Plugin.RobotCarryEnabled && RobotCarry.IsMine(e.Id)) continue;
            if (!e.Puppet) MakePuppet(e);
        }

        var net = Plugin.Net;
        if (net.ObjectPosesTime > _appliedPosesTime)
        {
            _appliedPosesTime = net.ObjectPosesTime;
            foreach (var p in net.ObjectPoses)
            {
                if (!All.TryGetValue(p.Id, out var e)) { if (_logBudget-- > 0) Plugin.Logger.LogInfo($"Robots: host has a robot ({p.Id:X8}) we don't."); continue; }
                bool firstFix = !e.HasTarget;
                e.Target = new Vector3(p.X, p.Y, p.Z);
                e.TargetYaw = p.Yaw;
                e.Digging = (p.Flags & FDigging) != 0;
                e.HasTarget = true;
                if (e.Path.Count > 0 && (e.Path[^1].P - e.Target).sqrMagnitude > SnapDistance * SnapDistance) e.Path.Clear();
                e.Path.Add((Peer.Now, e.Target, p.Yaw));
                if (e.Path.Count > 12) e.Path.RemoveAt(0);
                e.Flags = p.Flags;
                e.HasFlags = true;
                SyncState(e, p.Flags);
                if (firstFix && e.Robot) e.Robot.transform.SetPositionAndRotation(e.Target, Quaternion.Euler(0, p.Yaw, 0));
            }
        }

        // Move along the host's path, a little behind it, so the motion is as smooth as the host's.
        float k = 1f - Mathf.Exp(-FollowSpeed * Time.deltaTime);
        double show = Peer.Now - ShowBehind;
        foreach (var e in All.Values)
        {
            if (!e.Puppet || !e.HasTarget || e.Robot == null || e.Robot.WasCollected || !e.Robot) continue;
            if (Plugin.RobotCarryEnabled && (RobotCarry.IsMine(e.Id) || e.Robot.IsCarried)) continue; // in our hands
            var t = e.Robot.transform;
            Vector3 pos;
            Quaternion rot;
            if (PathAt(e, show, out var pp, out float yaw))
            {
                pos = (t.position - pp).sqrMagnitude > SnapDistance * SnapDistance ? pp : Vector3.Lerp(t.position, pp, 0.6f + 0.4f * k);
                rot = Quaternion.Slerp(t.rotation, Quaternion.Euler(0, yaw, 0), 0.5f + 0.5f * k);
            }
            else
            {
                pos = Vector3.Lerp(t.position, e.Target, k);
                rot = Quaternion.Slerp(t.rotation, Quaternion.Euler(0, e.TargetYaw, 0), k);
            }
            t.SetPositionAndRotation(pos, rot);
            Animate(e, pos);
        }
    }

    /// <summary>Where the host's robot was at this time (between the two positions heard around it).</summary>
    private static bool PathAt(Entry e, double t, out Vector3 pos, out float yaw)
    {
        var path = e.Path;
        pos = default; yaw = 0;
        if (path.Count < 2) return false;
        while (path.Count > 2 && path[1].T <= t) path.RemoveAt(0); // keep one before the time shown
        var a = path[0];
        if (t <= a.T) { pos = a.P; yaw = a.Yaw; return true; }
        var b = path[1];
        double span = b.T - a.T;
        float f = span > 1e-4 ? (float)Math.Min(1.0, (t - a.T) / span) : 1f;
        pos = Vector3.Lerp(a.P, b.P, f);
        yaw = Mathf.LerpAngle(a.Yaw, b.Yaw, f);
        return true;
    }

    // ---- Puppet animation ---------------------------------------------------------------------------

    private static bool IsDigging(Robot r)
    {
        try { var a = r.Animator; return a != null && HasParam(a, RobotAnimId.IS_DIGGING, AnimatorControllerParameterType.Bool) && a.GetBool(RobotAnimId.IS_DIGGING); }
        catch { return false; }
    }

    private static bool HasParam(Animator a, int id, AnimatorControllerParameterType type)
    {
        foreach (var p in a.parameters) if (p.nameHash == id && p.type == type) return true;
        return false;
    }

    private static void Animate(Entry e, Vector3 pos)
    {
        float dt = Mathf.Max(Time.deltaTime, 1e-4f);
        float v = (pos - e.LastPos).magnitude / dt;
        e.LastPos = pos;
        if (v > 50) v = 0; // a teleport/first fix, not movement
        e.Speed = Mathf.Lerp(e.Speed, v, 1f - Mathf.Exp(-10f * dt));
        if (e.Look != null) return; // the host's animator values drive it (PuppetFrame)
        try
        {
            var a = e.Robot.Animator;
            if (a != null && HasParam(a, RobotAnimId.IS_DIGGING, AnimatorControllerParameterType.Bool))
                a.SetBool(RobotAnimId.IS_DIGGING, e.Digging);
        }
        catch { }
    }

    /// <summary>Joiner: asleep / angry as the host's robot is (what its name and "pet" prompt show).</summary>
    private static void SyncState(Entry e, byte flags)
    {
        var r = e.Robot;
        if (r == null || r.WasCollected || !r) return;
        try
        {
            bool sleeping = (flags & FSleeping) != 0, angry = (flags & FAngry) != 0;
            if (r.IsSleeping != sleeping) r.IsSleeping = sleeping;
            if (r.IsAngry != angry) r.IsAngry = angry;
            if ((flags & FOwned) != 0 && !r.IsPurchased) r.IsPurchased = true; // bought before we joined
            SyncPropeller(e, (flags & FPropeller) != 0);
        }
        catch (Exception ex) { if (_logBudget-- > 0) Plugin.Logger.LogWarning($"Robots: couldn't copy a robot's mood: {ex.Message}"); }
    }

    /// <summary>
    /// Puppet frame, instead of the robot's Update: everything that Update does for looks and sound, the way it does
    /// it, with the speed the puppet is moving at (its navigation is off here): engine sound, wheel treads, dust, cave
    /// light, map marker, carrots flying into a collector; and the host's animator values, eased in.
    /// </summary>
    internal static void PuppetFrame(Robot r)
    {
        float dt = Time.deltaTime;
        ByPtr.TryGetValue(r.Pointer, out var e);
        if (e != null && !e.Puppet) e = null; // in our hands, or not set up yet
        float speed = e != null ? e.Speed : 0f;
        bool flying = e?.Look != null && (e.Look.Bits & 4) != 0; // the host's robot is up in the air
        if (flying)
            try { var blade = r._propellerBlade; if (blade != null) blade.Rotate(0f, 1750f * dt, 0f, Space.Self); } catch { }
        if (e?.Look == null) { try { r.UpdateTemporaryExpression(dt); } catch { } } // else the host's face is shown
        else try { RobotLooks.ApplyFrame(r, e.Look); } catch { }
        try { r.UpdateRobotAudio(speed); } catch { }
        try
        {
            if (!flying && r._wheelMaterial != null)
            {
                var off = r._textureOffset;
                off.y += speed * r.WheelSpeedScale * dt; // as the game does
                r._textureOffset = off;
                r._wheelMaterial.mainTextureOffset = off;
            }
        }
        catch { }
        try
        {
            var dust = r.MovementDust;
            bool want = speed > 0.3f && !flying;
            if (dust != null && dust.isPlaying != want) { if (want) dust.Play(); else dust.Stop(); }
        }
        catch { }
        try { r.UpdateCaveLight(dt); } catch { }
        if (e != null && Peer.Now >= e.NextMapRefresh)
        {
            e.NextMapRefresh = Peer.Now + 1;
            try { r.RefreshMapMarkers(); } catch { }
        }
        try { r.UpdateCollectorPickupAnimations(dt); } catch { } // carrots flying into it (LooseCarrots.TakenBy)
    }

    private static void MakePuppet(Entry e)
    {
        e.Puppet = true;
        var r = e.Robot;
        try
        {
            // The NavMesh agent would fight our positioning. The Robot component stays on (so it can be looked at and
            // used) but its thinking, plucking and selling is skipped (RobotPatches).
            var agent = r.Agent;
            if (agent != null) agent.enabled = false;
            if (!r.enabled) r.enabled = true;
            if (_logBudget-- > 0) Plugin.Logger.LogInfo($"Robots: '{r.gameObject.name}' follows the host's robot here.");
        }
        catch (Exception ex) { Plugin.Logger.LogWarning($"Robots: couldn't switch off '{r.gameObject.name}': {ex.Message}"); }
    }

    private static string Path(Transform t)
    {
        var s = t.name;
        for (var p = t.parent; p != null; p = p.parent) s = p.name + "/" + s;
        return s;
    }

    private static int Hash(string s)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return (int)h;
        }
    }
}

[HarmonyLib.HarmonyPatch]
internal static class RobotPatches
{
    [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(Robot), "Update")]
    private static bool BeforeUpdate(Robot __instance)
    {
        if (!Robots.PuppetsHere) return true;
        Robots.PuppetFrame(__instance);
        return false;
    }


    // Its LateUpdate places the collector's insides and the propeller flight pose from its navigation agent, which
    // is off on a puppet; the host's position already includes the flight height.
    [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(Robot), "LateUpdate")]
    private static bool BeforeLateUpdate() => !Robots.PuppetsHere;

    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(Robot), "get_CanBeCarried")]
    private static void AfterCanBeCarried(Robot __instance, ref bool __result)
    {
        try { if (Robots.PuppetCanBeCarried(__instance) is bool ok) __result = ok; }
        catch { }
    }

    // Picking a robot up (Robot.TryCarry) doesn't ask CanBeCarried: it checks the same things itself, plus that the
    // robot can find its way (its NavMesh agent, which is off on a joiner's copy) and what its brain is doing (frozen
    // on a joiner's copy). So on a copy the host says is free, those two are made to pass for the length of the call.
    private static IntPtr _forcing;

    [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(Robot), nameof(Robot.TryCarry), typeof(Transform))]
    private static bool BeforeTryCarry(Robot __instance, ref bool __result)
    {
        try
        {
            if (Robots.PuppetCanBeCarried(__instance) is not bool ok) return true;
            if (!ok) { __result = false; return false; }
            _forcing = __instance.Pointer;
            Robots.UnfreezeForCarry(__instance);
        }
        catch (System.Exception e) { Plugin.Logger.LogWarning($"Robots: pickup check: {e.Message}"); }
        return true;
    }

    [HarmonyLib.HarmonyFinalizer, HarmonyLib.HarmonyPatch(typeof(Robot), nameof(Robot.TryCarry), typeof(Transform))]
    private static void AfterTryCarry() => _forcing = IntPtr.Zero;

    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(Robot), "get_CanNavigate")]
    private static void AfterCanNavigate(Robot __instance, ref bool __result)
    {
        if (_forcing != IntPtr.Zero && __instance.Pointer == _forcing) __result = true;
    }

    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(Robot), nameof(Robot.TryInstallPropeller))]
    private static void AfterInstallPropeller(Robot __instance, bool __result)
    {
        if (!__result) return;
        try { Robots.PropellerInstalled(__instance); }
        catch (System.Exception e) { Plugin.Logger.LogWarning($"Robots: {e.Message}"); }
    }

    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(Beacon), nameof(Beacon.Place))]
    private static void AfterBeaconPlace(Beacon __instance, Vector3 position)
    {
        try { Robots.BeaconPlaced(__instance, position); }
        catch (System.Exception e) { Plugin.Logger.LogWarning($"Robots: {e.Message}"); }
    }

    [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(Robot), nameof(Robot.Interact))]
    private static void BeforeInteract(Robot __instance)
    {
        try { Robots.Interacted(__instance); }
        catch (System.Exception e) { Plugin.Logger.LogWarning($"Robots: {e.Message}"); }
    }
}
