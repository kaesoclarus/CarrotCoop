using System;
using System.Collections.Generic;
using QuadrillionCarrots.AI;
using UnityEngine;

namespace CarrotCoop;

/// <summary>
/// How the host's robots look, so the puppets on joiners look the same as in single player. The robot's own code
/// (which only runs on the host) drives its animator, face, the boxes it holds, digging dust and sound, propeller
/// flight and the carrots in a collector; the host reads all that and sends it whenever it changes (and everything
/// every few seconds, for players who just joined). Joiners copy it onto their puppet. Looks only: what robots do
/// is still decided by the host alone.
/// </summary>
internal static class RobotLooks
{
    private const double SendEvery = 0.2, FullEvery = 5;
    private const int MaxPacket = 900;

    internal sealed class Look
    {
        public byte Expression;
        public byte Bits;          // 1 digging dust, 2 dig sound, 4 flying, 8 taking off; high 4 bits: box pickups so far
        public ushort Boxes;       // bit 0 the box in its hands, bit 1+ the boxes on its back
        public ushort Carrots;     // carrots in a collector
        public readonly List<(int Hash, float Value)> Params = new();
        public readonly List<float> Layers = new();
    }

    private sealed class Cache
    {
        public byte[] LastSent;
        public double SentAt;
    }

    // The game won't hand the mod an animator's parameter list (Il2Cpp interop can't make that array), so these are
    // the parameters the robot's own code sets (RobotAnimId), by robot type. Asking an animator for one it doesn't
    // have makes Unity complain every time, so each type only gets its own.
    private static (int Hash, AnimatorControllerParameterType Type)[] _carrier, _plucker, _collector;
    private static readonly Dictionary<int, AnimatorControllerParameterType> TypeOfHash = new();

    private static (int, AnimatorControllerParameterType)[] ParamsOf(Robot r)
    {
        if (_carrier == null)
        {
            const AnimatorControllerParameterType B = AnimatorControllerParameterType.Bool, F = AnimatorControllerParameterType.Float;
            _carrier = new[] { (RobotAnimId.IS_FIXED, B), (RobotAnimId.IS_SUPPORT_DOWN, B), (RobotAnimId.PICKUP_INDEX, F), (RobotAnimId.LOADING_SPEED, F) };
            _plucker = new[] { (RobotAnimId.IS_FIXED, B), (RobotAnimId.IS_DIGGING, B), (RobotAnimId.DIG_SPEED, F) };
            _collector = new[] { (RobotAnimId.IS_FIXED, B) };
            foreach (var list in new[] { _carrier, _plucker, _collector }) foreach (var (h, t) in list) TypeOfHash[h] = t;
        }
        return r.Type switch { RobotType.Carrier => _carrier, RobotType.Plucker => _plucker, _ => _collector };
    }

    // ---- Host: box pickups (a trigger, gone by the time we look, so caught as the game sets it) -----------------

    private static readonly Dictionary<IntPtr, (int Count, bool Was)> Pickups = new();

    /// <summary>Host, after each step of a robot's box pickup: did that step start the pickup animation?</summary>
    internal static void AfterPickupStep(Robot r)
    {
        if (r == null || Plugin.Net.Mode != NetMode.Host) return;
        var a = r.Animator;
        if (a == null || !a.isActiveAndEnabled) return;
        bool on = a.GetBool(RobotAnimId.PICKUP);
        Pickups.TryGetValue(r.Pointer, out var p);
        if (on && !p.Was) p.Count++;
        p.Was = on;
        Pickups[r.Pointer] = p;
    }

    private static readonly Dictionary<int, Cache> Host = new();
    private static double _nextSend, _nextFull;
    private static int _errors;

    public static void Register(ReliableChannel ch) => ch.On(MsgType.RobotLook, p =>
    {
        try { OnLook(p); } catch (Exception e) { if (_errors++ < 3) Plugin.Logger.LogWarning($"Robots: look: {e.Message}"); }
    });

    // ---- Host ------------------------------------------------------------------------------------------

    internal static void TickHost(IEnumerable<(int Id, Robot R)> robots)
    {
        double now = Peer.Now;
        if (now < _nextSend || Plugin.Net.Links.Count == 0) return;
        _nextSend = now + SendEvery;
        bool full = now >= _nextFull;
        if (full) _nextFull = now + FullEvery;
        var outBuf = new List<byte[]>();
        foreach (var (id, r) in robots)
        {
            byte[] rec;
            try { rec = Encode(id, r); } catch (Exception e) { if (_errors++ < 3) Plugin.Logger.LogWarning($"Robots: reading a robot's look: {e.Message}"); continue; }
            if (rec == null) continue;
            if (!Host.TryGetValue(id, out var c)) Host[id] = c = new Cache();
            if (!full && c.LastSent != null && Same(c.LastSent, rec)) continue;
            c.LastSent = rec;
            c.SentAt = now;
            outBuf.Add(rec);
        }
        if (outBuf.Count == 0) return;
        var packet = new List<byte>(MaxPacket);
        foreach (var rec in outBuf)
        {
            if (packet.Count > 0 && packet.Count + rec.Length > MaxPacket) { Plugin.Reliable.Send(MsgType.RobotLook, packet.ToArray()); packet.Clear(); }
            packet.AddRange(rec);
        }
        if (packet.Count > 0) Plugin.Reliable.Send(MsgType.RobotLook, packet.ToArray());
    }

    private static bool Same(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static byte[] Encode(int id, Robot r)
    {
        if (r == null || r.WasCollected || !r || !r.gameObject.activeInHierarchy) return null;
        var w = new List<byte>(96);
        void I32(int v) { w.AddRange(BitConverter.GetBytes(v)); }
        void F(float v) { w.AddRange(BitConverter.GetBytes((float)(Math.Round(v * 20) / 20))); } // small changes don't count as changes
        I32(id);
        w.Add((byte)(int)r._currentExpression);
        byte bits = 0;
        try { if (r.DigVfx != null && r.DigVfx.isPlaying) bits |= 1; } catch { }
        try { if (r._digPlaying) bits |= 2; } catch { }
        try { if (r._propellerFlying) bits |= 4; if (r._takingOff) bits |= 8; } catch { }
        if (Pickups.TryGetValue(r.Pointer, out var pk)) bits |= (byte)((pk.Count & 15) << 4);
        w.Add(bits);
        ushort boxes = 0;
        try
        {
            if (r.FakeInHandsBox != null && r.FakeInHandsBox.activeSelf) boxes |= 1;
            var fb = r.FakeBoxes;
            if (fb != null) for (int i = 0; i < fb.Length && i < 15; i++) if (fb[i] != null && fb[i].activeSelf) boxes |= (ushort)(1 << (i + 1));
        }
        catch { }
        w.AddRange(BitConverter.GetBytes(boxes));
        int carrots = 0;
        try { carrots = r.CollectedCarrotCount; } catch { }
        w.AddRange(BitConverter.GetBytes((ushort)Math.Clamp(carrots, 0, ushort.MaxValue)));
        var a = r.Animator;
        var ps = a != null && a.isActiveAndEnabled ? ParamsOf(r) : null;
        int n = ps != null ? ps.Length : 0;
        w.Add((byte)n);
        for (int i = 0; i < n; i++)
        {
            var (hash, type) = ps[i];
            float v = type == AnimatorControllerParameterType.Bool ? (a.GetBool(hash) ? 1f : 0f) : a.GetFloat(hash);
            I32(hash);
            F(v);
        }
        int layers = a != null && a.isActiveAndEnabled ? Math.Min(a.layerCount, 8) : 0;
        w.Add((byte)Math.Max(0, layers - 1));
        for (int i = 1; i < layers; i++) F(a.GetLayerWeight(i));
        return w.ToArray();
    }

    // ---- Joiner ----------------------------------------------------------------------------------------

    private static void OnLook(byte[] p)
    {
        if (!Robots.PuppetsHere) return;
        int at = 0;
        while (at + 11 <= p.Length)
        {
            int id = BitConverter.ToInt32(p, at); at += 4;
            var look = new Look { Expression = p[at], Bits = p[at + 1] };
            look.Boxes = BitConverter.ToUInt16(p, at + 2);
            look.Carrots = BitConverter.ToUInt16(p, at + 4);
            int n = p[at + 6];
            at += 7;
            if (at + n * 8 + 1 > p.Length) return;
            for (int i = 0; i < n; i++) { look.Params.Add((BitConverter.ToInt32(p, at), BitConverter.ToSingle(p, at + 4))); at += 8; }
            int layers = p[at++];
            if (at + layers * 4 > p.Length) return;
            for (int i = 0; i < layers; i++) { look.Layers.Add(BitConverter.ToSingle(p, at)); at += 4; }
            Robots.SetLook(id, look);
        }
    }

    /// <summary>Joiner, when a look arrives: what changes at once (face, boxes, carrots, dust, flight).</summary>
    internal static void ApplyNow(Robot r, Look look, Look was)
    {
        try
        {
            var expr = (RobotFaceExpression)look.Expression;
            if (r._currentExpression != expr) r.SetExpression(expr);
        }
        catch { }
        try
        {
            if (r.FakeInHandsBox != null && r.FakeInHandsBox.activeSelf != ((look.Boxes & 1) != 0)) r.FakeInHandsBox.SetActive((look.Boxes & 1) != 0);
            var fb = r.FakeBoxes;
            if (fb != null)
                for (int i = 0; i < fb.Length && i < 15; i++)
                {
                    bool on = (look.Boxes & (1 << (i + 1))) != 0;
                    if (fb[i] != null && fb[i].activeSelf != on) fb[i].SetActive(on);
                }
        }
        catch { }
        try { if (r.CollectedCarrotCount != look.Carrots) r.CollectedCarrotCount = look.Carrots; } catch { }
        try
        {
            var vfx = r.DigVfx;
            bool dust = (look.Bits & 1) != 0;
            if (vfx != null && vfx.isPlaying != dust) { if (dust) vfx.Play(); else vfx.Stop(); }
        }
        catch { }
        // Bools (and which box it reaches for) at once; speeds are eased every frame (ApplyFrame).
        var a = r.Animator;
        if (a == null || !a.isActiveAndEnabled) return;
        ParamsOf(r);
        foreach (var (hash, v) in look.Params)
        {
            try
            {
                var type = TypeOf(hash);
                if (type == AnimatorControllerParameterType.Bool) { bool b = v > 0.5f; if (a.GetBool(hash) != b) a.SetBool(hash, b); }
                else if (hash == RobotAnimId.PICKUP_INDEX) a.SetFloat(hash, v);
            }
            catch { }
        }
        // The host's robot reached for a box since the last look: the same animation here.
        if (was != null && (look.Bits >> 4) != (was.Bits >> 4) && r.Type == RobotType.Carrier)
            try { a.SetTrigger(RobotAnimId.PICKUP); } catch { }
    }

    /// <summary>Joiner, every frame: ease float parameters and layer weights towards the host's.</summary>
    internal static void ApplyFrame(Robot r, Look look)
    {
        try { r._digRequested = (look.Bits & 2) != 0; } catch { } // the dig sound plays while asked for, every frame
        var a = r.Animator;
        if (a == null || !a.isActiveAndEnabled) return;
        float dt = Time.deltaTime;
        foreach (var (hash, v) in look.Params)
            if (TypeOf(hash) == AnimatorControllerParameterType.Float && hash != RobotAnimId.PICKUP_INDEX) a.SetFloat(hash, v, 0.12f, dt);
        float k = 1f - Mathf.Exp(-10f * dt);
        for (int i = 0; i < look.Layers.Count && i + 1 < a.layerCount; i++)
            a.SetLayerWeight(i + 1, Mathf.Lerp(a.GetLayerWeight(i + 1), look.Layers[i], k));
    }

    /// <summary>A parameter the host sent: its type if it's one we know, else Trigger (left alone).</summary>
    private static AnimatorControllerParameterType TypeOf(int hash) =>
        TypeOfHash.TryGetValue(hash, out var t) ? t : AnimatorControllerParameterType.Trigger;

    internal static void Clear() { Host.Clear(); Pickups.Clear(); }
}

[HarmonyLib.HarmonyPatch]
internal static class RobotLookPatches
{
    // Each step of a robot's box pickup (a coroutine): the game fires the pickup animation in one of them.
    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(QuadrillionCarrots.AI.RobotStates.PickupBoxState._PickupRoutine_d__10), "MoveNext")]
    private static void AfterPickupStep(QuadrillionCarrots.AI.RobotStates.PickupBoxState._PickupRoutine_d__10 __instance)
    {
        try { RobotLooks.AfterPickupStep(__instance.__4__this?.Context); } catch { }
    }
}
