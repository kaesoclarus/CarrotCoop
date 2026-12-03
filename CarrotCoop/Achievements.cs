using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using QuadrillionCarrots;

namespace CarrotCoop;

/// <summary>
/// Steam achievements, shared: when the game gives anyone an achievement (dunking a box, opening a chest, reaching the
/// maze centre...), everyone playing gets it too, through their own game's achievement service (so their own Steam
/// account is credited, the way the game does it). Progress counts too: rake hits add up across players.
/// A player who arrives late gets the ones earned so far this session.
/// Achievements that come from the world's state (every field complete, all tools, fully upgraded) already follow from
/// the shared world.
/// </summary>
internal static class Achievements
{
    private const byte KindUnlock = 1, KindRakeHit = 2;

    private static readonly HashSet<string> Earned = new(); // this session, by anyone
    private static readonly List<(byte Kind, string Uid)> Waiting = new();
    [ThreadStatic] private static bool _applying;
    private static int _shared, _received;

    private static ReliableChannel Channel => Plugin.Reliable;
    private static bool Together => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Plugin.Net.Links.Count > 0;

    public static void Register(Peer net, ReliableChannel ch)
    {
        ch.On(MsgType.Achievement, OnMessage);
        net.LinkSessionChanged += (l, _) =>
        {
            foreach (var uid in Earned) Channel.SendTo(l, MsgType.Achievement, Encode(KindUnlock, uid));
        };
    }

    private static byte[] Encode(byte kind, string uid)
    {
        var t = Encoding.UTF8.GetBytes(uid ?? "");
        var b = new byte[1 + t.Length];
        b[0] = kind;
        t.CopyTo(b, 1);
        return b;
    }

    // ---- Ours ----------------------------------------------------------------------------------------

    internal static void OnLocalUnlock(string uid)
    {
        // Only what's earned while playing together is shared; each one goes out once (the game asks again and again).
        if (_applying || string.IsNullOrEmpty(uid) || !Together || !Earned.Add(uid)) return;
        Channel.Send(MsgType.Achievement, Encode(KindUnlock, uid));
        if (_shared++ < 30) Plugin.Logger.LogInfo($"Achievement shared: {uid}");
    }

    internal static void OnLocalRakeHit()
    {
        if (_applying || !Together) return;
        Channel.Send(MsgType.Achievement, Encode(KindRakeHit, ""));
    }

    // ---- Theirs --------------------------------------------------------------------------------------

    private static void OnMessage(byte[] p)
    {
        if (p == null || p.Length < 1 || p.Length > 200) return;
        string uid = Encoding.UTF8.GetString(p, 1, p.Length - 1);
        if (p[0] == KindUnlock && (uid.Length == 0 || !Earned.Add(uid))) return; // already have it
        if (Waiting.Count < 500) Waiting.Add((p[0], uid));
    }

    /// <summary>Every frame (player update): give ourselves what the others got, once the world is up.</summary>
    public static void Tick()
    {
        if (Waiting.Count == 0) return;
        var service = Game.Achievements;
        if (service == null) return;
        foreach (var (kind, uid) in Waiting.ToArray())
        {
            _applying = true;
            try
            {
                if (kind == KindUnlock)
                {
                    service.Unlock(uid);
                    if (_received++ < 30) Plugin.Logger.LogInfo($"Achievement from another player: {uid}");
                }
                else if (kind == KindRakeHit) service.RecordRakeHit();
            }
            catch (Exception e) { Plugin.Logger.LogWarning($"Couldn't give achievement {uid}: {e.Message}"); }
            finally { _applying = false; }
        }
        Waiting.Clear();
    }
}

[HarmonyPatch]
internal static class AchievementPatches
{
    [HarmonyPostfix, HarmonyPatch(typeof(AchievementService), nameof(AchievementService.Unlock))]
    private static void AfterUnlock(string uid)
    {
        try { Achievements.OnLocalUnlock(uid); } catch { }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(AchievementService), nameof(AchievementService.RecordRakeHit))]
    private static void AfterRakeHit()
    {
        try { Achievements.OnLocalRakeHit(); } catch { }
    }
}
