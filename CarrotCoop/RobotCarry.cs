using System;
using System.Collections.Generic;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityEngine;

namespace CarrotCoop;

/// <summary>
/// Robots carried by players. The host's game runs every robot, so when a joiner picks one up, the host's copy is picked
/// up too (with the game's own carry) and follows that player; when the joiner puts it down, the host puts it down there.
/// If the host can't let go of it (someone else has it), the joiner's hands are emptied again. A host carrying a robot
/// needs nothing: its position is streamed anyway.
/// </summary>
internal static class RobotCarry
{
    private static readonly Dictionary<int, (uint Session, Transform Hand)> Held = new(); // host: by robot id
    private static readonly Vector3 Offset = new(0, 1.0f, 1.0f);
    private static int _mine;           // joiner: the robot in our hands (0 = none)
    private static IntPtr _player;
    private static int _logBudget = 20;

    private static ReliableChannel Channel => Plugin.Reliable;

    public static void Register(Peer net, ReliableChannel ch)
    {
        ch.On(MsgType.RobotCarry, OnCarry);
        ch.On(MsgType.RobotPlace, OnPlace);
        ch.On(MsgType.RobotDeny, OnDeny);
        net.LinkRemoved += l => Drop(l.RemoteSession);
    }

    /// <summary>Host: is a joiner carrying this robot?</summary>
    public static bool HeldByJoiner(int id) => Held.ContainsKey(id);

    /// <summary>Joiner: is this robot in our own hands (so it mustn't follow the host's)?</summary>
    public static bool IsMine(int id) => _mine != 0 && _mine == id;

    public static void Tick(PlayerCharacter player)
    {
        if (_player != player.Pointer) { _player = player.Pointer; _mine = 0; Held.Clear(); }
        var inv = Economy.LocalInventory;
        if (inv == null) return;
        if (Plugin.Net.Mode == NetMode.Join) TickJoiner(inv);
        else if (Plugin.Net.Mode == NetMode.Host) TickHost();
    }

    private static void TickJoiner(Inventory inv)
    {
        var r = inv.CarriedRobot;
        int id = r != null && !r.WasCollected && r ? Robots.IdOf(r) : 0;
        if (id == _mine) return;
        if (_mine != 0 && Robots.Find(_mine) is { } put)
        {
            var t = put.transform;
            Channel.Send(MsgType.RobotPlace, CreatureWire.Encode("", unchecked((uint)_mine), t.position.x, t.position.y, t.position.z, t.eulerAngles.y));
            Robots.Placed(_mine);
        }
        _mine = id;
        if (id != 0) Channel.Send(MsgType.RobotCarry, CreatureWire.Encode("", unchecked((uint)id)));
    }

    private static void TickHost()
    {
        if (Held.Count == 0) return;
        // Carried by someone who is gone, or whose game restarted.
        foreach (var session in new HashSet<uint>(System.Linq.Enumerable.Select(Held.Values, h => h.Session)))
            if (!Plugin.Net.Links.Exists(l => l.RemoteSession == session)) Drop(session);
        foreach (var (id, h) in Held)
            if (h.Hand && Ghosts.TryPose(h.Session, out var p, out var rot))
                h.Hand.SetPositionAndRotation(p + rot * Offset, rot);
    }

    private static void OnCarry(byte[] p)
    {
        var from = Channel.From;
        if (Plugin.Net.Mode != NetMode.Host || from == null) return;
        int id = unchecked((int)CreatureWire.Decode(p).Value);
        var r = Robots.Find(id);
        bool ok = false;
        if (r != null && !Held.ContainsKey(id) && !r.IsCarried && r.IsPurchased)
        {
            var hand = new GameObject("CarrotCoop Robot Hand").transform;
            if (Ghosts.TryPose(from.RemoteSession, out var gp, out var gr)) hand.SetPositionAndRotation(gp + gr * Offset, gr);
            else hand.position = r.transform.position;
            ok = r.TryCarry(hand);
            if (ok) Held[id] = (from.RemoteSession, hand);
            else UnityEngine.Object.Destroy(hand.gameObject);
        }
        if (!ok) Channel.SendTo(from, MsgType.RobotDeny, p);
        if (_logBudget-- > 0) Plugin.Logger.LogInfo($"Robots: {Connection.NameOf(from.RemoteSession)} {(ok ? "picked one up" : "couldn't pick one up")}.");
    }

    private static void OnPlace(byte[] p)
    {
        var from = Channel.From;
        if (Plugin.Net.Mode != NetMode.Host || from == null) return;
        var m = CreatureWire.Decode(p);
        int id = unchecked((int)m.Value);
        if (!Held.TryGetValue(id, out var h) || h.Session != from.RemoteSession) return;
        Release(id, h, new Vector3(m.X, m.Y, m.Z), Quaternion.Euler(0, m.Yaw, 0));
    }

    private static void Drop(uint session)
    {
        foreach (var (id, h) in new Dictionary<int, (uint Session, Transform Hand)>(Held))
        {
            if (h.Session != session) continue;
            Held.Remove(id);
            Robots.Find(id)?.CancelCarry(); // back where it was picked up
            if (h.Hand) UnityEngine.Object.Destroy(h.Hand.gameObject);
        }
    }

    private static void Release(int id, (uint Session, Transform Hand) h, Vector3 pos, Quaternion rot)
    {
        Held.Remove(id);
        Robots.Find(id)?.ReleaseCarry(pos, rot, PlatformAt(pos));
        if (h.Hand) UnityEngine.Object.Destroy(h.Hand.gameObject);
    }

    /// <summary>The robot platform it was set down on, if any: what's under that spot, as the game's placement ray finds it.</summary>
    private static RobotPlatform PlatformAt(Vector3 pos)
    {
        try
        {
            foreach (var hit in Physics.RaycastAll(pos + Vector3.up, Vector3.down, 2f, ~0, QueryTriggerInteraction.Ignore))
            {
                var c = hit.collider;
                if (c == null) continue;
                var p = c.GetComponent<RobotPlatform>() ?? c.GetComponentInParent<RobotPlatform>();
                if (p != null && p.isActiveAndEnabled) return p;
            }
        }
        catch { }
        return null;
    }

    private static void OnDeny(byte[] p)
    {
        if (Plugin.Net.Mode != NetMode.Join) return;
        int id = unchecked((int)CreatureWire.Decode(p).Value);
        if (_mine != id) return;
        _mine = 0;
        var inv = Economy.LocalInventory;
        var r = inv?.CarriedRobot;
        if (r == null) return;
        r.CancelCarry();
        inv.CarriedRobot = null;
        Robots.Placed(id);
        Hud.Show("Someone else has that robot.");
    }
}
