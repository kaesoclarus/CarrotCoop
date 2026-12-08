using System;
using System.Collections.Generic;
using QuadrillionCarrots;
using UnityEngine;
using Chunk = QuadrillionCarrots.CarrotManagerBurst.Chunk;

namespace CarrotCoop;

/// <summary>
/// A carrot another player pulled flies into their figure here, the way ours fly into us: the game's own pickup
/// animation (CarrotPickupBatch, with the curve and end size of the tool they hold), aimed at their figure.
/// Purely a picture: the carrot was already taken out of our field by harvest sync (only the pick the host accepted
/// reaches us, so a carrot two players went for still shows once), and our batch has no arrival callback, so nothing
/// lands in our inventory and no pickup sound plays for someone else's carrot.
/// </summary>
internal static class PullFx
{
    private const float MaxPullerDistance = 40f;  // farther from the puller than this: a robot's or a remote tool's, no flight
    private const float MaxViewDistance = 150f;   // we wouldn't see it anyway
    private const int PerSecond = 250;            // a big rake pull or a full vacuum is fine; a flood isn't
    private static readonly Vector3 TargetOffset = new(0f, 1.1f, 0f); // about where carrots reach a player's body

    private static CarrotPickupBatch _batch;
    private static IntPtr _world;
    private static readonly Dictionary<uint, GameObject> Targets = new();
    private static int _budget = PerSecond, _played, _errors;
    private static double _budgetAt, _logAt;
    private static bool _stopped;

    // Where our own game just started a carrot flying into our player (the game's pickup animation: only carrots going
    // into our inventory, not ones knocked loose, nor a robot's). A carrot reported as collected near one of these
    // was picked by us, so the others show it flying into our figure.
    private static readonly List<(Vector3 Pos, double T)> Picks = new();
    private const double PickMemory = 1.5;

    /// <summary>From the patch on the game's pickup animation (the local player's tools).</summary>
    public static void NotePick(Vector3 pos)
    {
        double now = Peer.Now;
        if (Picks.Count > 400 || (Picks.Count > 0 && now - Picks[0].T > PickMemory)) Picks.RemoveAll(p => now - p.T > PickMemory);
        if (Picks.Count < 400) Picks.Add((pos, now));
    }

    /// <summary>Did our player just pick a carrot here (within radius, horizontally)?</summary>
    public static bool PickedHere(Vector3 pos, float radius)
    {
        double now = Peer.Now;
        float r2 = radius * radius;
        for (int i = Picks.Count - 1; i >= 0; i--)
        {
            var p = Picks[i];
            if (now - p.T > PickMemory) break;
            float dx = p.Pos.x - pos.x, dz = p.Pos.z - pos.z;
            if (dx * dx + dz * dz <= r2 && Math.Abs(p.Pos.y - pos.y) < 3f) return true;
        }
        return false;
    }

    public static bool IsOurs(CarrotPickupBatch b) => _batch != null && b != null && b.Pointer == _batch.Pointer;

    public static void Tick()
    {
        if (_stopped) return;
        try
        {
            var w = Game.World;
            var ptr = w != null ? w.Pointer : IntPtr.Zero;
            if (ptr != _world) { Reset(); _world = ptr; }
            if (_batch == null) return;
            _batch.Update(Time.deltaTime, true);
            if (_played > 0 && Peer.Now >= _logAt)
            {
                _logAt = Peer.Now + 120;
                Plugin.Logger.LogInfo($"Pull animations: {_played} carrot(s) flew to other players so far.");
            }
        }
        catch (Exception e) { Fail(e); }
    }

    /// <summary>Just before harvest sync takes a carrot another player pulled out of our field.</summary>
    public static void Play(CarrotManagerBurst m, Chunk chunk, int index, uint session)
    {
        if (_stopped || session == 0 || session == Plugin.Net.LocalSession) return;
        try
        {
            if (!HarvestSync.MatrixAt(chunk, index, out var mx)) return;
            Fly(m, new Vector3(mx.m03, mx.m13, mx.m23), mx.rotation, mx.lossyScale, HarvestSync.FieldIdAt(chunk, index), session);
        }
        catch (Exception e) { Fail(e); }
    }

    /// <summary>A carrot at this pose flies into that player's figure (if it's near them and we could see it).</summary>
    public static void Fly(CarrotManagerBurst m, Vector3 pos, Quaternion rot, Vector3 scale, int fieldId, uint session)
    {
        if (_stopped || session == 0 || session == Plugin.Net.LocalSession || m == null) return;
        try
        {
            if (Peer.Now >= _budgetAt) { _budgetAt = Peer.Now + 1; _budget = PerSecond; }
            if (_budget <= 0) return;
            var root = Ghosts.RootOf(session);
            if (root == null) return;
            if ((root.position - pos).sqrMagnitude > MaxPullerDistance * MaxPullerDistance * 1.5f) return; // not theirs, or stale
            var cam = Camera.main;
            if (cam != null && (cam.transform.position - pos).sqrMagnitude > MaxViewDistance * MaxViewDistance) return;

            var stats = StatsFor(session);
            if (stats == null || stats.CollectionAnimation == null) return;
            var target = TargetOf(session, root);
            var profile = m.SelectedLodProfile;
            if (target == null || profile == null) return;

            _batch ??= new CarrotPickupBatch(null);
            if (scale.sqrMagnitude < 1e-6f) scale = Vector3.one;
            _batch.Add(profile, m._terrain, pos, rot, scale, fieldId, target, stats.CollectionAnimation, stats.CollectScale);
            _budget--;
            _played++;
        }
        catch (Exception e) { Fail(e); }
    }

    /// <summary>The animation of the tool they hold (our copy of it), else bare hands'.</summary>
    private static ToolStats StatsFor(uint session)
    {
        var type = Plugin.SocialEnabled ? Social.ToolOf(session) : ToolType.Hands;
        var tool = Unlocks.ToolOf(type) ?? Unlocks.ToolOf(ToolType.Hands) ?? Unlocks.CurrentTool();
        return tool != null ? tool.Stats : null;
    }

    private static Transform TargetOf(uint session, Transform root)
    {
        if (!Targets.TryGetValue(session, out var go) || go == null || go.WasCollected || go.transform.parent != root)
        {
            if (go != null && !go.WasCollected) UnityEngine.Object.Destroy(go);
            go = new GameObject("CarrotCoop pull target");
            go.transform.SetParent(root, false);
            go.transform.localPosition = TargetOffset;
            Targets[session] = go;
        }
        return go.transform;
    }

    private static void Reset()
    {
        try { _batch?.Dispose(); } catch { }
        _batch = null;
        foreach (var go in Targets.Values)
            try { if (go != null && !go.WasCollected) UnityEngine.Object.Destroy(go); } catch { }
        Targets.Clear();
        Picks.Clear();
    }

    private static void Fail(Exception e)
    {
        if (_errors++ < 3) Plugin.Logger.LogWarning($"Pull animation: {e.Message}");
        if (_errors > 20)
        {
            _stopped = true;
            Reset();
            Plugin.Logger.LogWarning("Pull animations for other players stopped after repeated errors (carrots still sync).");
        }
    }
}

/// <summary>Our own game's pickup animation (a carrot flying into our player): remember where, see PullFx.</summary>
internal static class PullFxPatch
{
    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(CarrotPickupBatch), nameof(CarrotPickupBatch.Add),
        new[] { typeof(CarrotLodProfile), typeof(Terrain), typeof(Vector3), typeof(Quaternion), typeof(Vector3), typeof(int),
                typeof(Tool), typeof(CarrotCollectionAnimationSettings) })]
    private static void AfterAdd(CarrotPickupBatch __instance, Vector3 position)
    {
        try { if (!PullFx.IsOurs(__instance)) PullFx.NotePick(position); } catch { }
    }
}
