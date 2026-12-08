using System;
using System.Collections.Generic;
using HarmonyLib;
using QuadrillionCarrots;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// Other players' grenades (and air strike bombs), seen and heard. Each game only runs its own player's grenade launcher, so a teammate's
/// shots were invisible: carrots just flew up out of nowhere. Now every grenade our launcher fires (cluster ones too)
/// is sent with where it starts and how fast it goes, and where it goes off. The other games fly a look-only copy of
/// the game's own grenade (trail and all, no collisions, no damage) along the same arc and play the game's own
/// explosion (effect and sound) where it went off. What the blast does to carrots is shared as before.
/// </summary>
internal static class GrenadeFx
{
    private const byte Launched = 0, Exploded = 1, Gone = 2;
    private const float MaxLife = 12f;
    private const float MaxDistance = 400f;

    private sealed class Copy
    {
        public GameObject Go;
        public Vector3 P, V, G;
        public float Drag, Age, Life = MaxLife;
    }

    private static readonly Dictionary<IntPtr, uint> Ours = new();               // our flying grenades -> shot id
    private static readonly Dictionary<(uint Who, uint Id), Copy> Copies = new(); // others' grenades flying here
    private static uint _nextId;
    private static readonly GrenadeProjectile[] Prefabs = new GrenadeProjectile[2]; // grenade, air strike bomb
    private static double _lookAgainAt;
    private static bool _loggedShow, _loggedSend, _loggedNoPrefab;

    public static void Register(ReliableChannel ch) => ch.On(MsgType.GrenadeShot, p => { try { OnShot(p); } catch (Exception e) { Plugin.Logger.LogWarning($"Grenades: {e.Message}"); } });

    private static bool Sharing => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Connection.Connected;

    // ---- Our grenades ----------------------------------------------------------------------------------

    /// <param name="bomb">dropped by an air strike (the game's bomb, not a grenade)</param>
    internal static void NoteLaunch(GrenadeProjectile g, Vector3 velocity, bool cluster, bool bomb)
    {
        if (!Sharing || g == null) return;
        uint id = ++_nextId;
        if (Ours.Count > 500) Ours.Clear(); // never released (shouldn't happen): don't grow
        Ours[g.Pointer] = id;
        Vector3 at = g.transform.position;
        try
        {
            var rb = g._rigidbody;
            if (rb != null) { at = rb.position; velocity = rb.linearVelocity; } // as launched, arc boost and all
        }
        catch { }
        var b = new byte[38];
        Head(b, Launched, id);
        Put(b, 9, at);
        Put(b, 21, velocity);
        b[33] = (byte)((cluster ? 1 : 0) | (bomb ? 2 : 0));
        BitConverter.TryWriteBytes(b.AsSpan(34), 0f);
        Plugin.Reliable.Send(MsgType.GrenadeShot, b);
        if (!_loggedSend) { _loggedSend = true; Plugin.Logger.LogInfo("Grenades: showing ours to the other players."); }
    }

    internal static void NoteExplode(GrenadeProjectile g, Vector3 point, Vector3 normal)
    {
        if (g == null || !Ours.Remove(g.Pointer, out uint id) || !Sharing) return;
        float radius = 1f;
        try { radius = g._radius; } catch { }
        var b = new byte[37];
        Head(b, Exploded, id);
        Put(b, 9, point);
        Put(b, 21, normal);
        BitConverter.TryWriteBytes(b.AsSpan(33), radius);
        Plugin.Reliable.Send(MsgType.GrenadeShot, b);
    }

    /// <summary>Back in the pool without going off (sank in water, or the world closed).</summary>
    internal static void NoteRelease(GrenadeProjectile g)
    {
        if (g == null || !Ours.Remove(g.Pointer, out uint id) || !Sharing) return;
        var b = new byte[9];
        Head(b, Gone, id);
        Plugin.Reliable.Send(MsgType.GrenadeShot, b);
    }

    private static void Head(byte[] b, byte kind, uint id)
    {
        BitConverter.TryWriteBytes(b.AsSpan(0), Plugin.Reliable.Session);
        BitConverter.TryWriteBytes(b.AsSpan(4), id);
        b[8] = kind;
    }

    private static void Put(byte[] b, int at, Vector3 v)
    {
        BitConverter.TryWriteBytes(b.AsSpan(at), v.x);
        BitConverter.TryWriteBytes(b.AsSpan(at + 4), v.y);
        BitConverter.TryWriteBytes(b.AsSpan(at + 8), v.z);
    }

    private static Vector3 Get(byte[] b, int at) =>
        new(BitConverter.ToSingle(b, at), BitConverter.ToSingle(b, at + 4), BitConverter.ToSingle(b, at + 8));

    // ---- Others' grenades ------------------------------------------------------------------------------

    private static void OnShot(byte[] p)
    {
        if (p.Length < 9) return;
        uint who = BitConverter.ToUInt32(p, 0), id = BitConverter.ToUInt32(p, 4);
        if (who == Plugin.Reliable.Session) return;
        var key = (who, id);
        switch (p[8])
        {
            case Launched when p.Length >= 33:
            {
                var at = Get(p, 9);
                var v = Get(p, 21);
                bool bomb = (p[33] & 2) != 0;
                if (!float.IsFinite(at.x + at.y + at.z + v.x + v.y + v.z) || !Near(at)) return;
                if (Copies.Remove(key, out var old)) Drop(old);
                var c = Spawn(at, v, bomb);
                if (c != null) Copies[key] = c;
                break;
            }
            case Exploded when p.Length >= 37:
            {
                var point = Get(p, 9);
                var normal = Get(p, 21);
                float radius = BitConverter.ToSingle(p, 33);
                if (Copies.Remove(key, out var c)) Drop(c);
                if (!float.IsFinite(point.x + point.y + point.z + normal.x + normal.y + normal.z + radius) || !Near(point)) return;
                var w = Game.World;
                if (w == null) return;
                if (normal.sqrMagnitude < 0.01f) normal = Vector3.up;
                try { w.PlayExplosionVfx(point, normal.normalized, Mathf.Clamp(radius, 0.1f, 50f)); } catch { }
                break;
            }
            case Gone:
                if (Copies.Remove(key, out var g)) Drop(g);
                break;
        }
    }

    private static bool Near(Vector3 at)
    {
        var cam = Camera.main;
        return cam == null || (cam.transform.position - at).sqrMagnitude < MaxDistance * MaxDistance;
    }

    private static bool Alive(GrenadeProjectile g) => g != null && !g.WasCollected && g;

    /// <summary>The game's own grenade (or air strike bomb), from the tool that fires it.</summary>
    private static GrenadeProjectile Prefab(bool bomb)
    {
        int k = bomb ? 1 : 0;
        if (Alive(Prefabs[k])) return Prefabs[k];
        if (Peer.Now < _lookAgainAt) return null;
        try
        {
            foreach (var l in Resources.FindObjectsOfTypeAll<GrenadeLauncher>())
                if (l != null && Alive(l._projectilePrefab)) { Prefabs[0] = l._projectilePrefab; break; }
            foreach (var a in Resources.FindObjectsOfTypeAll<AirStrike>())
                if (a != null && Alive(a._bombPrefab)) { Prefabs[1] = a._bombPrefab; break; }
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Grenades: looking for the game's grenade: {e.Message}"); }
        if (Alive(Prefabs[k])) return Prefabs[k];
        _lookAgainAt = Peer.Now + 10;
        if (!_loggedNoPrefab)
        {
            _loggedNoPrefab = true;
            Plugin.Logger.LogInfo($"Grenades: no {(bomb ? "air strike bomb" : "grenade")} to copy here yet; other players' shots show only their explosions for now.");
        }
        return null;
    }

    private static Copy Spawn(Vector3 at, Vector3 v, bool bomb)
    {
        var pf = Prefab(bomb);
        if (pf == null) return null;
        var go = Object.Instantiate(pf.gameObject, at, v.sqrMagnitude > 0.01f ? Quaternion.LookRotation(v) : Quaternion.identity);
        go.name = "CarrotCoop grenade (other player)";
        var c = new Copy { Go = go, P = at, V = v, G = Physics.gravity };
        try
        {
            var gp = go.GetComponent<GrenadeProjectile>();
            if (gp != null)
            {
                try { if (gp._maximumLifetime > 0.1f) c.Life = Math.Min(MaxLife, gp._maximumLifetime + 0.5f); } catch { }
                Object.DestroyImmediate(gp);
            } // a picture only: no blast, no damage, no rocket jump
            foreach (var col in go.GetComponentsInChildren<Collider>(true)) col.enabled = false;
            var rb = go.GetComponent<Rigidbody>();
            if (rb != null)
            {
                if (!rb.useGravity) c.G = Vector3.zero;
                c.Drag = rb.linearDamping;
                rb.isKinematic = true;
                rb.detectCollisions = false;
            }
            foreach (var t in go.GetComponentsInChildren<TrailRenderer>(true)) { t.Clear(); t.emitting = true; }
            go.SetActive(true);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"Grenades: other player's shot: {e.Message}");
            Object.Destroy(go);
            return null;
        }
        if (!_loggedShow) { _loggedShow = true; Plugin.Logger.LogInfo("Grenades: showing another player's shot."); }
        return c;
    }

    private static void Drop(Copy c)
    {
        try { if (c.Go != null && !c.Go.WasCollected && c.Go) Object.Destroy(c.Go); } catch { }
    }

    /// <summary>Every frame: fly the copies along the arc they were fired on (as the game's physics would).</summary>
    public static void Tick()
    {
        if (Copies.Count == 0) return;
        if (!Sharing) { Clear(); return; }
        float dt = Time.deltaTime;
        List<(uint, uint)> done = null;
        foreach (var (k, c) in Copies)
        {
            c.Age += dt;
            if (c.Age > c.Life || c.Go == null || c.Go.WasCollected || !c.Go) { (done ??= new()).Add(k); continue; }
            c.V += c.G * dt;
            if (c.Drag > 0) c.V *= 1f / (1f + c.Drag * dt);
            c.P += c.V * dt;
            var tr = c.Go.transform;
            tr.position = c.P;
            if (c.V.sqrMagnitude > 0.01f) tr.rotation = Quaternion.LookRotation(c.V);
        }
        if (done != null) foreach (var k in done) { Drop(Copies[k]); Copies.Remove(k); }
    }

    /// <summary>Left the world or stopped playing together.</summary>
    public static void Clear()
    {
        foreach (var c in Copies.Values) Drop(c);
        Copies.Clear();
        Ours.Clear();
        Prefabs[0] = Prefabs[1] = null;
        _lookAgainAt = 0;
    }
}

[HarmonyPatch]
internal static class GrenadeFxPatches
{
    [HarmonyPostfix, HarmonyPatch(typeof(GrenadeProjectile), nameof(GrenadeProjectile.Launch))]
    private static void AfterLaunch(GrenadeProjectile __instance, Vector3 velocity, Tool pickupTool, bool isCluster)
    {
        try { GrenadeFx.NoteLaunch(__instance, velocity, isCluster, pickupTool != null && pickupTool.TryCast<AirStrike>() != null); } catch { }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(GrenadeProjectile), "Explode", typeof(Vector3), typeof(Vector3))]
    private static void BeforeExplode(GrenadeProjectile __instance, Vector3 point, Vector3 normal)
    {
        try { GrenadeFx.NoteExplode(__instance, point, normal); } catch { }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(GrenadeProjectile), "Release")]
    private static void BeforeRelease(GrenadeProjectile __instance)
    {
        try { GrenadeFx.NoteRelease(__instance); } catch { }
    }
}
