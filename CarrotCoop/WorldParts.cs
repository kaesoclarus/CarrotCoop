using System;
using System.Collections.Generic;
using System.IO;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// The rest of the world that changes: collectables, energy balls delivered to great gates, elevators, doors, fountains
/// (and the bonus they give, which the whole team gets), and the tutorial being over.
///
/// Polled like the unlocks: when something changes in one game, its new state goes to everyone, and they apply it
/// through the game's own methods. The last change wins. A joiner first gets the host's state of everything.
/// </summary>
internal static class WorldParts
{
    private const double ScanInterval = 15, PollInterval = 0.2, SyncRetry = 3;

    private sealed class Kind
    {
        public byte Code;
        public Il2CppSystem.Type Type;
        public Func<Component, byte[]> Token;             // changes exactly when there's something to tell
        public Func<Component, byte[]> State;             // what to send (null: the token)
        public Action<Component, BinaryReader, bool> Set; // bool: joining (put it there at once)
        public bool OneWay;                               // only worth telling when the token isn't empty
    }

    private sealed class Local { public Kind K; public Component C; public byte[] Last; }

    private static readonly Dictionary<byte, Kind> Kinds = new();
    private static readonly Dictionary<(byte, string), Local> All = new();
    private static readonly Dictionary<(byte, string), byte[]> Waiting = new(); // not loaded here yet
    private static readonly Dictionary<int, float> Bonuses = new();             // type -> when it runs out (Peer.Now)
    private static IntPtr _player;
    private static NetMode _mode;
    private static bool _ready, _stopped, _tutorialDone;
    private static double _nextScan, _nextPoll, _nextSync;
    private static int _logBudget = 60;

    private const byte BonusKind = 200, TutorialKind = 201;

    private static ReliableChannel Channel => Plugin.Reliable;
    private static bool IsHost => Plugin.Net.Mode == NetMode.Host;
    private static bool IsJoiner => Plugin.Net.Mode == NetMode.Join;

    public static string StatusLine() =>
        _stopped ? "World parts: stopped after an error (see log)"
        : !_ready ? (IsJoiner ? "World parts: waiting for the host" : "World parts: not loaded yet")
        : "World parts: in sync" + (Waiting.Count > 0 ? $", {Waiting.Count} waiting" : "");

    private static void Add<T>(byte code, bool oneWay, Func<T, byte[]> token, Func<T, byte[]> state, Action<T, BinaryReader, bool> set) where T : Component =>
        Kinds[code] = new Kind
        {
            Code = code, Type = Il2CppType.Of<T>(), OneWay = oneWay,
            Token = c => token(c.Cast<T>()),
            State = state == null ? null : c => state(c.Cast<T>()),
            Set = (c, r, joining) => set(c.Cast<T>(), r, joining),
        };

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        write(w);
        return ms.ToArray();
    }

    private static readonly byte[] Nothing = Array.Empty<byte>();

    public static void Register(ReliableChannel ch)
    {
        Add<Collectable>(1, true, c => c.IsCollected ? new byte[] { 1 } : Nothing, null, (c, r, _) =>
        {
            if (c.IsCollected) return;
            c.IsCollected = true;
            c.gameObject.SetActive(false);
            Game.World.NotifyCollectableCollected(); // puts it on the stand
        });
        Add<EnergyBall>(2, true, b =>
        {
            var d = b.CaptureDelivery();
            return d == null || string.IsNullOrEmpty(d.GateId) ? Nothing : Bytes(w => { w.Write(d.GateId); w.Write(d.SocketIndex); });
        }, null, (b, r, _) =>
        {
            string gateId = r.ReadString();
            int socket = r.ReadInt32();
            if (b.CaptureDelivery() is { } have && !string.IsNullOrEmpty(have.GateId)) return;
            foreach (var g in GreatGate.ALL)
                if (g != null && WorldSaveId.For(g) == gateId) { b.RestoreDelivery(g, socket); return; }
            throw new InvalidOperationException("its gate isn't loaded here");
        });
        // Elevators: where they're headed, and whether they're switched on (in the full game an elevator stays off
        // until someone first pulls its lever, and that only switches it on in their own game).
        Add<ElevatorPlatform>(3, false, e => Bytes(w => { w.Write(e._targetIndex); w.Write(e.enabled); }), e => Bytes(w =>
        {
            w.Write(e._targetIndex);
            var p = e._rigidbody.position;
            w.Write(p.x); w.Write(p.y); w.Write(p.z);
            w.Write(e.enabled);
        }), (e, r, joining) =>
        {
            int target = r.ReadInt32();
            var p = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            bool on = r.BaseStream.Position < r.BaseStream.Length ? r.ReadBoolean() : true; // 0.16 and older: on
            int n = e._targets?.Length ?? 0;
            if (target < 0 || target >= n) return;
            if (on && !e.enabled) e.enabled = true;
            if (joining && float.IsFinite(p.x + p.y + p.z))
            {
                var s = e.Capture();
                s.Position = p;
                s.Velocity = Vector3.zero;
                s.TargetIndex = target;
                s.Enabled = on || s.Enabled;
                e.Restore(s);
                if (on && !e.enabled) e.enabled = true;
                return;
            }
            if (e._targetIndex != target) e.SetTargetIndex(target); // starts it moving, with sound
        });
        Add<Door>(4, false, d => Bytes(w => { w.Write(d._isOpen); Write(w, d.Capture().TargetLocalRotation); }), null, (d, r, joining) =>
        {
            var s = d.Capture();
            s.IsOpen = r.ReadBoolean();
            s.TargetLocalRotation = ReadRotation(r);
            d.Restore(s); // it swings there by itself
        });
        Add<DoorHinge>(5, false, d => Bytes(w => { w.Write(d._isOpen); w.Write(d.Capture().HingeTargetAngle); }), null, (d, r, joining) =>
        {
            var s = d.Capture();
            s.IsOpen = r.ReadBoolean();
            s.HingeTargetAngle = r.ReadSingle();
            d.Restore(s);
        });
        Add<Fountain>(6, false, f => Bytes(w => w.Write(f._refillAt)), f => Bytes(w => w.Write(f._refillAt - Time.time)), (f, r, joining) =>
        {
            float left = r.ReadSingle();
            if (!float.IsFinite(left) || left > 36000) return;
            f._refillAt = Time.time + left;
            f.RefreshVisuals();
        });

        ch.On(MsgType.WorldPart, p => { if (!_stopped) OnPart(p); });
        ch.On(MsgType.WorldPartSync, _ => { if (!_stopped) OnSync(); });
        ch.On(MsgType.WorldPartList, p => { if (!_stopped) OnList(p); });
    }

    private static void Write(BinaryWriter w, SerializableQuaternion s)
    {
        Quaternion q = s;
        w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
    }

    private static Quaternion ReadRotation(BinaryReader r)
    {
        var q = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        float n = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
        if (!float.IsFinite(n) || n < 0.5f || n > 1.5f) throw new InvalidDataException("bad rotation");
        return q;
    }

    public static void Stop() => _stopped = true;

    public static void RequestResync()
    {
        if (!IsJoiner) return;
        _ready = false;
        _nextSync = 0;
    }

    // ---- Per frame -----------------------------------------------------------------------------------

    public static void Tick(PlayerCharacter player)
    {
        if (_player != player.Pointer || _mode != Plugin.Net.Mode)
        {
            _player = player.Pointer;
            _mode = Plugin.Net.Mode;
            All.Clear(); Waiting.Clear(); Bonuses.Clear();
            _ready = _tutorialDone = false;
            _nextScan = _nextSync = 0;
            _scanned = false;
        }
        double now = Peer.Now;
        if (_stopped || !(IsHost || IsJoiner) || Game.World == null || Economy.LocalInventory == null || now < Economy.ReadyAt) return;
        if (now >= _nextScan)
        {
            // The first time every kind; then one kind at a time, spread over the interval (no hitch).
            bool first = !_scanned;
            _nextScan = now + (first ? ScanInterval : ScanInterval / Math.Max(1, Kinds.Count));
            Scan(first);
            _scanned = true;
        }
        if (IsHost && !_ready) { _ready = true; _tutorialDone = TutorialDone(); ReadBonuses(false); }
        if (IsJoiner && !_ready && now >= _nextSync) { _nextSync = now + SyncRetry; Channel.Send(MsgType.WorldPartSync, Nothing); }
        if (!_ready || now < _nextPoll) return;
        _nextPoll = now + PollInterval;

        foreach (var (key, l) in All)
        {
            if (!Alive(l.C)) continue;
            byte[] t;
            try { t = l.K.Token(l.C); } catch { continue; }
            if (t.AsSpan().SequenceEqual(l.Last)) continue;
            l.Last = t;
            if (l.K.OneWay && t.Length == 0) continue;
            Send(key, l);
        }
        ReadBonuses(true);
        if (!_tutorialDone && TutorialDone())
        {
            _tutorialDone = true;
            Channel.Send(MsgType.WorldPart, Encode(TutorialKind, "", new byte[] { 1 }));
        }
        if (Waiting.Count > 0)
            foreach (var key in new List<(byte, string)>(Waiting.Keys))
                if (Apply(key, Waiting[key], false)) Waiting.Remove(key);
    }

    private static bool _scanned;
    private static int _scanKind;

    private static void Scan(bool all)
    {
        var tracked = new HashSet<(byte, IntPtr)>();
        foreach (var (key, l) in All) if (Alive(l.C)) tracked.Add((key.Item1, l.C.Pointer));
        var list = new List<Kind>(Kinds.Values);
        if (!all && list.Count > 0) { _scanKind = (_scanKind + 1) % list.Count; list = new List<Kind> { list[_scanKind] }; }
        foreach (var k in list)
        {
            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<Object> found;
            try { found = Resources.FindObjectsOfTypeAll(k.Type); }
            catch (Exception e) { Log($"World parts: scan {k.Code} failed: {e.Message}"); continue; }
            foreach (var o in found)
            {
                var c = o.TryCast<Component>();
                if (c == null || tracked.Contains((k.Code, c.Pointer)) || !c.gameObject.scene.IsValid()) continue;
                var key = (k.Code, Unlocks.IdOf(c));
                if (All.TryGetValue(key, out var old) && Alive(old.C) && old.C.Pointer == c.Pointer) continue;
                try { All[key] = new Local { K = k, C = c, Last = k.Token(c) }; }
                catch { /* not initialised yet: next scan */ }
            }
        }
    }

    // ---- Bonuses and the tutorial --------------------------------------------------------------------

    /// <summary>A fountain's bonus goes to everyone, since its cooldown does too.</summary>
    private static void ReadBonuses(bool tell)
    {
        var list = Game.World.Bonus?.CaptureTimedBonuses();
        if (list == null) return;
        for (int i = 0; i < list.Count; i++)
        {
            var b = list[i];
            float until = (float)Peer.Now + b.Remaining;
            int type = (int)b.Type;
            bool longer = !Bonuses.TryGetValue(type, out var had) || until > had + 2f;
            Bonuses[type] = until;
            if (longer && tell)
                Channel.Send(MsgType.WorldPart, Encode(BonusKind, "", Bytes(w => { w.Write(type); w.Write(b.Value); w.Write(b.Remaining); })));
        }
    }

    private static void ApplyBonus(BinaryReader r)
    {
        int type = r.ReadInt32();
        float value = r.ReadSingle(), left = r.ReadSingle();
        if (type < 0 || type > (int)BonusType.HarvestRate || !float.IsFinite(value) || !(left > 0 && left < 36000)) return;
        Bonuses[type] = (float)Peer.Now + left;
        Game.World.Bonus.AddTimedBonus((BonusType)type, value, left);
    }

    private static bool TutorialDone()
    {
        try { return Game.World.Tutorial != null && Game.World.Tutorial.CurrentStep == null && !Game.World.Tutorial.IsCutsceneActive; }
        catch { return false; }
    }

    private static void FinishTutorial()
    {
        if (_tutorialDone) return;
        _tutorialDone = true;
        if (TutorialDone()) return;
        Game.World.Tutorial.SkipTutorial();
        Log("World parts: skipped the tutorial, the team is past it.");
    }

    // ---- Wire ----------------------------------------------------------------------------------------

    private static byte[] Encode(byte kind, string id, byte[] state) => Bytes(w => { w.Write(kind); w.Write(id); w.Write((ushort)state.Length); w.Write(state); });

    private static void Send((byte, string) key, Local l) =>
        Channel.Send(MsgType.WorldPart, Encode(key.Item1, key.Item2, l.K.State?.Invoke(l.C) ?? l.Last));

    private static (byte Kind, string Id, byte[] State) Decode(BinaryReader r)
    {
        byte k = r.ReadByte();
        string id = r.ReadString();
        return (k, id, r.ReadBytes(r.ReadUInt16()));
    }

    private static void OnPart(byte[] p)
    {
        if (!_ready) return;
        var (k, id, state) = Decode(new BinaryReader(new MemoryStream(p)));
        Take(k, id, state, joining: false);
    }

    private static void Take(byte k, string id, byte[] state, bool joining)
    {
        if (k == BonusKind) { ApplyBonus(new BinaryReader(new MemoryStream(state))); return; }
        if (k == TutorialKind) { FinishTutorial(); return; }
        if (!Kinds.ContainsKey(k)) return; // a newer version's
        if (!Apply((k, id), state, joining)) Waiting[(k, id)] = state;
        else Waiting.Remove((k, id));
    }

    private static bool Apply((byte, string) key, byte[] state, bool joining)
    {
        if (!All.TryGetValue(key, out var l) || !Alive(l.C)) return false;
        try { l.K.Set(l.C, new BinaryReader(new MemoryStream(state)), joining); }
        catch (Exception e) { Log($"World parts: couldn't apply kind {key.Item1}: {e.Message}"); }
        try { l.Last = l.K.Token(l.C); } catch { } // what we have now isn't news to anyone
        return true;
    }

    private static void OnSync()
    {
        var to = Channel.From;
        if (!IsHost || !_ready || to == null) return;
        var parts = new List<byte[]>();
        foreach (var (key, l) in All)
        {
            if (!Alive(l.C)) continue;
            try
            {
                var t = l.K.Token(l.C);
                if (l.K.OneWay && t.Length == 0) continue;
                parts.Add(Encode(key.Item1, key.Item2, l.K.State?.Invoke(l.C) ?? t));
            }
            catch { }
        }
        if (TutorialDone()) parts.Add(Encode(TutorialKind, "", new byte[] { 1 }));

        int at = 0;
        do
        {
            int start = at, size = 0;
            while (at < parts.Count && (at == start || size + parts[at].Length < 900)) size += parts[at++].Length;
            int from = start, to2 = at;
            Channel.SendTo(to, MsgType.WorldPartList, Bytes(w =>
            {
                w.Write(to2 >= parts.Count);
                w.Write((ushort)(to2 - from));
                for (int i = from; i < to2; i++) w.Write(parts[i]);
            }));
        } while (at < parts.Count);
    }

    private static void OnList(byte[] p)
    {
        if (!IsJoiner || Game.World == null || Economy.LocalInventory == null || Peer.Now < Economy.ReadyAt || All.Count == 0) return;
        using var r = new BinaryReader(new MemoryStream(p));
        bool last = r.ReadBoolean();
        int n = r.ReadUInt16();
        for (int i = 0; i < n; i++)
        {
            var (k, id, state) = Decode(r);
            Take(k, id, state, joining: true);
        }
        if (!last || _ready) return;
        // Whatever still differs is our own save's: not news.
        foreach (var l in All.Values) if (Alive(l.C)) try { l.Last = l.K.Token(l.C); } catch { }
        ReadBonuses(false);
        _ready = true;
        Log($"World parts: synced {All.Count} with the host.");
    }

    private static bool Alive(Component c) => c != null && !c.WasCollected && c;
    private static void Log(string s) { if (_logBudget-- > 0) Plugin.Logger.LogInfo(s); }
}
