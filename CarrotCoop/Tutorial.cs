using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using QuadrillionCarrots;

namespace CarrotCoop;

/// <summary>
/// Tutorial steps, shared as you go: what one player does towards an objective (collect carrots, sell them, buy an
/// upgrade, visit a place, pick up a key...) counts in everyone's tutorial, as if they'd done it too.
///
/// The game records every objective through TutorialService.Record(condition, amount, location). Those calls are
/// collected, sent twice a second and recorded the same way in the other games, while their tutorial is running.
/// Left out: what already happens in every game through sync (a field completing, a gate unlocking) and standing up
/// in the intro (yours alone). A finished tutorial is shared by <see cref="WorldParts"/>.
/// </summary>
internal static class Tutorial
{
    private const double SendEvery = 0.5;

    private static readonly Dictionary<(TutorialCondition, string), int> Pending = new();
    private static bool _applying, _stopped;
    private static double _nextSend, _nextCatchUp;
    private static IntPtr _caughtUpStep;
    private static int _logBudget = 20;

    private static ReliableChannel Channel => Plugin.Reliable;
    private static bool Connected => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Plugin.Net.Links.Count > 0;

    public static void Register(ReliableChannel ch) => ch.On(MsgType.TutorialRecord, p => { if (!_stopped) OnRecord(p); });

    public static void Stop() => _stopped = true;

    private static bool Shared(TutorialCondition c) =>
        c is not (TutorialCondition.FieldCompleted or TutorialCondition.GateUnlocked or TutorialCondition.StoodUp);

    private static bool Running()
    {
        var t = Game.World?.Tutorial;
        return t != null && t.CurrentStep != null;
    }

    /// <summary>The game recorded something (Harmony postfix).</summary>
    internal static void Recorded(TutorialCondition c, int amount, string location)
    {
        if (_applying || _stopped || amount <= 0 || !Shared(c) || !Connected || !Running()) return;
        var key = (c, location ?? "");
        Pending[key] = (Pending.TryGetValue(key, out var n) ? n : 0) + amount;
    }

    public static void Tick()
    {
        if (!_stopped && Peer.Now >= _nextCatchUp)
        {
            _nextCatchUp = Peer.Now + 1;
            try { CatchUp(); } catch (Exception e) { if (_logBudget-- > 0) Plugin.Logger.LogWarning($"Tutorial: {e.Message}"); }
        }
        if (_stopped || Pending.Count == 0 || Peer.Now < _nextSend) return;
        _nextSend = Peer.Now + SendEvery;
        if (!Connected) { Pending.Clear(); return; }
        Channel.Send(MsgType.TutorialRecord, Encode(Pending));
        Pending.Clear();
    }

    /// <summary>
    /// "Pick up the key": if a teammate already took that key (so it's gone here too) before our tutorial got to the
    /// step, nobody can pick it up any more. Count it done, as it would have been if they'd taken it just now.
    /// </summary>
    private static void CatchUp()
    {
        if (!Connected || !Running()) return;
        var t = Game.World.Tutorial;
        var step = t.CurrentStep;
        if (step == null || step.Pointer == _caughtUpStep) return;
        bool done = false;
        string loc = null;
        if (step.Condition == TutorialCondition.FieldKeyCollected)
        {
            var pillar = t._sequence?.FirstField?._key;
            done = pillar != null && pillar._isCollected;
        }
        else if (step.Condition == TutorialCondition.LocationKeyCollected && !string.IsNullOrEmpty(step.LocationId))
        {
            loc = step.LocationId;
            var locations = t._locations;
            if (locations != null)
                foreach (var l in locations)
                {
                    if (l == null || l.Id != loc) continue;
                    foreach (var at in WorldExtras.TakenByOthers) if (l.Contains(at)) { done = true; break; }
                    if (done) break;
                }
        }
        if (!done) return;
        _caughtUpStep = step.Pointer;
        _applying = true;
        try { t.Record(step.Condition, 1, loc); }
        finally { _applying = false; }
        Plugin.Logger.LogInfo($"Tutorial: \"{step.Id}\" done, a teammate already took that key.");
    }

    private static void OnRecord(byte[] p)
    {
        if (!Running()) return; // ours is over (or not started): nothing to count
        var tutorial = Game.World.Tutorial;
        _applying = true;
        try
        {
            foreach (var ((c, loc), n) in Decode(p))
            {
                if (!Shared(c)) continue;
                tutorial.Record(c, n, loc.Length == 0 ? null : loc);
            }
        }
        finally { _applying = false; }
        if (_logBudget-- > 0) Plugin.Logger.LogInfo("Tutorial: counted another player's progress.");
    }

    internal static byte[] Encode(Dictionary<(TutorialCondition, string), int> d)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((ushort)d.Count);
        foreach (var ((c, loc), n) in d) { w.Write((byte)c); w.Write(loc); w.Write(n); }
        return ms.ToArray();
    }

    internal static List<((TutorialCondition, string), int)> Decode(byte[] p)
    {
        var list = new List<((TutorialCondition, string), int)>();
        using var r = new BinaryReader(new MemoryStream(p));
        int count = r.ReadUInt16();
        for (int i = 0; i < count; i++)
        {
            var c = (TutorialCondition)r.ReadByte();
            var loc = r.ReadString();
            int n = r.ReadInt32();
            if (n > 0 && n < 1_000_000 && Enum.IsDefined(typeof(TutorialCondition), c)) list.Add(((c, loc), n));
        }
        return list;
    }
}

[HarmonyPatch]
internal static class TutorialPatches
{
    private static int _errors;

    [HarmonyPostfix, HarmonyPatch(typeof(TutorialService), nameof(TutorialService.Record))]
    private static void AfterRecord(TutorialCondition condition, int amount, string locationId)
    {
        try { Tutorial.Recorded(condition, amount, locationId); }
        catch (Exception e) { if (_errors++ < 3) Plugin.Logger.LogError($"Tutorial sharing: {e}"); }
    }
}
