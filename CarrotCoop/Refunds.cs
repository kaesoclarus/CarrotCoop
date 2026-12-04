using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace CarrotCoop;

/// <summary>
/// Carrots this player has to give back: they took one another player had first (the host decided). Taken out of the
/// inventory; if it doesn't hold enough right then (already sold, boxed, sucked into a sell point), the rest is owed
/// and comes out of the next carrots picked up, so a duplicate never stays just because the timing was bad.
/// </summary>
internal static class Refunds
{
    private const int MaxOwed = 500;
    private const double LogEvery = 60;

    private static int _owed, _paid, _total;
    private static double _nextLog;

    public static int Owed => _owed;

    public static void Owe(int n)
    {
        if (n <= 0) return;
        _owed = Math.Min(MaxOwed, _owed + n);
        _total += n;
    }

    /// <summary>Every frame while together.</summary>
    public static void Tick(bool together)
    {
        if (!together) { _owed = 0; return; }
        if (_owed > 0)
        {
            var inv = Economy.LocalInventory;
            if (inv != null)
            {
                int took = 0;
                try { took = inv.RemoveCarrots(_owed, out Il2CppStructArray<int> _); } catch { }
                if (took > 0)
                {
                    took = Math.Min(took, _owed);
                    _owed -= took;
                    _paid += took;
                }
            }
        }
        if (_total > 0 && Peer.Now >= _nextLog)
        {
            _nextLog = Peer.Now + LogEvery;
            Plugin.Logger.LogInfo($"Carrots given back (taken by two players at once): {_paid} of {_total}" +
                                  (_owed > 0 ? $", {_owed} still owed (from the next ones picked up)." : "."));
        }
    }
}
