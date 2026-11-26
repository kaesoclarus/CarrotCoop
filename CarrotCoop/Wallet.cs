using System;
using System.Collections.Generic;

namespace CarrotCoop;

/// <summary>
/// Team-wallet arithmetic, separate from the game so it can be tested on its own (see <see cref="Economy"/> for how
/// it's used). Index = which counter (coins, keys, mandragoras).
/// </summary>
internal sealed class HostWallet
{
    /// <summary>Overspending from purchases made at the same moment, paid back from later earnings.</summary>
    public readonly double[] Debt;

    public HostWallet(int counters) => Debt = new double[counters];

    /// <summary>The host's own game changed a counter by <paramref name="d"/> and now shows <paramref name="cur"/>.
    /// Returns what it should show: earnings pay off debt first.</summary>
    public double Local(int i, double cur, double d)
    {
        if (d <= 0 || Debt[i] <= 0) return cur;
        double pay = Math.Min(d, Debt[i]);
        Debt[i] -= pay;
        return cur - pay;
    }

    /// <summary>A joiner changed a counter by <paramref name="d"/>. Returns the new team value (never below zero) and
    /// how much it was overspent by (now owed as debt).</summary>
    public double Remote(int i, double cur, double d, out double overspent)
    {
        overspent = 0;
        double v = cur + d;
        if (d > 0 && Debt[i] > 0)
        {
            double pay = Math.Min(d, Debt[i]);
            Debt[i] -= pay;
            v -= pay;
        }
        if (v < 0)
        {
            overspent = -v;
            Debt[i] += overspent;
            v = 0;
        }
        return v;
    }

    public void Clear() => Array.Clear(Debt);
}

internal sealed class JoinerWallet
{
    /// <summary>Local changes not sent yet.</summary>
    public readonly double[] Unsent;
    /// <summary>Sent to the host (by message id), not yet confirmed as applied.</summary>
    public readonly List<(uint Id, double[] D)> Sent = new();

    public JoinerWallet(int counters) => Unsent = new double[counters];

    public void Local(int i, double d) => Unsent[i] += d;

    public bool HasUnsent
    {
        get { foreach (var u in Unsent) if (Math.Abs(u) > 1e-4) return true; return false; }
    }

    /// <summary>Take the unsent changes to send them; call <see cref="MarkSent"/> with the message id.</summary>
    public double[] TakeUnsent()
    {
        var d = (double[])Unsent.Clone();
        Array.Clear(Unsent);
        return d;
    }

    public void MarkSent(uint id, double[] d) => Sent.Add((id, d));

    /// <summary>The host's team wallet arrived, including our messages up to <paramref name="appliedUpTo"/>.
    /// Returns what our game should show: the host's values plus our changes the host hasn't applied yet.</summary>
    public double[] OnSync(IReadOnlyList<double> host, uint appliedUpTo)
    {
        Sent.RemoveAll(e => e.Id <= appliedUpTo);
        var v = new double[Unsent.Length];
        for (int i = 0; i < v.Length; i++)
        {
            double x = host[i] + Unsent[i];
            foreach (var e in Sent) x += e.D[i];
            v[i] = Math.Max(0, x);
        }
        return v;
    }

    public void Clear()
    {
        Array.Clear(Unsent);
        Sent.Clear();
    }
}
