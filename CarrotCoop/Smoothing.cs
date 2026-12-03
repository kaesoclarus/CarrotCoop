using System;

namespace CarrotCoop;

/// <summary>
/// How far in the past to show another player, so their movement stays smooth: just over one update interval on a
/// steady connection, more when packets arrive unevenly (jitter) or go missing. Works out jitter as how much later
/// than the quickest-ever packet each one arrives. Rises quickly when the connection gets worse, settles slowly.
/// No game code here.
/// </summary>
internal sealed class Smoothing
{
    public const double Min = 0.08, Max = 0.6;

    private double _minDelay = double.MaxValue; // smallest (arrival - send) seen: latency plus clock difference
    private double _jitter;                     // recent late arrivals, decaying
    private double _interval = 0.05;            // time between the sender's updates
    private double _lastSent = double.NaN, _lastArrival = double.NaN;
    private double _target = 0.1;

    /// <summary>The delay to show right now. Moves gently towards the target so playback doesn't jump.</summary>
    public double Delay { get; private set; } = 0.1;

    /// <summary>Our clock minus the sender's, plus the quickest latency seen.</summary>
    public double Offset => _minDelay == double.MaxValue ? 0 : _minDelay;

    public void Reset()
    {
        _minDelay = double.MaxValue; _jitter = 0; _interval = 0.05;
        _lastSent = _lastArrival = double.NaN; _target = Delay = 0.1;
    }

    /// <param name="sent">sender's clock</param>
    /// <param name="arrived">our clock</param>
    public void Add(double sent, double arrived)
    {
        double d = arrived - sent;
        if (d < _minDelay) _minDelay = d;
        else _minDelay += (d - _minDelay) * 0.002; // clocks drift a little; follow very slowly

        if (!double.IsNaN(_lastSent))
        {
            double gap = sent - _lastSent;
            if (gap > 0 && gap < 1) _interval += (gap - _interval) * 0.1;
            // Time since the last arrival without an update in between counts as lateness too (lost packets).
            double wait = arrived - _lastArrival;
            if (wait > _interval * 1.5 && wait < 2) _jitter = Math.Max(_jitter, wait - _interval);
        }
        _lastSent = sent; _lastArrival = arrived;

        double late = d - _minDelay;
        if (late > _jitter) _jitter = late;                       // worse: follow at once
        else _jitter += (late - _jitter) * 0.02;                  // better: ease off slowly
        _target = Math.Clamp(_interval * 1.5 + _jitter * 1.2, Min, Max);
    }

    /// <summary>Once per frame.</summary>
    public void Step(double dt)
    {
        double rate = _target > Delay ? 0.5 : 0.1; // seconds of delay per second: playback speeds or slows by 10-50%
        double step = rate * Math.Max(0, dt);
        Delay = Math.Abs(_target - Delay) <= step ? _target : Delay + Math.Sign(_target - Delay) * step;
    }
}
