using System;
using QuadrillionCarrots;
using QuadrillionCarrots.Upgrades;

namespace CarrotCoop;

/// <summary>
/// Which upgrade groups the sell points offer. Some only show once the world's first sell point was bought, others once
/// someone drank from a fountain: the game keeps both as flags in each player's world save, set by the purchase or the
/// drink in that player's own game. A joiner gets the host's sell points opened (not bought), so without this their
/// sell points never offer those groups. Every player reports its flags; the host keeps the team's (any player's) and
/// passes them to everyone, including whoever joins later; each game sets its own flags the way the game would.
/// </summary>
internal static class UpgradeGroups
{
    private const byte SellPoint = 1, Fountain = 2;
    private const double PollEvery = 1, ResendEvery = 30;

    private static byte _team, _sent;
    private static int _links;
    private static double _nextPoll, _resendAt;
    private static IntPtr _world;
    private static bool _stopped;

    private static bool Connected => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Plugin.Net.Links.Count > 0;

    public static void Register(ReliableChannel ch) => ch.On(MsgType.UpgradeGroups, OnFlags);

    private static WorldSave Save()
    {
        try { return Game.Save?.World?.Value; } catch { return null; }
    }

    private static byte Own(WorldSave s) =>
        (byte)((s.HasPurchasedSellPoint ? SellPoint : 0) | (s.HasDrunkFromFountain ? Fountain : 0));

    /// <summary>Every frame from Economy.Tick.</summary>
    public static void Tick(double now)
    {
        if (_stopped) return;
        var w = Game.World;
        var ptr = w != null ? w.Pointer : IntPtr.Zero;
        if (ptr != _world) { _world = ptr; _team = 0; _sent = 0; _links = 0; }
        if (!Connected) { _sent = 0; _links = 0; return; }
        if (now < _nextPoll) return;
        _nextPoll = now + PollEvery;
        try
        {
            var s = Save();
            if (s == null || w == null || !w.IsLoaded) return;
            byte own = Own(s);
            if (Plugin.Net.Mode == NetMode.Host)
            {
                _team |= own;
                Apply(s);
                int links = Plugin.Net.Links.Count;
                if (_team != _sent || links > _links || now >= _resendAt)
                {
                    _sent = _team; _links = links; _resendAt = now + ResendEvery;
                    if (_team != 0) Plugin.Reliable.Send(MsgType.UpgradeGroups, new[] { _team });
                }
            }
            else if ((own & ~_sent) != 0)
            {
                // Bought our first sell point / drank first: tell the host (once).
                _sent |= own;
                Plugin.Reliable.Send(MsgType.UpgradeGroups, new[] { own });
            }
        }
        catch (Exception e)
        {
            _stopped = true;
            Plugin.Logger.LogWarning($"Upgrade group sharing stopped: {e.Message}");
        }
    }

    private static void OnFlags(byte[] p)
    {
        if (_stopped || p.Length < 1) return;
        byte f = (byte)(p[0] & (SellPoint | Fountain));
        if ((f & ~_team) == 0) return;
        _team |= f;
        var s = Save();
        if (s != null) { try { Apply(s); } catch (Exception e) { Plugin.Logger.LogWarning($"Upgrade groups: {e.Message}"); } }
        // The host passes news on to everyone on its next poll (_team != _sent).
    }

    /// <summary>Set the team's flags in our save, as the game's own purchase / drink does, and let the groups know.</summary>
    private static void Apply(WorldSave s)
    {
        var w = Game.World;
        if (w == null || !w.IsLoaded) return;
        if ((_team & SellPoint) != 0 && !s.HasPurchasedSellPoint)
        {
            s.HasPurchasedSellPoint = true;
            w.NotifyUpgradeUnlockRequirementMet(UpgradeGroupUnlockRequirement.SellPointPurchase);
            Plugin.Logger.LogInfo("Upgrade groups: the team has bought a sell point, its upgrades show here too.");
        }
        if ((_team & Fountain) != 0 && !s.HasDrunkFromFountain)
        {
            s.HasDrunkFromFountain = true;
            w.NotifyUpgradeUnlockRequirementMet(UpgradeGroupUnlockRequirement.FountainDrink);
            Plugin.Logger.LogInfo("Upgrade groups: the team has drunk from a fountain, its upgrades show here too.");
        }
    }
}
