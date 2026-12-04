using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

namespace CarrotCoop;

/// <summary>
/// How much of each frame CarrotCoop itself takes, per part, written to the log once a minute (and any single frame
/// where the mod took long enough to notice). So a slow PC's log ("Collect logs") shows whether it's the mod, and
/// which part.
/// </summary>
internal static class Perf
{
    private const double Every = 60;            // seconds between log lines
    private const double SlowFrameMs = 12;      // one frame of mod work this long gets its own line

    private sealed class Part { public double Total, Max; }

    private static readonly Dictionary<string, Part> Parts = new();
    private static readonly Stopwatch Watch = new();
    private static double _last, _frameMs, _nextLog;
    private static int _frames, _slowLogged;
    private static float _gameTime;

    /// <summary>The start of our per-frame work.</summary>
    public static void Begin()
    {
        Watch.Restart();
        _last = 0;
        _frameMs = 0;
    }

    /// <summary>The part named has just finished (time since the previous mark).</summary>
    public static void Mark(string name)
    {
        double t = Watch.Elapsed.TotalMilliseconds, ms = t - _last;
        _last = t;
        _frameMs += ms;
        if (!Parts.TryGetValue(name, out var p)) Parts[name] = p = new Part();
        p.Total += ms;
        if (ms > p.Max) p.Max = ms;
    }

    /// <summary>The end of our per-frame work.</summary>
    public static void End()
    {
        _frames++;
        _gameTime += Time.unscaledDeltaTime;
        if (_frameMs >= SlowFrameMs && _slowLogged < 20)
        {
            _slowLogged++;
            var worst = Parts.OrderByDescending(kv => kv.Value.Max).First();
            Plugin.Logger.LogInfo($"Perf: a frame took {_frameMs:0.0} ms of mod work (slowest part so far: {worst.Key}).");
        }
        double now = Peer.Now;
        if (_nextLog == 0) { _nextLog = now + Every; return; }
        if (now < _nextLog) return;
        _nextLog = now + Every;
        if (_frames > 0 && Parts.Count > 0)
        {
            double total = Parts.Values.Sum(p => p.Total);
            var top = Parts.OrderByDescending(kv => kv.Value.Total).Take(6)
                .Select(kv => $"{kv.Key} {kv.Value.Total / _frames:0.00} (max {kv.Value.Max:0.0})");
            Plugin.Logger.LogInfo($"Perf: game {_frames / Mathf.Max(_gameTime, 0.001f):0} fps; mod {total / _frames:0.00} ms a frame. " +
                                  $"By part, ms a frame: {string.Join(", ", top)}.");
        }
        Parts.Clear();
        _frames = 0;
        _gameTime = 0;
    }
}
