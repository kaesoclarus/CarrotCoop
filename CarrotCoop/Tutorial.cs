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
///
/// The host's tutorial is the team's: the host also sends its whole progress (the game's TutorialProgress: how far
/// each step is, the gates it opened, the intro and skip flags), when it changes and when someone joins. A joiner
/// takes it as is the first time (whatever their own world's tutorial was at), and from then on keeps up with it, so
/// everyone is on the host's step.
/// </summary>
internal static class Tutorial
{
    private const double SendEvery = 0.5;

    private static readonly Dictionary<(TutorialCondition, string), int> Pending = new();
    private static bool _applying, _stopped;
    private static double _nextSend, _nextCatchUp;
    private static IntPtr _caughtUpStep;
    private static int _logBudget = 20;

    private const double StateEvery = 1, StateResend = 5;
    private static byte[] _lastState;
    private static double _nextState, _stateSentAt;
    private static int _lastLinks;
    private static bool _linked;        // joiner: we've taken the host's progress since joining
    private static IntPtr _linkedTo;    // the tutorial that was for

    private static ReliableChannel Channel => Plugin.Reliable;
    private static bool Connected => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Plugin.Net.Links.Count > 0;

    public static void Register(ReliableChannel ch)
    {
        ch.On(MsgType.TutorialRecord, p => { if (!_stopped) OnRecord(p); });
        ch.On(MsgType.TutorialState, p => { if (!_stopped) OnState(p); });
    }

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
        if (!_stopped)
            try { TickState(); } catch (Exception e) { if (_logBudget-- > 0) Plugin.Logger.LogWarning($"Tutorial (host's progress): {e.Message}"); }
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
        if (Plugin.Net.Mode == NetMode.Join && _linked) return; // the host's progress has it (counting both would count it twice)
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

    // ---- The host's whole progress -----------------------------------------------------------------

    private static TutorialProgress Progress() => Game.World?.Tutorial?._run?._progress;

    private static void TickState()
    {
        if (!Connected) { _linked = false; _lastState = null; _lastLinks = 0; return; }
        if (Plugin.Net.Mode != NetMode.Host || Peer.Now < _nextState) return;
        _nextState = Peer.Now + StateEvery;
        var pr = Progress();
        if (pr == null) return;
        var state = EncodeState(pr);
        int links = Plugin.Net.Links.Count;
        bool changed = _lastState == null || !state.AsSpan().SequenceEqual(_lastState);
        if (!changed && links <= _lastLinks && Peer.Now < _stateSentAt + StateResend) { _lastLinks = links; return; }
        _lastState = state;
        _lastLinks = links;
        _stateSentAt = Peer.Now;
        Channel.Send(MsgType.TutorialState, state);
    }

    private static void OnState(byte[] p)
    {
        if (Plugin.Net.Mode != NetMode.Join) return;
        var t = Game.World?.Tutorial;
        var pr = Progress();
        if (t == null || pr == null) return;
        var s = DecodeState(p);
        if (_linkedTo != t.Pointer) { _linked = false; _linkedTo = t.Pointer; }
        bool first = !_linked;
        var before = t.CurrentStep?.Id;

        pr.Counts ??= new Il2CppSystem.Collections.Generic.Dictionary<string, int>();
        if (first)
        {
            // Exactly the host's: what our own world's tutorial was at doesn't count while we're in theirs.
            pr.Counts.Clear();
            pr.UnlockedGateIds?.Clear();
            pr.Skipped = s.Skipped;
            pr.IntroCompleted = s.Intro;
        }
        else
        {
            if (s.Skipped) pr.Skipped = true;
            if (s.Intro) pr.IntroCompleted = true;
        }
        foreach (var (id, n) in s.Counts)
        {
            // After the first time, never below what we have: our own progress may be on its way to the host.
            if (!first && pr.Counts.TryGetValue(id, out var have) && have >= n) continue;
            pr.Counts[id] = n;
        }
        if (s.Gates.Count > 0)
        {
            pr.UnlockedGateIds ??= new Il2CppSystem.Collections.Generic.HashSet<string>();
            foreach (var g in s.Gates) pr.UnlockedGateIds.Add(g);
        }
        _linked = true;

        var after = t.CurrentStep?.Id;
        if (first || before != after)
            Plugin.Logger.LogInfo(first
                ? $"Tutorial: took the host's progress (now at \"{after ?? "done"}\"; was \"{before ?? "done"}\")."
                : $"Tutorial: the host is on \"{after ?? "done"}\" now.");
    }

    internal sealed class State
    {
        public bool Intro, Skipped;
        public readonly List<(string, int)> Counts = new();
        public readonly List<string> Gates = new();
    }

    private static byte[] EncodeState(TutorialProgress pr)
    {
        var s = new State { Intro = pr.IntroCompleted, Skipped = pr.Skipped };
        if (pr.Counts != null) foreach (var kv in pr.Counts) if (kv.Key != null) s.Counts.Add((kv.Key, kv.Value));
        if (pr.UnlockedGateIds != null) foreach (var g in pr.UnlockedGateIds) if (g != null) s.Gates.Add(g);
        s.Counts.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        s.Gates.Sort(string.CompareOrdinal);
        return EncodeState(s);
    }

    internal static byte[] EncodeState(State s)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((byte)1); // format
        w.Write(s.Intro);
        w.Write(s.Skipped);
        w.Write((ushort)s.Counts.Count);
        foreach (var (id, n) in s.Counts) { w.Write(id); w.Write(n); }
        w.Write((ushort)s.Gates.Count);
        foreach (var g in s.Gates) w.Write(g);
        return ms.ToArray();
    }

    internal static State DecodeState(byte[] p)
    {
        var s = new State();
        using var r = new BinaryReader(new MemoryStream(p));
        if (r.ReadByte() != 1) return s;
        s.Intro = r.ReadBoolean();
        s.Skipped = r.ReadBoolean();
        int n = r.ReadUInt16();
        for (int i = 0; i < n; i++)
        {
            var id = r.ReadString();
            int c = r.ReadInt32();
            if (id.Length > 0 && c >= 0 && c < 1_000_000) s.Counts.Add((id, c));
        }
        n = r.ReadUInt16();
        for (int i = 0; i < n; i++) { var g = r.ReadString(); if (g.Length > 0) s.Gates.Add(g); }
        return s;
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
