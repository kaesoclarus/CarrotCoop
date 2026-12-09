using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using QuadrillionCarrots.Upgrades;
using UnityEngine;

namespace CarrotCoop;

/// <summary>
/// Shared team progress: wallet (coins), keys, mandragoras, carrot souls and upgrade levels.
///
/// The host's game holds the real team wallet. Joiners send their own changes to the host as deltas ("+12 coins",
/// "-300 coins"); the host applies them and sends every joiner the wallet back (StatSync), together with which of
/// that joiner's messages it has applied. A joiner then shows the host's wallet plus its own changes the host
/// hasn't seen yet, so nothing is counted twice or lost, however many players earn and spend at once.
///
/// The wallet never goes below zero: if two players spend the same coins at the same moment (each game allowed the
/// purchase), the host records the shortfall as team debt and pays it off from the next earnings.
///
/// Everything is polled once per frame instead of hooked, which keeps us out of the game's native call paths.
/// </summary>
internal static class Economy
{
    // Carrot souls (the game's ultimate points) are shared since 0.18.0. On the wire they come after what older
    // versions read (a delta's fourth number; after the sync's "applied up to"), so mixed versions still work.
    private enum Stat : byte { Coins = 0, Keys = 1, Mandragoras = 2, Souls = 3 }
    private const int StatCount = 4;
    private const int OldStats = 3;
    private const int SyncSoulsAt = OldStats * 8 + 4;

    /// <summary>Joiner: the host shares carrot souls (it's on 0.18.0 or later).</summary>
    internal static bool SoulsShared { get; private set; }

    private const double BaselineSeconds = 3.0;  // ignore changes right after (re)loading: that's the save loading
    private const double StatSendInterval = 0.25;
    private const double SyncMinInterval = 0.2;   // host: wallet broadcasts at most this often...
    private const double SyncMaxInterval = 5.0;   // ...and at least this often
    private const double UpgradePollInterval = 0.5;
    private const double UpgradeScanRetry = 5.0;
    private const double HelloInterval = 5.0;

    private static Inventory _inv;
    private static IntPtr _invPtr;
    private static double _baselineUntil;
    private static readonly double[] Last = new double[StatCount];

    // Joiner
    private static readonly JoinerWallet Mine = new(StatCount);
    private static double _nextStatSend;
    private static byte[] _pendingSync;
    private static bool _walletSynced;

    // Host
    private static readonly HostWallet Team = new(StatCount);
    private static readonly List<(byte[] Payload, Link From)> PendingDeltas = new(); // received before our inventory existed
    private static bool _dirty;
    private static double _nextSync, _nextFullSync, _nextDebtNotice;

    private static readonly Dictionary<string, Upgrade> Upgrades = new();
    private static readonly Dictionary<string, int> LastLevel = new();
    private static readonly Dictionary<string, int> PendingLevels = new();
    private static double _nextUpgradeScan, _nextUpgradePoll;

    private static bool _gotSnapshot;
    private static uint _helloNonce = (uint)new System.Random().Next(1, int.MaxValue);
    private static double _nextHello;
    private static byte[] _pendingSnapshot;

    private static bool Echo => Plugin.Net.Mode == NetMode.Echo;

    public static string StatusLine()
    {
        if (_inv == null) return "Team wallet: not loaded yet";
        string coins = $"{Read(Stat.Coins):0.##} coins, {Read(Stat.Keys):0} keys, {Read(Stat.Mandragoras):0} mandragoras, {Read(Stat.Souls):0} carrot souls";
        if (IsHost) return $"Team wallet: {coins}" + (Team.Debt[0] > 0 ? $", debt {Team.Debt[0]:0.##}" : "");
        if (IsJoiner) return $"Team wallet: {coins}" + (!_walletSynced ? " (waiting for the host)" : Mine.Sent.Count > 0 ? $" ({Mine.Sent.Count} change(s) on the way)" : "");
        return $"Wallet: {coins}";
    }
    private static bool IsHost => Plugin.Net.Mode == NetMode.Host;
    private static bool IsJoiner => Plugin.Net.Mode == NetMode.Join;

    /// <summary>Joiner: the host's snapshot has been applied in this world (we now play the host's progress).</summary>
    internal static bool GotSnapshot => _gotSnapshot;
    private static bool _carrotsCleared;
    private static ReliableChannel Channel => Plugin.Reliable;

    /// <summary>Joiner: ask the host for the full shared state again (host restarted, or a long disconnect).</summary>
    public static void RequestResync()
    {
        if (!IsJoiner) return;
        _gotSnapshot = false;
        _walletSynced = false;
        _nextHello = 0;
        _helloNonce++;
        Mine.Clear();
        if (Plugin.BoxesEnabled) Boxes.RequestResync();
        if (Plugin.CreaturesEnabled) Creatures.RequestResync();
        if (Plugin.FieldsEnabled) Fields.RequestResync();
        if (Plugin.WorldPartsEnabled) WorldParts.RequestResync();
        Plugin.Logger.LogInfo("Economy: asking the host for a full resync.");
    }

    public static void Register(ReliableChannel ch)
    {
        ch.On(MsgType.StatDelta, OnStatDelta);
        ch.On(MsgType.UpgradeLevel, OnUpgradeLevel);
        ch.On(MsgType.Hello, _ => OnHello());
        ch.On(MsgType.Snapshot, OnSnapshot);
        ch.On(MsgType.StatSync, OnStatSync);
        ch.On(MsgType.UpgradeSync, OnUpgradeSync);
        UpgradeGroups.Register(ch);
    }

    /// <summary>
    /// True the first time a given Hello request (nonce) arrives to this feature (the joiner repeats Hello until it gets
    /// the snapshot, but the big harvest/unlock snapshots should only go out once per joiner launch).
    /// Call <see cref="MarkServed"/> after actually sending.
    /// </summary>
    public static bool IsNewJoiner(byte[] hello, HashSet<uint> served) =>
        hello.Length < 4 || !served.Contains(BitConverter.ToUInt32(hello, 0));

    public static void MarkServed(byte[] hello, HashSet<uint> served)
    {
        if (hello.Length >= 4) served.Add(BitConverter.ToUInt32(hello, 0));
    }

    /// <summary>When the current world finished loading (+ settle time). Other features wait for this too.</summary>
    public static double ReadyAt => _inv == null ? double.MaxValue : _baselineUntil;

    /// <summary>The local player's inventory, or null before it's loaded.</summary>
    internal static Inventory LocalInventory => _inv != null && !_inv.WasCollected && _inv ? _inv : null;

    /// <summary>
    /// Run a game action on behalf of another player without it costing us anything: whatever coins/keys/mandragoras
    /// it charges are put back (the buyer already paid, and that arrives through the team wallet).
    /// </summary>
    public static void WithoutCharges(Action action)
    {
        if (_inv == null) { action(); return; }
        var before = new double[StatCount];
        for (int i = 0; i < StatCount; i++) before[i] = Read((Stat)i);
        try { action(); }
        finally
        {
            for (int i = 0; i < StatCount; i++)
            {
                double now = Read((Stat)i);
                if (Math.Abs(now - before[i]) > 1e-4)
                {
                    SetRaw((Stat)i, before[i]); // net effect zero: baseline stays as it was
                    Log($"Refunded {(Stat)i} {before[i] - now:0.##} charged while applying another player's action");
                }
            }
        }
    }

    // ---- Stats ---------------------------------------------------------------------------------

    private static double Read(Stat s) => s switch
    {
        Stat.Coins => _inv.Coins.Value,
        Stat.Keys => _inv.Keys.Value,
        Stat.Mandragoras => _inv.Mandragoras.Value,
        Stat.Souls => _inv.UltimatePoints.Value,
        _ => 0,
    };

    private static void SetRaw(Stat s, double v)
    {
        switch (s)
        {
            case Stat.Coins: _inv.Coins.Value = (float)v; break;
            case Stat.Keys: _inv.Keys.Value = (int)Math.Round(v); break;
            case Stat.Mandragoras: _inv.Mandragoras.Value = (int)Math.Round(v); break;
            case Stat.Souls: _inv.UltimatePoints.Value = (int)Math.Round(v); break;
        }
    }

    /// <summary>Set a value on behalf of the network, shifting our baseline by exactly the change we made, so a local
    /// change made this same frame (not yet polled) still gets noticed.</summary>
    private static void SetFromNetwork(Stat s, double v)
    {
        double old = Read(s);
        SetRaw(s, v);
        Last[(int)s] += Read(s) - old;
    }

    private static bool AcquireInventory(PlayerCharacter player)
    {
        if (_inv != null && !_inv.WasCollected && _inv.Pointer == _invPtr && _inv) return true;
        var inv = player.GetComponent<Inventory>() ?? player.GetComponentInParent<Inventory>() ?? player.GetComponentInChildren<Inventory>();
        if (inv == null) return false;

        _inv = inv;
        _invPtr = inv.Pointer;
        _baselineUntil = Peer.Now + BaselineSeconds;
        Mine.Clear();
        _gotSnapshot = false;
        _walletSynced = false;
        // A new world (also the same one reloaded) starts from its save: ask anew, so the host sends the big
        // harvest/unlock snapshots again instead of treating this as a repeat of a request it already answered.
        _helloNonce++;
        Plugin.Logger.LogInfo($"Economy: found Inventory on '{inv.gameObject.name}' (coins={inv.Coins.Value}).");
        return true;
    }

    // ---- Per frame -----------------------------------------------------------------------------

    public static void Tick(PlayerCharacter player)
    {
        if (!AcquireInventory(player)) return;
        double now = Peer.Now;

        if (now < _baselineUntil)
        {
            for (int i = 0; i < StatCount; i++) Last[i] = Read((Stat)i);
            return;
        }

        // Things that arrived before we were ready.
        if (PendingDeltas.Count > 0 && IsHost)
        {
            foreach (var (p, from) in PendingDeltas) ApplyJoinerDelta(p, from);
            PendingDeltas.Clear();
        }
        if (_pendingSnapshot != null) { var snap = _pendingSnapshot; _pendingSnapshot = null; OnSnapshot(snap); }

        // Joiner: ask the host for the shared state until we get it.
        if (IsJoiner && !_gotSnapshot && now >= _nextHello)
        {
            _nextHello = now + HelloInterval;
            // The nonce lets the host send the big harvest/unlock snapshots once per request, not once per repeat.
            Channel.Send(MsgType.Hello, BitConverter.GetBytes(_helloNonce));
        }

        PollLocalChanges();
        if (_pendingSync != null && IsJoiner) { var s = _pendingSync; _pendingSync = null; ApplySync(s); }

        if (Echo) TickEcho(now);
        else if (IsJoiner) TickJoiner(now);
        else if (IsHost) TickHost(now);

        TickUpgrades(now);
        if (!Echo) UpgradeGroups.Tick(now);
    }

    /// <summary>Notice what the game changed by itself (earning, buying) since last frame.</summary>
    private static void PollLocalChanges()
    {
        for (int i = 0; i < StatCount; i++)
        {
            double cur = Read((Stat)i);
            double d = cur - Last[i];
            if (Math.Abs(d) <= 1e-4) continue;
            if (IsHost)
            {
                // The host's wallet is the team wallet. Earnings pay off team debt first.
                double show = Team.Local(i, cur, d);
                if (show != cur) { SetRaw((Stat)i, show); cur = Read((Stat)i); }
                _dirty = true;
            }
            else Mine.Local(i, d);
            Last[i] = cur;
        }
    }

    private static void TickEcho(double now)
    {
        if (now < _nextStatSend) return;
        _nextStatSend = now + StatSendInterval;
        if (!Mine.HasUnsent) return;
        Log($"Economy (echo, not shared): {Describe(Mine.TakeUnsent())}");
    }

    // ---- Joiner --------------------------------------------------------------------------------

    private static void TickJoiner(double now)
    {
        if (!_walletSynced) { Mine.TakeUnsent(); return; } // the host's wallet replaces ours anyway
        if (now < _nextStatSend) return;
        _nextStatSend = now + StatSendInterval;
        if (!Mine.HasUnsent) return;

        var d = Mine.TakeUnsent();
        var b = new byte[StatCount * 8];
        for (int i = 0; i < StatCount; i++) BitConverter.TryWriteBytes(b.AsSpan(i * 8), d[i]);
        uint id = Channel.Send(MsgType.StatDelta, b);
        Mine.MarkSent(id, d);
        Log($"Economy: sent change {Describe(d)}");
    }

    private static void OnStatSync(byte[] p)
    {
        if (!IsJoiner || p.Length < OldStats * 8 + 4) return;
        if (_inv == null || Peer.Now < _baselineUntil) { _pendingSync = p; return; }
        PollLocalChanges(); // don't lose a change the game made this frame
        ApplySync(p);
    }

    /// <summary>Joiner: wallet = host's wallet + our changes the host hasn't applied yet.</summary>
    private static void ApplySync(byte[] p)
    {
        uint appliedUpTo = BitConverter.ToUInt32(p, OldStats * 8);
        bool souls = p.Length >= SyncSoulsAt + 8;
        var host = new double[StatCount];
        for (int i = 0; i < OldStats; i++) host[i] = BitConverter.ToDouble(p, i * 8);
        host[(int)Stat.Souls] = souls ? BitConverter.ToDouble(p, SyncSoulsAt) : Read(Stat.Souls);
        var show = Mine.OnSync(host, appliedUpTo);
        for (int i = 0; i < StatCount; i++)
            if (i != (int)Stat.Souls || souls) SetFromNetwork((Stat)i, show[i]); // an older host: souls stay each player's own
        if (souls && !SoulsShared) Plugin.Logger.LogInfo("Economy: carrot souls are shared with the team.");
        SoulsShared = souls;
        if (!_walletSynced)
        {
            _walletSynced = true;
            Plugin.Logger.LogInfo($"Economy: team wallet received (coins={Read(Stat.Coins):0.##}).");
        }
    }

    // ---- Host ----------------------------------------------------------------------------------

    private static void TickHost(double now)
    {
        if (Plugin.Net.Links.Count == 0) { _dirty = false; return; }
        if (!(_dirty && now >= _nextSync) && now < _nextFullSync) return;
        _dirty = false;
        _nextSync = now + SyncMinInterval;
        _nextFullSync = now + SyncMaxInterval;
        foreach (var l in Plugin.Net.Links)
            if (l.RemoteSession != 0) Channel.SendTo(l, MsgType.StatSync, EncodeSync(l));
    }

    private static byte[] EncodeSync(Link l)
    {
        var b = new byte[SyncSoulsAt + 8];
        for (int i = 0; i < OldStats; i++) BitConverter.TryWriteBytes(b.AsSpan(i * 8), Read((Stat)i));
        // Which of this joiner's messages are included (it subtracts those from its own pending changes).
        BitConverter.TryWriteBytes(b.AsSpan(OldStats * 8), l.LastDelivered);
        BitConverter.TryWriteBytes(b.AsSpan(SyncSoulsAt), Read(Stat.Souls));
        return b;
    }

    private static void OnStatDelta(byte[] p)
    {
        if (!IsHost || p.Length < OldStats * 8) return;
        if (_inv == null || Peer.Now < _baselineUntil) { PendingDeltas.Add((p, Channel.From)); return; }
        ApplyJoinerDelta(p, Channel.From);
    }

    private static void ApplyJoinerDelta(byte[] p, Link from)
    {
        PollLocalChanges(); // keep the host's own same-frame changes separate
        for (int i = 0; i < StatCount; i++)
        {
            if (i * 8 + 8 > p.Length) break; // an older joiner: no souls (theirs stay their own)
            double d = BitConverter.ToDouble(p, i * 8);
            if (Math.Abs(d) <= 1e-9) continue;
            double v = Team.Remote(i, Read((Stat)i), d, out var overspent);
            if (overspent > 0) NoticeDebt((Stat)i, overspent);
            SetFromNetwork((Stat)i, v);
            Log($"Economy: {Connection.NameOf(from?.RemoteSession ?? 0)} {(Stat)i} {d:+0.##;-0.##} -> {Read((Stat)i):0.##}");
        }
        _dirty = true;
    }

    private static void NoticeDebt(Stat s, double amount)
    {
        Plugin.Logger.LogInfo($"Economy: {s} overspent by {amount:0.##} (purchases at the same moment); team debt now {Team.Debt[(int)s]:0.##}.");
        if (Peer.Now < _nextDebtNotice) return;
        _nextDebtNotice = Peer.Now + 10;
        Hud.Show($"Two purchases at once overspent the team's {s.ToString().ToLowerInvariant()} by {amount:0.##}. " +
                 "It's paid back from the next earnings.", warn: true);
    }

    private static string Describe(double[] d)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < StatCount; i++)
            if (Math.Abs(d[i]) > 1e-4) sb.Append($"{(Stat)i} {d[i]:+0.##;-0.##} ");
        return sb.ToString().TrimEnd();
    }

    // ---- Upgrades ------------------------------------------------------------------------------

    private static void TickUpgrades(double now)
    {
        if (Upgrades.Count == 0 || now >= _nextUpgradeScan) ScanUpgrades(now);
        if (Upgrades.Count == 0 || now < _nextUpgradePoll) return;
        _nextUpgradePoll = now + UpgradePollInterval;

        foreach (var (id, u) in Upgrades)
        {
            int lvl = u.CurrentLevel;
            if (!LastLevel.TryGetValue(id, out var last)) { LastLevel[id] = lvl; continue; }
            if (lvl == last) continue;
            LastLevel[id] = lvl;
            if (lvl < last) continue; // a reload, not a purchase
            if (Echo) { Log($"Upgrade (echo, not shared): {id} -> level {lvl}"); continue; }
            // One message per level: several bought between two looks are several purchases, and the host takes
            // them one level at a time (a jump means our own save showing through).
            for (int k = last + 1; k <= lvl; k++) SendUpgradeLevel(id, k);
            JustBought[id] = (lvl, now);
            Log($"Upgrade bought: {id} -> level {lvl}" + (lvl - last > 1 ? $" ({lvl - last} levels)" : ""));
        }

        if (PendingLevels.Count > 0)
            foreach (var (id, lvl) in new List<KeyValuePair<string, int>>(PendingLevels))
                if (ApplyUpgradeLevel(id, lvl)) PendingLevels.Remove(id);

        // Host: everyone's upgrades are the host's, checked now and then (a joiner's own save can show through).
        if (IsHost && now >= _nextUpgradeSync && Plugin.Net.Links.Count > 0)
        {
            _nextUpgradeSync = now + UpgradeSyncEvery;
            var levels = EncodeLevels();
            foreach (var l in Plugin.Net.Links) if (l.RemoteSession != 0) Channel.SendTo(l, MsgType.UpgradeSync, levels);
        }
    }

    private const double UpgradeSyncEvery = 20;
    private const double BoughtGrace = 5; // our purchase may not have reached the host yet
    private static double _nextUpgradeSync;
    private static readonly Dictionary<string, (int Level, double At)> JustBought = new();

    private static byte[] EncodeLevels(bool now = false)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Upgrades.Count);
        foreach (var (id, u) in Upgrades) { w.Write(id); w.Write(u.CurrentLevel); }
        if (now) w.Write((byte)1); // the answer to a purchase the host couldn't take: no waiting for it (older joiners ignore it)
        return ms.ToArray();
    }

    // ---- Refunds: a level we paid for that the host didn't take ----------------------------------------

    private const double RefundWindow = 120;
    private static readonly Dictionary<string, List<(int Level, double[] Paid, double At)>> Paid = new();

    internal static double[] WalletNow()
    {
        if (_inv == null || _inv.WasCollected) return null;
        var b = new double[StatCount];
        for (int i = 0; i < StatCount; i++) b[i] = Read((Stat)i);
        return b;
    }

    /// <summary>Joiner, after the game's upgrade button: what that level cost us, in case the host doesn't take it.</summary>
    internal static void Bought(Upgrade u, int levelBefore, double[] before)
    {
        if (!IsJoiner || u == null || before == null || _inv == null) return;
        var id = u.Id;
        int lvl = u.CurrentLevel;
        if (string.IsNullOrEmpty(id) || lvl <= levelBefore) return;
        var paid = new double[StatCount];
        bool any = false;
        for (int i = 0; i < StatCount; i++)
        {
            double d = before[i] - Read((Stat)i);
            if (d > 1e-4) { paid[i] = d; any = true; }
        }
        if (!any) return;
        if (!Paid.TryGetValue(id, out var list)) Paid[id] = list = new();
        double now = Peer.Now;
        list.RemoveAll(e => now - e.At > RefundWindow);
        list.Add((lvl, paid, now));
    }

    /// <summary>Joiner: the host set this upgrade back to <paramref name="level"/>. Give back what we paid for the
    /// levels above it (they never reached the team).</summary>
    private static void RefundAbove(string id, int level)
    {
        if (!Paid.TryGetValue(id, out var list) || list.Count == 0) return;
        double now = Peer.Now;
        var back = new double[StatCount];
        bool any = false;
        for (int j = list.Count - 1; j >= 0; j--)
        {
            var e = list[j];
            if (now - e.At > RefundWindow) { list.RemoveAt(j); continue; }
            if (e.Level <= level) continue;
            for (int i = 0; i < StatCount; i++) back[i] += e.Paid[i];
            list.RemoveAt(j);
            any = true;
        }
        if (!any) return;
        // A change of ours like any other: the team's wallet gets it back.
        for (int i = 0; i < StatCount; i++) if (back[i] > 1e-4) SetRaw((Stat)i, Read((Stat)i) + back[i]);
        Plugin.Logger.LogInfo($"Upgrade {id}: refunded {Describe(back)} for level(s) the host didn't take.");
        Hud.Show($"Refunded {Describe(back).ToLowerInvariant()}: the host couldn't take that upgrade.", seconds: 6);
    }

    /// <summary>Joiner: make every upgrade exactly the host's level (down too: ours came from our own save).</summary>
    private static int MatchLevels(byte[] p)
    {
        int changed = 0;
        using var r = new BinaryReader(new MemoryStream(p));
        int n = r.ReadInt32();
        var lowered = new List<(string Id, int Level)>();
        for (int i = 0; i < n; i++)
        {
            var id = r.ReadString();
            int lvl = r.ReadInt32();
            if (!Upgrades.TryGetValue(id, out var u)) { PendingLevels[id] = lvl; continue; }
            int had = u.CurrentLevel;
            if (had == lvl) continue;
            if (had > lvl && !_syncNow && JustBought.TryGetValue(id, out var jb) && jb.Level >= had && Peer.Now - jb.At < BoughtGrace)
                continue; // we just bought that level: it's on its way to the host
            if (had > lvl)
            {
                try { WithoutCharges(() => u.ResetLevel()); }
                catch (Exception e) { Plugin.Logger.LogWarning($"Upgrade {id}: couldn't go back to the host's level {lvl}: {e.Message}"); }
            }
            ApplyUpgradeLevel(id, lvl);
            LastLevel[id] = u.CurrentLevel;
            if (u.CurrentLevel != had)
            {
                changed++;
                Plugin.Logger.LogInfo($"Upgrade {id}: level {had} -> host's {u.CurrentLevel}.");
                if (u.CurrentLevel < had) lowered.Add((id, u.CurrentLevel));
            }
        }
        foreach (var (id, lvl) in lowered) RefundAbove(id, lvl);
        return changed;
    }

    private static bool _syncNow;

    private static void OnUpgradeSync(byte[] p)
    {
        if (!IsJoiner || _inv == null || Peer.Now < _baselineUntil || !_gotSnapshot) return; // the join snapshot does this first
        try
        {
            _syncNow = IsNowSync(p);
            int changed = MatchLevels(p);
            if (changed > 0) Hud.Show($"{changed} upgrade(s) set back to the team's level.", seconds: 5);
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Upgrade sync: {e.Message}"); }
        finally { _syncNow = false; }
    }

    /// <summary>Does this level list end with the host's "answer now" mark (EncodeLevels(now: true))?</summary>
    private static bool IsNowSync(byte[] p)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(p));
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) { r.ReadString(); r.ReadInt32(); }
            return r.BaseStream.Length - r.BaseStream.Position == 1 && r.ReadByte() == 1;
        }
        catch { return false; }
    }

    private static void ScanUpgrades(double now)
    {
        // Keep scanning periodically: upgrades only get their Id once the game initializes them.
        _nextUpgradeScan = now + (Upgrades.Count == 0 ? UpgradeScanRetry : 30);
        Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<UnityEngine.Object> all;
        try { all = Resources.FindObjectsOfTypeAll(Il2CppType.Of<Upgrade>()); }
        catch (Exception e) { Plugin.Logger.LogWarning($"Upgrade scan failed: {e.Message}"); return; }

        int added = 0;
        foreach (var o in all)
        {
            var u = o.TryCast<Upgrade>();
            var id = u?.Id;
            if (string.IsNullOrEmpty(id) || Upgrades.ContainsKey(id)) continue;
            Upgrades[id] = u;
            LastLevel[id] = u.CurrentLevel; // baseline: whatever the save loaded
            added++;
        }
        if (added > 0) Plugin.Logger.LogInfo($"Economy: tracking {Upgrades.Count} upgrades (+{added}).");
    }

    private static void SendUpgradeLevel(string id, int level)
    {
        var name = Encoding.UTF8.GetBytes(id);
        var b = new byte[4 + name.Length];
        BitConverter.TryWriteBytes(b.AsSpan(0), level);
        name.CopyTo(b, 4);
        Channel.Send(MsgType.UpgradeLevel, b);
    }

    private static void OnUpgradeLevel(byte[] p)
    {
        if (p.Length < 5 || Echo) return;
        int level = BitConverter.ToInt32(p, 0);
        var id = Encoding.UTF8.GetString(p, 4, p.Length - 4);
        // Host: a joiner buys one level at a time from the host's level. Anything higher is the joiner's own save
        // showing through, and must not reach the host's world.
        if (IsHost && Upgrades.TryGetValue(id, out var mine) && level > mine.CurrentLevel + 1)
        {
            Channel.Veto = true;
            Plugin.Logger.LogWarning($"Upgrade {id}: {Connection.NameOf(Channel.From?.RemoteSession ?? 0)} sent level {level}, we're at {mine.CurrentLevel}: ignored; setting them back to the team's levels (they're refunded).");
            if (Channel.From != null) Channel.SendTo(Channel.From, MsgType.UpgradeSync, EncodeLevels(now: true));
            return;
        }
        if (!ApplyUpgradeLevel(id, level))
            PendingLevels[id] = Math.Max(level, PendingLevels.TryGetValue(id, out var l) ? l : 0);
        else if (IsHost && Upgrades.TryGetValue(id, out var got) && got.CurrentLevel < level && Channel.From != null)
        {
            // The game wouldn't raise it here (e.g. what it needs first isn't bought): set the buyer back now, so
            // they're refunded instead of keeping a level the team doesn't have.
            Plugin.Logger.LogWarning($"Upgrade {id}: couldn't take {Connection.NameOf(Channel.From.RemoteSession)}'s level {level} (at {got.CurrentLevel}); setting them back.");
            Channel.SendTo(Channel.From, MsgType.UpgradeSync, EncodeLevels(now: true));
        }
    }

    /// <summary>Raise an upgrade to at least <paramref name="level"/>. False if it isn't loaded yet.</summary>
    private static bool ApplyUpgradeLevel(string id, int level)
    {
        if (_inv == null || !Upgrades.TryGetValue(id, out var u)) return false;
        int guard = 0;
        while (u.CurrentLevel < level && guard++ < 50)
        {
            int before = u.CurrentLevel;
            // The buyer already paid (through the team wallet); refund anything Unlock charges us.
            WithoutCharges(() => u.Unlock());
            if (u.CurrentLevel <= before) { Plugin.Logger.LogWarning($"Upgrade {id}: Unlock() didn't raise the level (at {before})."); break; }
        }
        LastLevel[id] = u.CurrentLevel;
        Log($"Upgrade from another player: {id} -> level {u.CurrentLevel} (wanted {level})");
        return true;
    }

    // ---- Join snapshot -------------------------------------------------------------------------

    private static void OnHello()
    {
        if (!IsHost || _inv == null || Peer.Now < _baselineUntil) return; // joiner retries until we're ready
        var to = Channel.From;
        if (to == null) return;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Upgrades.Count);
        foreach (var (id, u) in Upgrades) { w.Write(id); w.Write(u.CurrentLevel); }
        Channel.SendTo(to, MsgType.Snapshot, ms.ToArray());
        PollLocalChanges();
        Channel.SendTo(to, MsgType.StatSync, EncodeSync(to)); // the wallet
        Plugin.Logger.LogInfo($"Economy: sent snapshot to {Connection.NameOf(to.RemoteSession)} (coins={Read(Stat.Coins):0.##}, {Upgrades.Count} upgrades).");
    }

    private static void OnSnapshot(byte[] p)
    {
        if (!IsJoiner) return;
        if (_inv == null || Peer.Now < _baselineUntil) { _pendingSnapshot = p; return; }

        using var r = new BinaryReader(new MemoryStream(p));
        int n = r.ReadInt32();
        for (int i = 0; i < n; i++)
        {
            var id = r.ReadString();
            int lvl = r.ReadInt32();
            if (Upgrades.TryGetValue(id, out var u) && u.CurrentLevel > lvl)
            {
                // Our own save is further along: go back to the host's level (our save comes back next launch).
                int had = u.CurrentLevel;
                try { WithoutCharges(() => u.ResetLevel()); }
                catch (Exception e) { Plugin.Logger.LogWarning($"Upgrade {id}: couldn't go back to the host's level {lvl}: {e.Message}"); }
                ApplyUpgradeLevel(id, lvl);
                LastLevel[id] = u.CurrentLevel;
                Plugin.Logger.LogInfo($"Upgrade {id}: level {had} from your own save -> host's {u.CurrentLevel}.");
            }
            else if (!ApplyUpgradeLevel(id, lvl)) PendingLevels[id] = lvl;
        }
        // Carrots we carried in our own world aren't the host's: selling them would add to the host's world.
        // Only for the first snapshot this session: that world came from our own save. Later ones (a resync, or the
        // world reloaded from its co-op autosave) must keep what we've picked up since.
        if (!_carrotsCleared)
        try
        {
            _carrotsCleared = true;
            int dropped = _inv.RemoveAllCarrots(out _);
            if (dropped > 0) Plugin.Logger.LogInfo($"Economy: set aside {dropped} carrot(s) carried in your own world (they come back with your save).");
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Economy: couldn't empty the carrots from your own world: {e.Message}"); }
        _gotSnapshot = true;
        Plugin.Logger.LogInfo($"Economy: synced {n} upgrades from the host.");
        Hud.Show("Synced with the host's world: shared wallet, upgrades and unlocks.");
    }

    private static int _logBudget = 80;
    private static void Log(string s) { if (_logBudget-- > 0) Plugin.Logger.LogInfo(s); }
}

/// <summary>The game's upgrade button: what a purchase cost, so a level the host can't take is refunded (Economy).</summary>
[HarmonyLib.HarmonyPatch]
internal static class UpgradeBuyPatch
{
    private static int _level;
    private static double[] _wallet;

    [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(QuadrillionCarrots.UI.UpgradeButton), "OnClick")]
    private static void BeforeClick(QuadrillionCarrots.UI.UpgradeButton __instance)
    {
        _wallet = null;
        try { var u = __instance.Upgrade; if (u != null) { _level = u.CurrentLevel; _wallet = Economy.WalletNow(); } } catch { }
    }

    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(QuadrillionCarrots.UI.UpgradeButton), "OnClick")]
    private static void AfterClick(QuadrillionCarrots.UI.UpgradeButton __instance)
    {
        try { Economy.Bought(__instance.Upgrade, _level, _wallet); } catch { }
        _wallet = null;
    }
}
