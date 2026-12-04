using System;
using QuadrillionCarrots;
using UnityEngine;

namespace CarrotCoop;

/// <summary>
/// A player who joins starts where the host is standing (right beside them, facing the same way), not wherever
/// their own save left them. Done once per world, as soon as the host's progress has arrived and the host's position
/// is known.
/// </summary>
internal static class JoinSpot
{
    internal static bool Enabled = true;
    private const float Beside = 1.0f;     // metres to the host's right, so we don't stand inside them
    private const double GiveUpAfter = 30;

    private static IntPtr _world;
    private static bool _done;
    private static double _waitingSince;

    public static void Tick(PlayerCharacter player)
    {
        var world = Game.World;
        var ptr = world != null ? world.Pointer : IntPtr.Zero;
        if (ptr != _world) { _world = ptr; _done = false; _waitingSince = 0; }
        var net = Plugin.Net;
        if (!Enabled || _done || net.Mode != NetMode.Join || !Economy.GotSnapshot) return;

        double now = Peer.Now;
        if (_waitingSince == 0) _waitingSince = now;
        if (now - _waitingSince > GiveUpAfter) { _done = true; Plugin.Logger.LogInfo("Join spot: never saw where the host is; staying put."); return; }

        uint host = 0;
        foreach (var l in net.Links) if (l.RemoteSession != 0) { host = l.RemoteSession; break; }
        if (host == 0 || !Ghosts.TryPose(host, out var pos, out var rot)) return;

        _done = true;
        var yaw = Quaternion.Euler(0, rot.eulerAngles.y, 0);
        var spot = pos + yaw * Vector3.right * Beside;
        // Down onto the ground there (the host might be mid-jump).
        if (Physics.Raycast(spot + Vector3.up * 2f, Vector3.down, out var hit, 6f, ~0, QueryTriggerInteraction.Ignore))
            spot = hit.point.y - pos.y < 1.5f ? hit.point : pos; // not up on a roof or a tree
        else spot = pos;
        try
        {
            player.Teleport(spot, yaw);
            Plugin.Logger.LogInfo($"Join spot: moved next to {Connection.NameOf(host)} at {spot}.");
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Join spot: couldn't move next to the host: {e.Message}"); }
    }
}
