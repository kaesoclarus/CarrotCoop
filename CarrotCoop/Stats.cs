using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityEngine.InputSystem;
using Key = UnityEngine.InputSystem.Key;

namespace CarrotCoop;

/// <summary>
/// Statistics while playing together, per player and for the team (F10: this save, all time, off).
///
/// The game keeps its own statistics (WorldService.Statistics: carrots pulled per tool, collected, coins earned...)
/// but each game only counts what happens in it. So every game watches its own numbers grow while players are
/// connected and the joiners report theirs to the host. The host keeps everyone's, by Steam account (SteamID64, so a
/// name change doesn't split anyone's numbers; by name only without Steam, and numbers saved by name before 0.17.6 move
/// to the account the first time that player is seen): for this save (the
/// host's world: starting a new game clears them; CarrotCoop-stats-save.txt) and all time
/// (CarrotCoop-stats.txt, both in BepInEx\config), and sends the table to everyone. What joiners pull,
/// collect and earn is also added to the host's own game statistics, so the game's end screen counts the team.
/// </summary>
internal static class Stats
{
    // What's counted per player (values in one array, same order everywhere).
    internal const int Pulled = 0, Collected = 1, Coins = 2, Targets = 3, CoinPiles = 4, LongestThrow = 5, Seconds = 6, ToolBase = 7;
    internal const int ToolCount = 9; // Hands, Fork, Vacuum, GrenadeLauncher, AirStrike, DroneSwarm, Rake, Boomerang, Beacon
    internal const int Count = ToolBase + ToolCount;
    private static readonly string[] ToolNames = { "Hands", "Pitchfork", "Vacuum", "Grenade launcher", "Air strike", "Drone swarm", "Rake", "Boomerang", "Beacon" };

    // World-wide numbers from the host's game (all time).
    private const int WFields = 0, WZones = 1, WChests = 2, WCollectables = 3, WUpgrades = 4, WRobots = 5, WRobotPulled = 6, WRobotCollected = 7, WRobotSold = 8, WPlaySeconds = 9, WCount = 10;

    internal static Key ToggleKey = Key.F10;
    internal static bool Enabled = true;

    private sealed class Row
    {
        public string Key;  // SteamID64, or the name without Steam
        public string Name;
        public double[] Session = new double[Count];
        public double[] AllTime = new double[Count];
    }

    // Ours.
    private static readonly double[] Mine = new double[Count];   // this session, while together
    private static double[] _prev;                               // last reading of our game's numbers
    private static IntPtr _world;
    private static double _nextPoll, _nextReport, _nextTable, _nextSave;
    private static readonly uint Epoch = (uint)new Random().Next(1, int.MaxValue); // this run of the game
    private static string _lastReport;

    // Host: everyone's.
    private static readonly Dictionary<string, double[]> Saved = new();       // all time, before this session's share
    // This save (the host's world), before this session's share. The game keeps one world save, so a new game is
    // spotted by the world's own play time going back down.
    private static readonly Dictionary<string, double[]> SaveBase = new();
    private static readonly Dictionary<string, double[]> Folded = new();      // session numbers already moved into the above
    private static double _savePlay;                                           // the world's play time when last seen
    private const double NewSaveSlack = 120;
    private static string _saveFile, _configDir;

    // "This save" is per save slot (slot 1 keeps the original file name).
    private static string SaveFileFor(int slot) =>
        Path.Combine(_configDir, slot <= 1 ? "CarrotCoop-stats-save.txt" : $"CarrotCoop-stats-save-slot{slot}.txt");

    /// <summary>
    /// Host: another save slot was picked on the main menu. This save's numbers go with the old slot; the new slot's
    /// come back; all time keeps everything.
    /// </summary>
    internal static void UseSlot(int slot)
    {
        if (_configDir == null) return;
        Save();
        foreach (var (name, session) in Sessions())
        {
            Saved[name] = Combine(Saved.GetValueOrDefault(name), Unfolded(name, session));
            Folded[name] = (double[])session.Clone();
        }
        SaveBase.Clear();
        _savePlay = 0;
        _saveFile = SaveFileFor(slot);
        try { LoadInto(_saveFile, SaveBase); } catch { }
        _dirty = true;
    }
    private static readonly Dictionary<string, (uint Epoch, double[] Last, double[] Carried)> Reports = new();
    private static readonly Dictionary<string, string> Names = new();          // key -> latest display name
    private static bool _adoptedMine;
    private static readonly double[] Merged = new double[Count];               // joiners' numbers added to our game
    private static string _file;
    private static bool _dirty;

    // Shown (host: built here; joiner: from the host).
    private static List<Row> _table = new();
    private static double[] _worldStats = new double[WCount];
    private static int _view; // 0 off, 1 this save, 2 all time
    private static double _nextDraw;
    private static string _lastTableMsg;

    private static ReliableChannel Channel => Plugin.Reliable;
    private static bool Together => Plugin.Net.Mode is NetMode.Host or NetMode.Join && Plugin.Net.Links.Any(l => l.Alive && l.RemoteSession != 0);

    public static void SetKey(string name)
    {
        if (Enum.TryParse<Key>(name?.Trim(), true, out var k) && k != Key.None) ToggleKey = k;
        else Plugin.Logger.LogWarning($"StatsKey '{name}' isn't a key name; using F10.");
    }

    public static void Register(ReliableChannel ch, string configDir)
    {
        _file = Path.Combine(configDir, "CarrotCoop-stats.txt");
        _configDir = configDir;
        _saveFile = SaveFileFor(SaveSlots.Active);
        Load();
        ch.On(MsgType.StatsReport, OnReport);
        ch.On(MsgType.StatsTable, OnTable);
    }

    // ---- Our own numbers -----------------------------------------------------------------------------

    private static double[] Read()
    {
        var s = Game.World?.Statistics;
        if (s == null) return null;
        var v = new double[Count];
        for (int t = 0; t < ToolCount; t++)
        {
            var ts = s.GetToolStatistics((ToolType)t);
            v[ToolBase + t] = ts.CarrotsPulled;
            v[Pulled] += ts.CarrotsPulled;
            v[Collected] += ts.CarrotsCollected;
        }
        v[Coins] = s.CoinsEarned;
        v[Targets] = s.TargetsShattered;
        v[CoinPiles] = s.CoinPilesCollected;
        v[LongestThrow] = s.LongestBoxSale;
        // Host: what we added from joiners isn't ours.
        if (Plugin.Net.Mode == NetMode.Host)
        {
            for (int t = 0; t < ToolCount; t++) v[ToolBase + t] -= Merged[ToolBase + t];
            v[Pulled] -= Merged[Pulled];
            v[Coins] -= Merged[Coins];
        }
        return v;
    }

    public static void Tick()
    {
        if (!Enabled) return;
        double now = Peer.Now;
        var w = Game.World;
        var ptr = w != null ? w.Pointer : IntPtr.Zero;
        if (ptr != _world) { _world = ptr; _prev = null; Array.Clear(Merged, 0, Count); }

        if (now >= _nextPoll && w != null && Economy.LocalInventory != null && now >= Economy.ReadyAt)
        {
            double dt = _nextPoll > 0 ? Math.Min(now - (_nextPoll - 1), 5) : 0;
            _nextPoll = now + 1;
            var cur = Read();
            if (Plugin.Net.Mode == NetMode.Host)
            {
                CheckNewSave(w);
                Names[Me] = Connection.LocalName ?? "Host";
                if (!_adoptedMine && IsId(Me)) { _adoptedMine = true; Adopt(Me, Connection.LocalName); }
            }
            if (cur != null)
            {
                if (_prev != null && Together)
                {
                    for (int i = 0; i < Count; i++)
                    {
                        if (i == LongestThrow) { if (cur[i] > _prev[i]) Mine[i] = Math.Max(Mine[i], cur[i]); continue; }
                        if (i == Seconds) continue;
                        double d = cur[i] - _prev[i];
                        if (d > 0 && d < 1e7) Mine[i] += d;
                    }
                    Mine[Seconds] += dt;
                    if (Plugin.Net.Mode == NetMode.Host) _dirty = true;
                }
                _prev = cur;
            }
        }

        if (Plugin.Net.Mode == NetMode.Join && Together && now >= _nextReport) { _nextReport = now + 3; Report(); }
        if (Plugin.Net.Mode == NetMode.Host && now >= _nextTable) { _nextTable = now + 2; BuildTable(); if (Together) SendTable(); }
        if (_dirty && now >= _nextSave) { _nextSave = now + 30; Save(); }
        Panel();
    }

    // ---- Joiner -> host ------------------------------------------------------------------------------

    private static void Report()
    {
        using var ms = new MemoryStream();
        using var wr = new BinaryWriter(ms);
        wr.Write(Epoch);
        wr.Write(Connection.LocalName ?? "Player");
        wr.Write((byte)Count);
        foreach (var x in Mine) wr.Write(x);
        wr.Write(Plugin.Net.LocalId);
        var b = ms.ToArray();
        var key = Convert.ToBase64String(b);
        if (key == _lastReport) return;
        _lastReport = key;
        Channel.Send(MsgType.StatsReport, b);
    }

    private static void OnReport(byte[] p)
    {
        if (Plugin.Net.Mode != NetMode.Host) return;
        using var r = new BinaryReader(new MemoryStream(p));
        uint epoch = r.ReadUInt32();
        string name = r.ReadString();
        int n = r.ReadByte();
        var v = new double[Count];
        for (int i = 0; i < n; i++) { double x = r.ReadDouble(); if (i < Count) v[i] = x; }
        if (string.IsNullOrWhiteSpace(name)) return;
        ulong id = r.BaseStream.Length - r.BaseStream.Position >= 8 ? r.ReadUInt64() : 0;
        string key = KeyFor(id, name);
        Names[key] = name;
        Adopt(key, name);
        name = key;

        double[] before;
        if (!Reports.TryGetValue(name, out var rep)) { rep = (epoch, new double[Count], new double[Count]); before = rep.Last; }
        else if (rep.Epoch != epoch)
        {
            // Their game restarted: keep what they had, count afresh.
            var carried = rep.Carried;
            for (int i = 0; i < Count; i++) carried[i] = i == LongestThrow ? Math.Max(carried[i], rep.Last[i]) : carried[i] + rep.Last[i];
            rep = (epoch, new double[Count], carried);
            before = rep.Last;
        }
        else before = rep.Last;
        MergeIntoGame(before, v);
        Reports[name] = (epoch, v, rep.Carried);
        _dirty = true;
    }

    /// <summary>Host: what a joiner did, added to our own game's statistics (so the game's end screen counts it).</summary>
    private static void MergeIntoGame(double[] before, double[] now)
    {
        var s = Game.World?.Statistics;
        if (s == null) return;
        try
        {
            for (int t = 0; t < ToolCount; t++)
            {
                int d = (int)Math.Max(0, Math.Min(now[ToolBase + t] - before[ToolBase + t], 100000));
                for (int k = 0; k < d; k++) s.RecordPull((ToolType)t);
                Merged[ToolBase + t] += d;
                Merged[Pulled] += d;
            }
            int c = (int)Math.Max(0, Math.Min(now[Collected] - before[Collected], 1000000));
            if (c > 0) s.RecordUnattributedCollection(c);
            double coins = now[Coins] - before[Coins];
            if (coins > 0) { s.RecordCoinsEarned((float)coins); Merged[Coins] += coins; }
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Stats: couldn't add a player's numbers to the game's: {e.Message}"); }
    }

    // ---- The table (host) ----------------------------------------------------------------------------

    private static double[] Combine(double[] a, double[] b)
    {
        var v = new double[Count];
        for (int i = 0; i < Count; i++) v[i] = i == LongestThrow ? Math.Max(a?[i] ?? 0, b?[i] ?? 0) : (a?[i] ?? 0) + (b?[i] ?? 0);
        return v;
    }

    private static double[] SessionOf(string name) =>
        Reports.TryGetValue(name, out var r) ? Combine(r.Carried, r.Last) : new double[Count];

    /// <summary>This session's numbers for a player that haven't been moved into a save's totals yet.</summary>
    private static double[] Unfolded(string name, double[] session)
    {
        if (!Folded.TryGetValue(name, out var f)) return session;
        var v = new double[Count];
        for (int i = 0; i < Count; i++)
            v[i] = i == LongestThrow ? (session[i] > f[i] ? session[i] : 0) : Math.Max(0, session[i] - f[i]);
        return v;
    }

    private static string Me => KeyFor(Plugin.Net.LocalId, Connection.LocalName ?? "Host");

    private static string KeyFor(ulong id, string name) =>
        JoinString.TryParseSteamId(id.ToString(), out _) ? id.ToString() : name;

    private static bool IsId(string key) => JoinString.TryParseSteamId(key, out _);

    private static string NameOf(string key) => Names.TryGetValue(key, out var n) && !string.IsNullOrWhiteSpace(n) ? n : key;

    /// <summary>
    /// Host: numbers saved under a player's name (before 0.17.6, or without Steam) move to their Steam account the
    /// first time they're seen with one.
    /// </summary>
    private static void Adopt(string key, string name)
    {
        if (!IsId(key) || string.IsNullOrWhiteSpace(name) || IsId(name)) return;
        bool moved = false;
        foreach (var d in new[] { Saved, SaveBase })
            if (d.Remove(name, out var old)) { d[key] = Combine(d.GetValueOrDefault(key), old); moved = true; }
        if (moved) { _dirty = true; Plugin.Logger.LogInfo($"Stats: {name}'s numbers now follow their Steam account."); }
    }

    private static Dictionary<string, double[]> Sessions()
    {
        var d = new Dictionary<string, double[]> { [Me] = (double[])Mine.Clone() };
        foreach (var name in Reports.Keys) if (name != Me) d[name] = SessionOf(name);
        return d;
    }

    /// <summary>
    /// Host: a new game was started (the world's play time went back down). What was done so far stays in the
    /// all-time numbers; this save's start from zero.
    /// </summary>
    private static void CheckNewSave(WorldService w)
    {
        double play;
        try { play = w.Statistics?.TotalPlaySeconds ?? 0; } catch { return; }
        if (play <= 0) return;
        if (_savePlay > 0 && play + NewSaveSlack < _savePlay)
        {
            foreach (var (name, session) in Sessions())
            {
                Saved[name] = Combine(Saved.GetValueOrDefault(name), Unfolded(name, session));
                Folded[name] = (double[])session.Clone();
            }
            SaveBase.Clear();
            _dirty = true;
            Plugin.Logger.LogInfo("Stats: new save, this save's statistics start from zero (all time kept).");
        }
        if (Math.Abs(play - _savePlay) > 30) _dirty = true;
        _savePlay = play;
    }

    private static void BuildTable()
    {
        var rows = new List<Row>();
        foreach (var (name, session) in Sessions())
        {
            var delta = Unfolded(name, session);
            rows.Add(new Row { Key = name, Name = NameOf(name), Session = Combine(SaveBase.GetValueOrDefault(name), delta), AllTime = Combine(Saved.GetValueOrDefault(name), delta) });
        }
        foreach (var (name, v) in SaveBase)
            if (!rows.Exists(r => r.Key == name)) rows.Add(new Row { Key = name, Name = NameOf(name), Session = (double[])v.Clone(), AllTime = (double[])Saved.GetValueOrDefault(name, v).Clone() });
        foreach (var (name, v) in Saved)
            if (!rows.Exists(r => r.Key == name)) rows.Add(new Row { Key = name, Name = NameOf(name), AllTime = (double[])v.Clone() });
        _table = rows;
        ReadWorld();
    }

    private static void ReadWorld()
    {
        var s = Game.World?.Statistics;
        if (s == null) return;
        var w = new double[WCount];
        w[WFields] = s.FieldsCleared; w[WZones] = s.ZonesUnlocked; w[WChests] = s.ChestsOpened;
        w[WCollectables] = s.CollectablesFound; w[WUpgrades] = s.UpgradesPurchased; w[WRobots] = s.RobotsRecruited;
        w[WPlaySeconds] = s.TotalPlaySeconds;
        foreach (RobotType t in new[] { RobotType.Carrier, RobotType.Plucker, RobotType.Collector })
        {
            var rs = s.GetRobotStatistics(t);
            w[WRobotPulled] += rs.CarrotsPulled; w[WRobotCollected] += rs.CarrotsCollected; w[WRobotSold] += rs.CarrotsSold;
        }
        _worldStats = w;
    }

    private static void SendTable()
    {
        using var ms = new MemoryStream();
        using var wr = new BinaryWriter(ms);
        wr.Write((byte)WCount);
        foreach (var x in _worldStats) wr.Write(x);
        wr.Write((byte)Count);
        wr.Write((byte)Math.Min(_table.Count, 32));
        foreach (var row in _table.Take(32))
        {
            wr.Write(row.Key ?? "");
            wr.Write(row.Name);
            foreach (var x in row.Session) wr.Write(x);
            foreach (var x in row.AllTime) wr.Write(x);
        }
        var b = ms.ToArray();
        var key = Convert.ToBase64String(b);
        if (key == _lastTableMsg) return;
        _lastTableMsg = key;
        Channel.Send(MsgType.StatsTable, b);
    }

    private static void OnTable(byte[] p)
    {
        if (Plugin.Net.Mode != NetMode.Join) return;
        using var r = new BinaryReader(new MemoryStream(p));
        int wn = r.ReadByte();
        var w = new double[WCount];
        for (int i = 0; i < wn; i++) { double x = r.ReadDouble(); if (i < WCount) w[i] = x; }
        int n = r.ReadByte(), rows = r.ReadByte();
        var table = new List<Row>();
        for (int k = 0; k < rows; k++)
        {
            var row = new Row { Key = r.ReadString(), Name = r.ReadString() };
            for (int i = 0; i < n; i++) { double x = r.ReadDouble(); if (i < Count) row.Session[i] = x; }
            for (int i = 0; i < n; i++) { double x = r.ReadDouble(); if (i < Count) row.AllTime[i] = x; }
            table.Add(row);
        }
        _table = table;
        _worldStats = w;
    }

    // ---- Saving (host) -------------------------------------------------------------------------------

    private static double[] Values(string[] parts, int from)
    {
        var v = new double[Count];
        for (int i = from; i < parts.Length && i - from < Count; i++)
            double.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v[i - from]);
        return v;
    }

    private static string Clean(string s) => (s ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

    private static string Join(double[] v) =>
        string.Join("\t", v.Select(x => x.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)));

    private const string KeyHeader = "# key\tname\t";

    /// <summary>Lines are "key, name, numbers" (0.17.6 on, marked by the KeyHeader line) or "name, numbers" (before).</summary>
    private static void LoadInto(string file, Dictionary<string, double[]> into)
    {
        if (!File.Exists(file)) return;
        bool keyed = false;
        foreach (var line in File.ReadAllLines(file))
        {
            if (line.StartsWith(KeyHeader)) { keyed = true; continue; }
            if (line.StartsWith("#") || line.Trim().Length == 0) continue;
            var parts = line.Split('\t');
            if (parts.Length == 2 && parts[0] == "*play")
            {
                double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _savePlay);
                continue;
            }
            if (keyed && parts.Length >= 3)
            {
                into[parts[0]] = Values(parts, 2);
                if (!Names.ContainsKey(parts[0])) Names[parts[0]] = parts[1];
            }
            else if (!keyed && parts.Length >= 2) into[parts[0]] = Values(parts, 1);
        }
    }

    private static void Load()
    {
        try
        {
            LoadInto(_file, Saved);
            LoadInto(_saveFile, SaveBase);
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Stats: couldn't read the statistics files: {e.Message}"); }
    }

    /// <summary>Host: everyone's all-time numbers (as loaded, plus this session).</summary>
    internal static void Save()
    {
        if (_file == null || Plugin.Net.Mode != NetMode.Host) return;
        _dirty = false;
        try
        {
            BuildTable();
            var sb = new StringBuilder("# CarrotCoop statistics, all time, by player's Steam account (written by the host's game)\n");
            sb.Append(KeyHeader + "pulled\tcollected\tcoins\ttargets\tcoin piles\tlongest box throw\tseconds together\t" + string.Join("\t", ToolNames.Select(t => t + " pulled")) + "\n");
            foreach (var row in _table)
                sb.Append(Clean(row.Key)).Append('\t').Append(Clean(row.Name)).Append('\t').Append(Join(row.AllTime)).Append('\n');
            File.WriteAllText(_file, sb.ToString());

            // This save: cleared when a new game starts (*play: the world's play time, to spot that).
            var save = new StringBuilder("# CarrotCoop statistics for the host's current save, by player's Steam account\n" + KeyHeader + "numbers as in CarrotCoop-stats.txt\n");
            save.Append("*play\t").Append(_savePlay.ToString("0", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            foreach (var row in _table)
                if (row.Session.Any(x => x > 0))
                    save.Append(Clean(row.Key)).Append('\t').Append(Clean(row.Name)).Append('\t').Append(Join(row.Session)).Append('\n');
            File.WriteAllText(_saveFile, save.ToString());
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Stats: couldn't save {_file}: {e.Message}"); }
    }

    // ---- The panel -----------------------------------------------------------------------------------

    private static void Panel()
    {
        var kb = Keyboard.current;
        if (Keys.Pressed(kb?[ToggleKey])) { _view = (_view + 1) % 3; _nextDraw = 0; if (_view != 0) StatusPanel.Hide(); }
        if (!HudView.Ready) return;
        if (_view == 0) { if (_drawn) { HudView.SetStats(""); _drawn = false; } return; }
        if (Peer.Now < _nextDraw) return;
        _nextDraw = Peer.Now + 1;
        HudView.SetStats(Compose());
        _drawn = true;
    }

    private static bool _drawn;

    /// <summary>The F8 status panel was opened: it shares the corner.</summary>
    internal static void Hide() { _view = 0; }

    private static string N(double v) => v >= 1e6 ? $"{v / 1e6:0.##}M" : v >= 1e4 ? $"{v / 1e3:0.#}k" : $"{v:#,0}";
    private static string Time(double s) { var t = TimeSpan.FromSeconds(s); return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}m {t.Seconds:00}s"; }

    private static string Compose()
    {
        bool allTime = _view == 2;
        var sb = new StringBuilder();
        void Line(string s, string color = "FFFFFF") => sb.Append($"<mark=#000000BB padding=\"14,14,5,5\"><color=#{color}>{s}</color></mark>\n");
        string Esc(string s) => (s ?? "").Replace("<", "<​");

        List<Row> rows;
        bool solo = _table.Count == 0 || (Plugin.Net.Mode == NetMode.Join && !Together);
        if (solo)
        {
            // Not playing together (yet): our own game's numbers.
            var cur = Read() ?? new double[Count];
            rows = new List<Row> { new Row { Key = Me, Name = Connection.LocalName ?? "You", Session = cur, AllTime = cur } };
            if (Plugin.Net.Mode == NetMode.Host) { BuildTable(); if (_table.Count > 1) rows = _table; }
        }
        else rows = _table;
        var shown = rows.Where(r => !allTime ? r.Session.Any(x => x > 0) || r.Key == Me : true).Take(6).ToList();
        if (shown.Count == 0) shown = rows.Take(6).ToList();

        Line($"Statistics: {(allTime ? "all time, every save" : "this save")}, playing together   ({ToggleKey}: {(allTime ? "hide" : "all time")})", "9BE37B");
        const int first = 13, width = 8;
        var head = new StringBuilder();
        for (int c = 0; c < shown.Count; c++) head.Append($"<pos={first + c * width}em>{Esc(Trunc(shown[c].Name, 9))}");
        if (shown.Count > 1) head.Append($"<pos={first + shown.Count * width}em>Team");
        Line(head.ToString(), "FFD966");

        void Stat(string label, int i, Func<double, string> fmt, bool max = false)
        {
            var l = new StringBuilder(label);
            double team = 0;
            for (int c = 0; c < shown.Count; c++)
            {
                double v = (allTime ? shown[c].AllTime : shown[c].Session)[i];
                team = max ? Math.Max(team, v) : team + v;
                l.Append($"<pos={first + c * width}em>{fmt(v)}");
            }
            if (shown.Count > 1)
            {
                if (i == Seconds) team = shown.Max(r => (allTime ? r.AllTime : r.Session)[i]);
                l.Append($"<pos={first + shown.Count * width}em>{fmt(team)}");
            }
            Line(l.ToString());
        }
        Stat("Carrots pulled", Pulled, N);
        Stat("Collected", Collected, N);
        Stat("Coins earned", Coins, N);
        Stat("Targets", Targets, N);
        Stat("Coin piles", CoinPiles, N);
        Stat("Longest throw", LongestThrow, v => v > 0 ? $"{v:0.#} m" : "-", max: true);
        if (!solo) Stat("Time together", Seconds, Time);
        var fav = new StringBuilder("Favourite tool");
        for (int c = 0; c < shown.Count; c++)
        {
            var v = allTime ? shown[c].AllTime : shown[c].Session;
            int best = -1; double bv = 0;
            for (int t = 0; t < ToolCount; t++) if (v[ToolBase + t] > bv) { bv = v[ToolBase + t]; best = t; }
            fav.Append($"<pos={first + c * width}em>{(best >= 0 ? Trunc(ToolNames[best], 9) : "-")}");
        }
        Line(fav.ToString());

        var w = Plugin.Net.Mode == NetMode.Join && !solo ? _worldStats : ReadWorldNow();
        if (w != null)
        {
            Line($"World{(Plugin.Net.Mode == NetMode.Join && !solo ? " (host's save)" : "")}: {N(w[WFields])} fields cleared, {N(w[WZones])} zones, {N(w[WChests])} chests, {N(w[WCollectables])} collectables, {N(w[WUpgrades])} upgrades", "CCCCCC");
            Line($"Robots: {N(w[WRobots])} recruited, {N(w[WRobotPulled])} pulled, {N(w[WRobotCollected])} collected, {N(w[WRobotSold])} sold.   Played: {Time(w[WPlaySeconds])}", "CCCCCC");
        }
        return sb.ToString();
    }

    /// <summary>Joiner: the host's world play time, from the table (0 until it arrives).</summary>
    internal static double HostPlaySeconds => Plugin.Net.Mode == NetMode.Join && _table.Count > 0 ? _worldStats[WPlaySeconds] : 0;

    private static double[] ReadWorldNow() { ReadWorld(); return _worldStats; }
    private static string Trunc(string s, int n) => s.Length <= n ? s : s.Substring(0, n - 1) + ".";
}
