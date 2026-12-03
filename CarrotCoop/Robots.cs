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
    private const float FollowSpeed = 8f;      // how quickly a puppet catches up with the host's position

    private sealed class Entry
    {
        public Robot Robot;
        public int Id;
        public bool Puppet;                    // switched off here, following the host
        public Vector3 Target;
        public bool Digging;
        // Wheel animation on puppets (the robot's own code normally drives it).
        public Material WheelMat;
        public int WheelProp = -1;             // shader property id, or -1 = scroll the texture offset
        public bool WheelPropIsSpeed;
        public float WheelScroll, Speed;
        public Vector3 LastPos;
        public bool WheelReady;
        public float TargetYaw;
        public bool HasTarget;
    }

    private static readonly Dictionary<int, Entry> All = new();
    private static double _nextScan, _nextSend;
    private static readonly List<ObjectPose> Outgoing = new();
    private static double _appliedPosesTime;
    private static int _logBudget = 20;

    // Pose flags (byte): 1 active, 2 digging, 4 asleep, 8 angry, 16 owned.
    private const byte FActive = 1, FDigging = 2, FSleeping = 4, FAngry = 8, FOwned = 16;

    /// <summary>Joiner: robots here are puppets of the host's (their own thinking is skipped).</summary>
    internal static bool PuppetsHere => Plugin.RobotsEnabled && Plugin.Net.Mode == NetMode.Join;

    public static void Register(ReliableChannel ch) => ch.On(MsgType.RobotInteract, p =>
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
    });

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
            Outgoing.Add(new ObjectPose { Id = e.Id, X = p.x, Y = p.y, Z = p.z, Yaw = t.eulerAngles.y, Flags = flags });
        }
        if (Outgoing.Count > 0) Plugin.Net.Broadcast(ObjectPose.Encode(Outgoing));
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
                SyncState(e, p.Flags);
                if (firstFix && e.Robot) e.Robot.transform.SetPositionAndRotation(e.Target, Quaternion.Euler(0, p.Yaw, 0));
            }
        }

        // Glide toward the latest known position.
        float k = 1f - Mathf.Exp(-FollowSpeed * Time.deltaTime);
        foreach (var e in All.Values)
        {
            if (!e.Puppet || !e.HasTarget || e.Robot == null || e.Robot.WasCollected || !e.Robot) continue;
            if (Plugin.RobotCarryEnabled && (RobotCarry.IsMine(e.Id) || e.Robot.IsCarried)) continue; // in our hands
            var t = e.Robot.transform;
            var pos = Vector3.Lerp(t.position, e.Target, k);
            var rot = Quaternion.Slerp(t.rotation, Quaternion.Euler(0, e.TargetYaw, 0), k);
            t.SetPositionAndRotation(pos, rot);
            Animate(e, pos);
        }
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
        try
        {
            var r = e.Robot;
            if (!e.WheelReady) SetUpWheels(e);
            if (e.WheelMat != null)
            {
                float scale = r.WheelSpeedScale != 0 ? r.WheelSpeedScale : 1f;
                if (e.WheelProp >= 0 && e.WheelPropIsSpeed) e.WheelMat.SetFloat(e.WheelProp, e.Speed * scale);
                else
                {
                    e.WheelScroll += e.Speed * scale * dt;
                    if (e.WheelProp >= 0) e.WheelMat.SetFloat(e.WheelProp, e.WheelScroll);
                    else e.WheelMat.mainTextureOffset = new Vector2(0, e.WheelScroll);
                }
            }
            var a = r.Animator;
            if (a != null && HasParam(a, RobotAnimId.IS_DIGGING, AnimatorControllerParameterType.Bool))
                a.SetBool(RobotAnimId.IS_DIGGING, e.Digging);
        }
        catch (Exception ex)
        {
            e.WheelMat = null;
            if (_logBudget-- > 0) Plugin.Logger.LogWarning($"Robots: puppet animation off for one robot: {ex.Message}");
        }
    }

    /// <summary>Find the wheel material and the shader property that makes the tread move.</summary>
    private static void SetUpWheels(Entry e)
    {
        e.WheelReady = true;
        e.LastPos = e.Robot.transform.position;
        var wheels = e.Robot.Wheels;
        if (wheels == null) return;
        var mats = wheels.materials; // per-robot instances
        int i = Mathf.Clamp(e.Robot.WheelMaterialIndex, 0, mats.Length - 1);
        if (mats.Length == 0) return;
        var m = mats[i];
        e.WheelMat = m;
        var sh = m.shader;
        var names = new List<string>();
        int n = sh.GetPropertyCount();
        for (int k = 0; k < n; k++)
        {
            var name = sh.GetPropertyName(k);
            var type = sh.GetPropertyType(k);
            names.Add($"{name}:{type}");
            if (type != UnityEngine.Rendering.ShaderPropertyType.Float && type != UnityEngine.Rendering.ShaderPropertyType.Range) continue;
            var low = name.ToLowerInvariant();
            if (low.Contains("scroll") || low.Contains("offset") || low.Contains("pan"))
            { if (e.WheelProp < 0) { e.WheelProp = sh.GetPropertyNameId(k); e.WheelPropIsSpeed = false; } }
            else if (low.Contains("speed") && e.WheelProp < 0)
            { e.WheelProp = sh.GetPropertyNameId(k); e.WheelPropIsSpeed = true; }
        }
        if (_wheelLogged++ == 0)
            Plugin.Logger.LogInfo($"Robots: wheel shader '{sh.name}' properties: {string.Join(", ", names)}; " +
                                  (e.WheelProp >= 0 ? $"animating {(e.WheelPropIsSpeed ? "speed" : "offset")} property" : "scrolling the texture offset"));
    }

    private static int _wheelLogged;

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
        }
        catch (Exception ex) { if (_logBudget-- > 0) Plugin.Logger.LogWarning($"Robots: couldn't copy a robot's mood: {ex.Message}"); }
    }

    /// <summary>Puppet frame: only what the robot's own Update does for looks (face going back after a pet).</summary>
    internal static void PuppetFrame(Robot r)
    {
        try { r.UpdateTemporaryExpression(Time.deltaTime); } catch { }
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

    [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(Robot), "LateUpdate")]
    private static bool BeforeLateUpdate() => !Robots.PuppetsHere;

    [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(Robot), nameof(Robot.Interact))]
    private static void BeforeInteract(Robot __instance)
    {
        try { Robots.Interacted(__instance); }
        catch (System.Exception e) { Plugin.Logger.LogWarning($"Robots: {e.Message}"); }
    }
}
