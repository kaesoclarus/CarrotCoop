using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace CarrotCoop;

/// <summary>
/// Testing aid: a joiner's BepInEx log goes to the host while they play, so the host has everyone's log after a
/// session (BepInEx\CarrotCoop-logs\Name-date.log) without anyone having to send files. The joiner's game sends what's
/// new in its LogOutput.log in small compressed slices, a few at a time, while connected; the host appends them to one
/// file per player per game launch. Joiners switch it off with Network/ShareLogWithHost, hosts with
/// Network/KeepPlayerLogs. Meant for while the mod is being tested, not forever.
/// Wire (MsgType.LogShare, not relayed): [byte 1][uint logId][long offset][gzip of that slice of the log].
/// </summary>
internal static class LogShare
{
    private const int Slice = 6 * 1024;              // raw bytes per message (about 1 KB compressed)
    private const long FirstBackLog = 3L * 1024 * 1024; // to a new host: at most the last 3 MB of this launch's log
    private const int MaxInFlight = 6;               // unacknowledged messages to the host before we wait
    private const int PerSecond = 20;
    private const int KeepFiles = 60;

    internal static bool Share = true, Keep = true;

    private static readonly uint LogId = (uint)new Random().Next(1, int.MaxValue);
    private static ReliableChannel Channel => Plugin.Reliable;
    private static bool _registered, _stopped, _told;
    private static uint _host;                       // the host session we're sending to
    private static long _offset;
    private static int _budget;
    private static double _budgetAt, _nextLook;
    private static int _errors;

    private sealed class Incoming { public FileStream File; public long Next; public string Path; }
    private static readonly Dictionary<(uint Session, uint LogId), Incoming> Files = new();

    public static void Register(Peer net, ReliableChannel ch)
    {
        ch.On(MsgType.LogShare, OnSlice);
        net.LinkRemoved += l => CloseFrom(l.RemoteSession);
        _registered = true;
    }

    private static string OwnLog => Path.Combine(BepInEx.Paths.BepInExRootPath, "LogOutput.log");

    // ---- Joiner: send ---------------------------------------------------------------------------------

    /// <summary>Every frame (from the game's own update, so also outside the world).</summary>
    public static void Tick()
    {
        if (!_registered || _stopped) return;
        try
        {
            var net = Plugin.Net;
            if (!Share || net.Mode != NetMode.Join) { _host = 0; return; }
            Link host = null;
            foreach (var l in net.Links) if (l.RemoteSession != 0) { host = l; break; }
            if (host == null) return;

            double now = Peer.Now;
            if (host.RemoteSession != _host)
            {
                _host = host.RemoteSession;
                long len = new FileInfo(OwnLog).Length;
                _offset = Math.Max(0, len - FirstBackLog);
                if (!_told)
                {
                    _told = true;
                    Plugin.Logger.LogInfo("Sharing this log with the host while connected, to help fix bugs (Network/ShareLogWithHost).");
                }
            }
            if (now < _nextLook) return;
            if (now >= _budgetAt) { _budgetAt = now + 1; _budget = PerSecond; }
            while (_budget > 0 && host.Unacked.Count < MaxInFlight)
            {
                var slice = ReadSlice(out long at);
                if (slice == null) { _nextLook = now + 2; return; } // nothing new: look again in a moment
                Channel.SendTo(host, MsgType.LogShare, Encode(at, slice));
                _budget--;
            }
        }
        catch (Exception e) { Fail(e); }
    }

    /// <summary>The next whole lines of our log after _offset (up to Slice bytes), or null.</summary>
    private static byte[] ReadSlice(out long at)
    {
        at = _offset;
        using var f = new FileStream(OwnLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (f.Length < _offset) _offset = at = 0; // a new log (the game restarted it)
        if (f.Length <= _offset) return null;
        f.Position = _offset;
        var buf = new byte[(int)Math.Min(Slice, f.Length - _offset)];
        int n = f.Read(buf, 0, buf.Length);
        int end = Array.LastIndexOf(buf, (byte)'\n', n - 1);
        if (end < 0)
        {
            if (n < Slice) return null;   // half a line: wait for the rest
            end = n - 1;                  // one very long line: send it in pieces
        }
        var slice = new byte[end + 1];
        Array.Copy(buf, slice, slice.Length);
        _offset += slice.Length;
        return slice;
    }

    private static byte[] Encode(long at, byte[] raw)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(1);
        ms.Write(BitConverter.GetBytes(LogId));
        ms.Write(BitConverter.GetBytes(at));
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    // ---- Host: keep ----------------------------------------------------------------------------------

    private static void OnSlice(byte[] p)
    {
        if (!Keep || _stopped || Plugin.Net.Mode != NetMode.Host) return;
        var from = Channel.From;
        if (from == null || p == null || p.Length < 13 || p[0] != 1) return;
        try
        {
            uint logId = BitConverter.ToUInt32(p, 1);
            long at = BitConverter.ToInt64(p, 5);
            byte[] raw;
            using (var gz = new GZipStream(new MemoryStream(p, 13, p.Length - 13), CompressionMode.Decompress))
            using (var outMs = new MemoryStream())
            {
                var b = new byte[8192];
                int n;
                while ((n = gz.Read(b, 0, b.Length)) > 0)
                {
                    outMs.Write(b, 0, n);
                    if (outMs.Length > Slice * 2) return; // not what we send
                }
                raw = outMs.ToArray();
            }
            var key = (from.RemoteSession, logId);
            if (!Files.TryGetValue(key, out var inc) || inc.File == null)
            {
                inc = Open(from.RemoteSession, at);
                Files[key] = inc;
            }
            if (at < inc.Next) return; // already have it
            if (at > inc.Next && inc.Next > 0)
            {
                var gap = Encoding.UTF8.GetBytes($"\n[CarrotCoop: {at - inc.Next} bytes of this log weren't received]\n");
                inc.File.Write(gap, 0, gap.Length);
            }
            inc.File.Write(raw, 0, raw.Length);
            inc.File.Flush();
            inc.Next = at + raw.Length;
        }
        catch (Exception e) { Fail(e); }
    }

    private static Incoming Open(uint session, long at)
    {
        string dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "CarrotCoop-logs");
        Directory.CreateDirectory(dir);
        Prune(dir);
        string name = Safe(Connection.NameOf(session));
        string path = Path.Combine(dir, $"{name}-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
        var f = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        var head = Encoding.UTF8.GetBytes(
            $"[CarrotCoop: {Connection.NameOf(session)}'s BepInEx log, sent to this host while they played. " +
            (at > 0 ? $"Starts {at} bytes into their log.]\n" : "From the start of their log.]\n"));
        f.Write(head, 0, head.Length);
        Plugin.Logger.LogInfo($"Saving {Connection.NameOf(session)}'s log to {path}");
        return new Incoming { File = f, Next = at, Path = path };
    }

    private static void CloseFrom(uint session)
    {
        foreach (var (k, inc) in new Dictionary<(uint, uint), Incoming>(Files))
        {
            if (k.Item1 != session) continue;
            try { inc.File?.Dispose(); } catch { }
            Files.Remove(k);
        }
        if (session == _host) _host = 0;
    }

    private static void Prune(string dir)
    {
        try
        {
            var all = new DirectoryInfo(dir).GetFiles("*.log");
            if (all.Length < KeepFiles) return;
            Array.Sort(all, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            for (int i = 0; i <= all.Length - KeepFiles; i++)
                try { all[i].Delete(); } catch { }
        }
        catch { }
    }

    private static string Safe(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "player";
        var sb = new StringBuilder();
        foreach (var c in s) sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
        return sb.Length > 40 ? sb.ToString(0, 40) : sb.ToString();
    }

    private static void Fail(Exception e)
    {
        if (_errors++ < 3) Plugin.Logger.LogWarning($"Log sharing: {e.Message}");
        if (_errors > 20)
        {
            _stopped = true;
            foreach (var inc in Files.Values) try { inc.File?.Dispose(); } catch { }
            Files.Clear();
            Plugin.Logger.LogWarning("Log sharing stopped after repeated errors.");
        }
    }
}
