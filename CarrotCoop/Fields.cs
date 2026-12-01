using System;
using System.Collections.Generic;
using QuadrillionCarrots;

namespace CarrotCoop;

/// <summary>
/// Shared field progress: how many of each field's carrots the team has sold. Completing a field opens its key pillar,
/// tutorial gates, zones and bonuses, and the game does all that by itself from this one count, in every game.
///
/// The host has the totals. A joiner sends what it sold; everyone shows the host's total plus their own sales it hasn't
/// counted yet. Milestones hand out bonuses to each player, as alone; keys come from the pillar, which is shared.
/// </summary>
internal static class Fields
{
    private const double Interval = 0.25;
    private const double FullInterval = 10;
    private const double SyncRetry = 3;

    private sealed class Local { public Field F; public int Last; }

    private static readonly Dictionary<string, Local> All = new();
    private static readonly FieldBook Book = new();
    private static readonly Dictionary<string, int> Changed = new();
    private static IntPtr _player;
    private static NetMode _mode;
    private static bool _ready, _fresh = true, _stopped;
    private static double _next, _nextScan, _nextFull, _nextSync;
    private static int _logBudget = 20;

    private static ReliableChannel Channel => Plugin.Reliable;
    private static bool IsHost => Plugin.Net.Mode == NetMode.Host;
    private static bool IsJoiner => Plugin.Net.Mode == NetMode.Join;

    public static string StatusLine()
    {
        if (_stopped) return "Fields: stopped after an error (see log)";
        if (!_ready) return IsJoiner ? "Fields: waiting for the host" : "Fields: not loaded yet";
        int done = 0;
        foreach (var l in All.Values) if (Alive(l.F) && l.F.IsComplete) done++;
        return $"Fields: {done}/{All.Count} complete";
    }

    public static void Register(ReliableChannel ch)
    {
        ch.On(MsgType.FieldSync, p => { if (!_stopped && IsHost && _ready && Channel.From != null) SendTotals(Channel.From, Totals()); });
        ch.On(MsgType.FieldSold, p => { if (!_stopped) OnSold(p); });
        ch.On(MsgType.FieldTotals, p => { if (!_stopped) OnTotals(p); });
    }

    public static void Stop() => _stopped = true;

    public static void RequestResync()
    {
        if (!IsJoiner) return;
        _ready = false;
        _nextSync = 0;
        Book.Clear();
    }

    public static void Tick(PlayerCharacter player)
    {
        if (_player != player.Pointer || _mode != Plugin.Net.Mode)
        {
            _player = player.Pointer;
            _mode = Plugin.Net.Mode;
            All.Clear(); Book.Clear(); Changed.Clear();
            _ready = false; _fresh = true; _nextScan = _nextSync = 0;
        }
        double now = Peer.Now;
        if (_stopped || !(IsHost || IsJoiner) || now < Economy.ReadyAt || Economy.LocalInventory == null) return;
        if (now < _next) return;
        _next = now + Interval;
        if (now >= _nextScan) { _nextScan = now + 10; Scan(); }

        if (IsHost && All.Count > 0) _ready = true;
        if (IsJoiner && !_ready && now >= _nextSync) { _nextSync = now + SyncRetry; Channel.Send(MsgType.FieldSync, Array.Empty<byte>()); }

        Poll();
        if (IsHost)
        {
            bool full = now >= _nextFull;
            if (full) _nextFull = now + FullInterval;
            if (full || Changed.Count > 0)
            {
                var totals = full ? Totals() : new Dictionary<string, int>(Changed);
                foreach (var l in Plugin.Net.Links) if (l.RemoteSession != 0) SendTotals(l, totals);
                Changed.Clear();
            }
        }
        else if (_ready && Book.HasUnsent)
        {
            var d = Book.Take();
            Book.MarkSent(Channel.Send(MsgType.FieldSold, FieldWire.Encode(0, d)), d);
        }
    }

    private static void Scan()
    {
        var list = Game.World?.Fields;
        if (list == null) return;
        for (int i = 0; i < list.Count; i++)
        {
            var f = list[i];
            if (!Alive(f)) continue;
            string id;
            try { id = WorldSaveId.For(f); } catch { continue; }
            if (string.IsNullOrEmpty(id) || All.ContainsKey(id)) continue;
            All[id] = new Local { F = f, Last = f._target };
        }
    }

    private static void Poll()
    {
        foreach (var (id, l) in All)
        {
            if (!Alive(l.F)) continue;
            int cur = l.F._target, d = cur - l.Last;
            if (d == 0) continue;
            l.Last = cur;
            if (IsHost) Changed[id] = cur;
            else if (_ready) Book.Local(id, d);
        }
    }

    private static Dictionary<string, int> Totals()
    {
        var t = new Dictionary<string, int>();
        foreach (var (id, l) in All) if (Alive(l.F)) t[id] = l.F._target;
        return t;
    }

    private static void SendTotals(Link to, Dictionary<string, int> totals)
    {
        foreach (var p in FieldWire.EncodeAll(to.LastDelivered, totals)) Channel.SendTo(to, MsgType.FieldTotals, p);
    }

    private static void OnSold(byte[] p)
    {
        if (!IsHost || !_ready) return;
        Poll();
        foreach (var (id, n) in FieldWire.Decode(p).Counts)
        {
            if (!All.TryGetValue(id, out var l) || !Alive(l.F) || n <= 0) continue;
            l.F.AddCollect(n); // the game stops at the field's total by itself
            l.Last = l.F._target;
            Changed[id] = l.Last;
        }
    }

    private static void OnTotals(byte[] p)
    {
        if (!IsJoiner || Peer.Now < Economy.ReadyAt || Economy.LocalInventory == null || All.Count == 0) return;
        if (_ready) Poll(); // don't lose a sale made this frame
        else foreach (var l in All.Values) if (Alive(l.F)) l.Last = l.F._target;

        var (upTo, totals) = FieldWire.Decode(p);
        Book.Applied(upTo);
        foreach (var (id, total) in totals)
        {
            if (!All.TryGetValue(id, out var l) || !Alive(l.F)) continue;
            int show = Book.Show(id, total), cur = l.F._target;
            if (show == cur) continue;
            if (_ready && show > cur) l.F.AddCollect(show - cur);
            else if (!_ready)
            {
                // Joining: the host's progress, without celebrating it again.
                var s = new FieldSave();
                l.F.Capture(s);
                s.Sold = show;
                l.F.Restore(s);
            }
            l.Last = l.F._target;
        }
        // The first packet after asking may be one of several; the rest are treated as updates, which is fine: they
        // only ever raise a count, and a count to be lowered is put right by the next full list.
        if (_ready) return;
        _pending.UnionWith(totals.Keys);
        if (_pending.Count < All.Count && Peer.Now < _pendingUntil) return;
        if (_pendingUntil == 0) { _pendingUntil = Peer.Now + 2; if (_pending.Count < All.Count) return; }
        _pending.Clear(); _pendingUntil = 0;
        _ready = true;
        if (_fresh && _logBudget-- > 0) Plugin.Logger.LogInfo($"Fields: got the host's progress ({All.Count} fields).");
        _fresh = false;
    }

    private static readonly HashSet<string> _pending = new();
    private static double _pendingUntil;

    private static bool Alive(Field f) => f != null && !f.WasCollected && f;
}
