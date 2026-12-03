using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using QuadrillionCarrots;
using UnityEngine;

namespace CarrotCoop;

/// <summary>
/// Carrot boxes, shared: everyone sees, carries, throws and sells the same boxes.
///
/// The host decides who owns each box (<see cref="BoxTable"/>). A free box belongs to the host's game, which runs its
/// physics; everyone else shows a copy that follows it. To pick one up, a joiner asks first and lifts it only once the
/// host says yes (a moment later), so two players can't both end up with it. A box a joiner throws is simulated by
/// that joiner until it comes to rest, then it goes back to the host. Only the game that owns a box can sell it, so it
/// pays out once; the coins arrive through the team wallet like any sale.
///
/// Boxes are found by polling the game's own list. Three hooks: a box is being despawned (sold), sold, or picked up.
/// </summary>
internal static class Boxes
{
    private const double ScanInterval = 0.1;       // new boxes, who's carrying what, positions to send
    private const double EnforceInterval = 0.5;    // keep copies from being simulated here
    private const double SyncRetry = 3;
    private const double RestSeconds = 0.6;        // a thrown box this long without moving has come to rest
    private const double MaxFlySeconds = 15;       // ...or this long after the throw at the latest (bobbing in water)
    private const double ClaimTimeout = 3;
    private const double GrantWait = 2;
    private const float FollowSpeed = 14f;
    private const float SnapDistance = 6f;         // further off than this: jump instead of gliding
    private static readonly Vector3 CarryOffset = new(0, 1.0f, 0.9f); // in front of the carrier's ghost

    private sealed class Local
    {
        public CarrotBox Box;
        public BoxEntry E;
        public bool Mine;           // this game simulates it and may sell it
        public bool Confirmed;      // joiner: the host knows it
        public bool Releasing;      // joiner: told the host we let go, waiting for it to take over
        public bool Flying;         // joiner: thrown by us, not at rest yet
        public double FlyingSince, MovedAt;
        public Vector3 LastPos;     // last seen (rest detection) / sent position
        public Quaternion LastRot;
        public bool WasMoving;
        public double WaitingSince; // joiner: the host thinks we carry it, but we don't (yet)
        public Vector3 Target;
        public Quaternion TargetRot;
    }

    private static readonly Dictionary<ulong, Local> ById = new();
    private static readonly Dictionary<IntPtr, ulong> ByPtr = new();
    private static readonly BoxTable Table = new();                    // host
    private static readonly Dictionary<Link, uint> Sessions = new();   // host: to notice a joiner's game restarting
    private static readonly HashSet<ulong> Sold = new();               // joiner: sold here; late news doesn't bring them back
    private static readonly List<BoxPose> Outgoing = new();

    private static IntPtr _player;
    private static NetMode _mode;
    private static bool _ready;        // host: baseline taken; joiner: synced with the host
    private static bool _fresh = true; // joiner: first sync in this world, so our own save's boxes go away
    private static bool _stopped, _bypass;
    private static HashSet<ulong> _seen;
    private static uint _counter;
    private static ulong _carried, _claim;
    private static double _claimAt, _nextScan, _nextEnforce, _nextSync;
    private static int _logBudget = 60;

    private static ReliableChannel Channel => Plugin.Reliable;
    private static uint Me => Plugin.Reliable.Session;
    private static bool IsHost => Plugin.Net.Mode == NetMode.Host;
    private static bool IsJoiner => Plugin.Net.Mode == NetMode.Join;

    public static string StatusLine()
    {
        if (_stopped) return "Boxes: stopped after an error (see log)";
        if (!_ready) return IsJoiner ? "Boxes: waiting for the host" : "Boxes: not loaded yet";
        int mine = 0, carried = 0;
        foreach (var l in ById.Values) { if (l.Mine) mine++; if (l.E.Hold == BoxHold.Player) carried++; }
        return $"Boxes: {ById.Count} shared, {mine} run by this game, {carried} being carried";
    }

    public static void Register(Peer net, ReliableChannel ch)
    {
        ch.On(MsgType.BoxSync, Guard(OnSync));
        ch.On(MsgType.BoxNew, Guard(OnNew));
        ch.On(MsgType.BoxClaim, Guard(OnClaim));
        ch.On(MsgType.BoxAction, Guard(OnAction));
        ch.On(MsgType.BoxState, Guard(OnState));
        ch.On(MsgType.BoxGrant, Guard(OnGrant));
        ch.On(MsgType.BoxGone, Guard(OnGone));
        ch.On(MsgType.BoxPush, Guard(OnPush));
        net.LinkSessionChanged += (l, first) =>
        {
            if (!first && Sessions.TryGetValue(l, out var old)) TakeBack(old);
            Sessions[l] = l.RemoteSession;
        };
        net.LinkRemoved += l =>
        {
            Sessions.Remove(l);
            TakeBack(l.RemoteSession);
        };
    }

    private static Action<byte[]> Guard(Action<byte[]> f) => p => { if (!_stopped) f(p); };

    /// <summary>After an error: stop doing anything, but keep refusing to sell boxes that aren't ours.</summary>
    public static void Stop() => _stopped = true;

    /// <summary>Joiner: messages may have been missed; ask for the whole list again.</summary>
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
            // A world (re)load, or we switched from hosting to joining: start over.
            _player = player.Pointer;
            _mode = Plugin.Net.Mode;
            ById.Clear(); ByPtr.Clear(); Table.Clear(); Sold.Clear();
            _ready = false; _fresh = true; _seen = null; _carried = _claim = 0; _nextSync = 0;
        }
        if (_stopped || !(IsHost || IsJoiner)) return;
        double now = Peer.Now;
        var inv = Economy.LocalInventory;
        var world = Game.World;
        if (now < Economy.ReadyAt || inv == null || world == null || world.CarrotBoxes == null) return;

        if (IsJoiner && !_ready && now >= _nextSync)
        {
            _nextSync = now + SyncRetry;
            Channel.Send(MsgType.BoxSync, new[] { (byte)(_fresh ? 1 : 0) });
        }
        if (IsHost && !_ready)
        {
            Scan(world, inv, now);
            _ready = true;
            Log($"Boxes: tracking {ById.Count}.");
            SendFull(null); // joiners who were already here when the host's world reloaded
        }

        ReadPoses();
        if (!_ready && ById.Count == 0) return;

        if (IsJoiner) PollCarried(inv, now);
        if (_ready && now >= _nextScan)
        {
            _nextScan = now + ScanInterval;
            Scan(world, inv, now);
            SendPoses(inv, now);
        }
        if (IsJoiner) TickClaims(inv, now);

        bool enforce = now >= _nextEnforce;
        if (enforce) _nextEnforce = now + EnforceInterval;
        Follow(enforce);
        if (IsJoiner && _ready) TickPush(player, now);
    }

    // ---- Pushing a box by walking into it ------------------------------------------------------------
    // A joiner's copy of a free box is solid but doesn't move, so walking into it would only stop you. Instead the
    // joiner tells the host, whose game moves the real box, never faster than the player walks.

    private const float PushReach = 0.7f;        // from the player's middle to the box's surface
    private const float MinPushSpeed = 0.5f;
    private const double PushEvery = 0.1;
    private static Vector3 _lastPlayerPos;
    private static Vector3 _playerVel;
    private static double _nextPush;

    private static void TickPush(PlayerCharacter player, double now)
    {
        var pos = player.transform.position;
        float dt = Mathf.Max(Time.deltaTime, 1e-4f);
        var v = (pos - _lastPlayerPos) / dt;
        _lastPlayerPos = pos;
        if (v.sqrMagnitude > 30 * 30) v = Vector3.zero; // teleported
        _playerVel = Vector3.Lerp(_playerVel, v, 1f - Mathf.Exp(-15f * dt));
        if (now < _nextPush) return;
        var flat = new Vector3(_playerVel.x, 0, _playerVel.z);
        if (flat.magnitude < MinPushSpeed) return;
        var middle = pos + Vector3.up * 0.9f;
        foreach (var l in ById.Values)
        {
            if (l.Mine || l.E.Hold != BoxHold.Free || l.E.Owner != 0 || !Alive(l.Box)) continue;
            var c = l.Box.PhysicsCollider;
            if (c == null || !c.enabled) continue;
            var closest = c.bounds.ClosestPoint(middle);
            var to = closest - middle; to.y = 0;
            if (to.magnitude > PushReach || Vector3.Dot(flat, l.Box.transform.position - pos) <= 0) continue;
            _nextPush = now + PushEvery;
            Channel.Send(MsgType.BoxPush, BoxWire.EncodePush(l.E.Id, flat.x, flat.z, pos.x, pos.y, pos.z));
            return; // one box at a time
        }
    }

    private static void OnPush(byte[] p)
    {
        if (!IsHost || !_ready) return;
        if (!BoxWire.TryDecodePush(p, out var id, out var vx, out var vz, out var px, out var py, out var pz)) return;
        var vel = new Vector3(vx, 0, vz);
        var from = new Vector3(px, py, pz);
        if (!ById.TryGetValue(id, out var l) || !l.Mine || l.E.Hold != BoxHold.Free || !Alive(l.Box)) return;
        var rb = l.Box.Rigidbody;
        if (rb == null || rb.isKinematic) return;
        if ((l.Box.transform.position - from).sqrMagnitude > 4 * 4) return; // not near it here: stale or made up
        float speed = Mathf.Min(vel.magnitude, 8f);
        if (speed < 0.01f) return;
        var dir = vel / vel.magnitude;
        // Bring the box's speed along the push up to the player's (no more), as walking into it would.
        float along = Vector3.Dot(rb.linearVelocity, dir);
        float add = speed - along;
        if (add <= 0) return;
        rb.WakeUp();
        rb.AddForce(dir * Mathf.Min(add, speed) * 0.8f, ForceMode.VelocityChange);
    }

    /// <summary>Find boxes the game made since last time (a full inventory, a drone, the loaded save).</summary>
    private static void Scan(WorldService world, Inventory inv, double now)
    {
        var list = world.CarrotBoxes;
        for (int i = 0; i < list.Count; i++)
        {
            var b = list[i];
            if (b == null || ByPtr.ContainsKey(b.Pointer) || b.Amount <= 0) continue;
            var e = new BoxEntry { Id = ((ulong)Me << 32) | ++_counter, Amount = b.Amount, Fields = ToArray(b.CarrotsByField) };
            e.SetPose(PoseOf(b));
            e.Hold = HoldOf(b, inv);
            var l = new Local { Box = b, E = e, Mine = true, MovedAt = now };
            if (IsHost) Table.Add(e);
            else
            {
                e.Owner = Me;
                if (e.Hold == BoxHold.Free) StartFlying(l, now);
            }
            Track(l);
            if (!_ready) continue; // host baseline: the full list follows
            if (IsHost) Broadcast(e);
            else Channel.Send(MsgType.BoxNew, BoxWire.EncodeOne(e));
            Log($"Boxes: new box with {e.Amount} carrots.");
        }
    }

    private static void SendPoses(Inventory inv, double now)
    {
        Outgoing.Clear();
        foreach (var l in ById.Values)
        {
            var b = l.Box;
            if (!Alive(b)) continue;
            if (IsHost && l.E.Owner != 0)
            {
                // A joiner's throw: pass its position on to the others.
                if (l.E.Hold == BoxHold.Free && l.WasMoving) { Outgoing.Add(l.E.Pose); l.WasMoving = false; }
                continue;
            }
            if (!l.Mine) continue;

            var t = b.transform;
            Vector3 pos = t.position;
            var rot = t.rotation;
            bool moved = (pos - l.LastPos).sqrMagnitude > 0.0004f || Quaternion.Angle(rot, l.LastRot) > 2f;
            if (moved) { l.LastPos = pos; l.LastRot = rot; l.MovedAt = now; }

            if (IsHost)
            {
                var hold = HoldOf(b, inv);
                if (hold != l.E.Hold)
                {
                    Table.HostChanged(l.E, hold, PoseOf(b));
                    Broadcast(l.E);
                    l.WasMoving = hold == BoxHold.Free;
                }
                else if (hold == BoxHold.Free)
                {
                    if (moved) { l.E.SetPose(PoseOf(b)); Outgoing.Add(l.E.Pose); l.WasMoving = true; }
                    else if (l.WasMoving && now - l.MovedAt > RestSeconds)
                    {
                        // At rest: make sure everyone ends up with exactly this position.
                        l.WasMoving = false;
                        Table.HostChanged(l.E, hold, PoseOf(b));
                        Broadcast(l.E);
                    }
                }
                else l.E.SetPose(PoseOf(b)); // carried by the host or a robot
            }
            else if (l.Flying && !l.Releasing)
            {
                if (moved) { l.E.SetPose(PoseOf(b)); Outgoing.Add(l.E.Pose); }
                if (now - l.MovedAt > RestSeconds || now - l.FlyingSince > MaxFlySeconds) Release(l);
            }
        }
        if (Outgoing.Count == 0 || Plugin.Net.Links.Count == 0) return;
        foreach (var packet in BoxPose.Encode(Outgoing)) Plugin.Net.Broadcast(packet);
    }

    private static void ReadPoses()
    {
        while (Plugin.Net.BoxPoses.TryDequeue(out var p))
        {
            if (!_ready || !ById.TryGetValue(p.Pose.Id, out var l) || l.Mine) continue;
            if (IsHost)
            {
                if (!Table.Moved(p.From.RemoteSession, p.Pose)) continue;
                l.WasMoving = true;
            }
            else
            {
                if (p.Pose.Rev != l.E.Rev || l.E.Hold != BoxHold.Free) continue;
                l.E.SetPose(p.Pose);
            }
            SetTarget(l);
        }
    }

    /// <summary>Move the copies: in front of whoever carries them, or toward where the owner's game has them.</summary>
    private static void Follow(bool enforce)
    {
        float k = 1f - Mathf.Exp(-FollowSpeed * Time.deltaTime);
        foreach (var l in ById.Values)
        {
            if (l.Mine || l.E.Hold == BoxHold.Hidden || !Alive(l.Box)) continue;
            // The game may switch physics back on (e.g. rescuing a box that fell through the ground).
            if (enforce && !l.Box.Rigidbody.isKinematic) MakeCopy(l);
            var t = l.Box.transform;
            if (l.E.Hold == BoxHold.Player)
            {
                if (!Ghosts.TryPose(CarrierOf(l.E), out var gp, out var gr)) continue;
                t.SetPositionAndRotation(gp + gr * CarryOffset, gr);
                continue;
            }
            float d = (l.Target - t.position).sqrMagnitude;
            if (d < 1e-6f && Quaternion.Angle(t.rotation, l.TargetRot) < 0.1f) continue;
            if (d > SnapDistance * SnapDistance) t.SetPositionAndRotation(l.Target, l.TargetRot);
            else t.SetPositionAndRotation(Vector3.Lerp(t.position, l.Target, k), Quaternion.Slerp(t.rotation, l.TargetRot, k));
        }
    }

    private static uint CarrierOf(BoxEntry e) =>
        e.Owner != 0 ? e.Owner : Plugin.Net.Links.Count > 0 ? Plugin.Net.Links[0].RemoteSession : 0;

    // ---- Joiner: picking up, throwing, letting go ----------------------------------------------------

    private static void PollCarried(Inventory inv, double now)
    {
        ulong cur = 0;
        var b = inv.CarriedBox;
        if (b != null) ByPtr.TryGetValue(b.Pointer, out cur);
        if (cur == _carried) return;

        ulong before = _carried;
        _carried = cur;
        if (before != 0 && ById.TryGetValue(before, out var l) && l.Mine)
        {
            l.E.Hold = BoxHold.Free;
            StartFlying(l, now);
            Act(l, BoxAct.Throw);
        }
        if (cur != 0 && ById.TryGetValue(cur, out l) && l.Mine)
        {
            l.Flying = false;
            l.E.Hold = BoxHold.Player;
            Act(l, BoxAct.Carry);
        }
    }

    private static void TickClaims(Inventory inv, double now)
    {
        if (_claim != 0 && now - _claimAt > ClaimTimeout) _claim = 0;
        foreach (var l in ById.Values)
        {
            // The host thinks we carry it but we don't (say, we dropped off the network mid-pickup): give it back.
            if (!l.Mine || l.Releasing || l.E.Hold != BoxHold.Player || l.E.Id == _carried) { l.WaitingSince = 0; continue; }
            if (l.WaitingSince == 0) l.WaitingSince = now;
            else if (now - l.WaitingSince > GrantWait) { l.WaitingSince = 0; Release(l); }
        }
    }

    private static void StartFlying(Local l, double now)
    {
        l.Flying = true;
        l.FlyingSince = l.MovedAt = now;
    }

    private static void Release(Local l)
    {
        l.Flying = false;
        l.Releasing = true;
        Act(l, BoxAct.Release);
        l.E.Hold = BoxHold.Free;
        MakeCopy(l); // stop simulating right away; it stays ours on paper until the host confirms
        SetTarget(l);
        l.Mine = false;
    }

    private static void Act(Local l, BoxAct act)
    {
        l.E.SetPose(PoseOf(l.Box));
        Channel.Send(MsgType.BoxAction, BoxWire.EncodeAct(act, l.E.Pose));
    }

    // ---- Host: requests from joiners -----------------------------------------------------------------

    private static void OnSync(byte[] p)
    {
        var from = Channel.From;
        if (!IsHost || !_ready || from == null) return; // the joiner asks again
        if (p.Length > 0 && p[0] == 1) TakeBack(from.RemoteSession);
        SendFull(from);
        Log($"Boxes: sent {Table.Boxes.Count} to {Connection.NameOf(from.RemoteSession)}.");
    }

    private static void SendFull(Link to)
    {
        foreach (var packet in BoxWire.EncodeFull(Table.Boxes.Values))
            if (to != null) Channel.SendTo(to, MsgType.BoxState, packet);
            else Channel.Send(MsgType.BoxState, packet);
    }

    private static void Broadcast(BoxEntry e) => Channel.Send(MsgType.BoxState, BoxWire.EncodeState(e));

    private static void OnNew(byte[] p)
    {
        if (!IsHost || !_ready || Channel.From == null) return;
        var e = BoxWire.DecodeOne(p);
        if (Table.New(Channel.From.RemoteSession, e))
        {
            var l = Spawn(e);
            if (l == null) { Table.Remove(e.Id); return; }
            Log($"Boxes: {Connection.NameOf(e.Owner)} made a box with {e.Amount} carrots.");
        }
        if (Table.Find(e.Id) is { } known) Broadcast(known);
        else Channel.Reply(MsgType.BoxGone, BitConverter.GetBytes(e.Id)); // sold already
    }

    private static void OnClaim(byte[] p)
    {
        var from = Channel.From;
        if (!IsHost || !_ready || from == null || p.Length < 8) return;
        ulong id = BitConverter.ToUInt64(p, 0);
        if (!ById.TryGetValue(id, out var l) || !Alive(l.Box)) { Channel.Reply(MsgType.BoxGone, p); return; }

        // The table is only as fresh as the last scan: check the game itself.
        var inv = Economy.LocalInventory;
        bool free = l.Mine && !l.Box.IsBeingPickedUp && HoldOf(l.Box, inv) == BoxHold.Free;
        if (free) l.E.SetPose(PoseOf(l.Box));
        if (free && Table.Claim(from.RemoteSession, id))
        {
            var robot = l.Box.TargetingRobot;
            if (robot != null) l.Box.ReleaseRobotTarget(robot);
            MakeCopy(l);
            l.Mine = false;
            Broadcast(l.E);
            Channel.SendTo(from, MsgType.BoxGrant, BitConverter.GetBytes(id));
        }
        else Channel.SendTo(from, MsgType.BoxState, BoxWire.EncodeState(l.E)); // "no": someone else has it
    }

    private static void OnAction(byte[] p)
    {
        var from = Channel.From;
        if (!IsHost || !_ready || from == null || !BoxWire.TryDecodeAct(p, out var act, out var pose)) return;
        if (!ById.TryGetValue(pose.Id, out var l)) return;

        if (act == BoxAct.Gone && l.Mine && HoldOf(l.Box, Economy.LocalInventory) != BoxHold.Free) return;
        if (!Table.Act(from.RemoteSession, act, pose))
        {
            Channel.SendTo(from, MsgType.BoxState, BoxWire.EncodeState(l.E)); // not theirs: show them how it is
            return;
        }
        if (act == BoxAct.Gone)
        {
            RemoveHere(l);
            Channel.Broadcast(MsgType.BoxGone, BitConverter.GetBytes(pose.Id), except: from);
            Log($"Boxes: {Connection.NameOf(from.RemoteSession)} sold a box.");
            return;
        }
        if (l.E.Owner == 0) MakeReal(l);
        else { MakeCopy(l); SetTarget(l); }
        Broadcast(l.E);
    }

    /// <summary>Host: a joiner left or started over; what they had drops where it is.</summary>
    private static void TakeBack(uint session)
    {
        if (!IsHost || _stopped) return;
        foreach (var e in Table.ReleaseAll(session))
        {
            if (!ById.TryGetValue(e.Id, out var l) || !Alive(l.Box)) continue;
            e.SetPose(PoseOf(l.Box));
            MakeReal(l);
            Broadcast(e);
            Log($"Boxes: took back a box from {Connection.NameOf(session)}.");
        }
    }

    // ---- Joiner: news from the host ------------------------------------------------------------------

    private static void OnState(byte[] p)
    {
        var inv = Economy.LocalInventory;
        if (!IsJoiner || inv == null || Game.World == null || Peer.Now < Economy.ReadyAt || _player == IntPtr.Zero) return;
        var (flags, boxes) = BoxWire.DecodeState(p);
        if ((flags & BoxWire.First) != 0) _seen = new HashSet<ulong>();
        else if (!_ready && _seen == null) return; // the full list comes first
        foreach (var e in boxes)
        {
            _seen?.Add(e.Id);
            Apply(e, inv);
        }
        if ((flags & BoxWire.Last) != 0 && _seen != null) FinishFull(inv);
    }

    private static void FinishFull(Inventory inv)
    {
        var seen = _seen;
        _seen = null;
        foreach (var l in new List<Local>(ById.Values))
        {
            if (seen.Contains(l.E.Id)) continue;
            if (l.Confirmed) RemoveHere(l);
            else Channel.Send(MsgType.BoxNew, BoxWire.EncodeOne(l.E)); // made here, and the host hasn't heard of it
        }
        if (_fresh)
        {
            // The boxes from our own save: the host's take their place.
            _fresh = false;
            int n = 0;
            var list = Game.World.CarrotBoxes;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var b = list[i];
                if (b == null || ByPtr.ContainsKey(b.Pointer)) continue;
                Despawn(b);
                n++;
            }
            if (n > 0) Log($"Boxes: put {n} of your own away while you play in the host's world.");
        }
        _ready = true;
        Log($"Boxes: synced {ById.Count} with the host.");
    }

    private static void Apply(BoxEntry e, Inventory inv)
    {
        if (Sold.Contains(e.Id)) return;
        if (!ById.TryGetValue(e.Id, out var l) || !Alive(l.Box))
        {
            if (l != null) Untrack(l);
            l = Spawn(e);
            if (l == null) return;
        }
        l.Confirmed = true;
        bool carrying = IsCarriedHere(l, inv);

        if (e.Owner == Me)
        {
            if (l.Releasing) { l.E.Rev = e.Rev; return; }      // older news; we've let go since
            if (l.Mine)
            {
                // The answer to something we did. We know best what we're doing with it.
                l.E.Rev = e.Rev;
                l.E.Owner = Me;
                if (!carrying) l.E.Hold = e.Hold;
                return;
            }
            l.E = e;
            l.Mine = true;
            if (e.Hold == BoxHold.Free) { MakeReal(l); StartFlying(l, Peer.Now); }
            return; // Hold = Player: the grant follows
        }

        if (carrying && inv.TryTakeCarriedBox(out _)) _carried = 0;
        if (_claim == e.Id) _claim = 0; // "no"
        l.E = e;
        l.Mine = l.Flying = l.Releasing = false;
        MakeCopy(l);
        SetTarget(l);
    }

    private static void OnGrant(byte[] p)
    {
        if (!IsJoiner || p.Length < 8) return;
        ulong id = BitConverter.ToUInt64(p, 0);
        if (!ById.TryGetValue(id, out var l) || !l.Mine || !Alive(l.Box)) return; // TickClaims gives it back
        bool wanted = _claim == id;
        if (wanted) _claim = 0;
        var inv = Economy.LocalInventory;
        bool ok = false;
        if (wanted && inv != null && !inv.HasCarriedItem)
        {
            l.Box.IsCarried = false;
            _bypass = true;
            try { ok = inv.TryCarryBox(l.Box); }
            finally { _bypass = false; }
        }
        if (ok) _carried = id;
        else Release(l);
    }

    private static void OnGone(byte[] p)
    {
        if (!IsJoiner || p.Length < 8) return;
        ulong id = BitConverter.ToUInt64(p, 0);
        Sold.Add(id);
        if (_claim == id) _claim = 0;
        if (ById.TryGetValue(id, out var l)) RemoveHere(l);
    }

    // ---- The game's boxes ----------------------------------------------------------------------------

    private static Local Spawn(BoxEntry e)
    {
        var fields = new Il2CppStructArray<int>(e.Fields.Length);
        for (int i = 0; i < e.Fields.Length; i++) fields[i] = e.Fields[i];
        var b = Game.World.SpawnCarrotBox(Pos(e), Rot(e), e.Amount, fields);
        if (b == null) { Log("Boxes: the game couldn't make a box."); return null; }
        var l = new Local { Box = b, E = e, MovedAt = Peer.Now };
        Track(l);
        MakeCopy(l);
        SetTarget(l);
        return l;
    }

    /// <summary>Hand a box to this game's physics, where its entry says it is.</summary>
    private static void MakeReal(Local l)
    {
        l.Mine = true;
        l.Releasing = l.Flying = false;
        l.MovedAt = Peer.Now;
        l.WasMoving = true;
        if (!Alive(l.Box)) return;
        var go = l.Box.gameObject;
        if (!go.activeSelf) go.SetActive(true);
        l.Box.PrepareForSpawn(Pos(l.E), Rot(l.E));
    }

    /// <summary>
    /// Show a box without simulating it. "Carried" in the game's terms means nobody here can pick it up and no robot
    /// wants it, which is right for any box a joiner owns; the host's free ones stay available.
    /// </summary>
    private static void MakeCopy(Local l)
    {
        var b = l.Box;
        if (!Alive(b)) return;
        var go = b.gameObject;
        bool show = l.E.Hold != BoxHold.Hidden;
        if (go.activeSelf != show) go.SetActive(show);
        b.SetPhysicsEnabled(false);
        bool taken = l.E.Owner != 0 || l.E.Hold != BoxHold.Free;
        if (l.Releasing) taken = false;
        if (taken) b.ClearField();
        b.IsBeingPickedUp = false;
        b.IsCarried = taken;
        if (l.E.Hold == BoxHold.Free)
        {
            // Solid to walk into and aim at, but not moved by physics.
            b.PhysicsCollider.enabled = true;
            b.Rigidbody.detectCollisions = true;
        }
    }

    private static void RemoveHere(Local l)
    {
        Untrack(l);
        if (Alive(l.Box)) Despawn(l.Box);
    }

    private static void Despawn(CarrotBox b)
    {
        var inv = Economy.LocalInventory;
        if (inv != null && inv.CarriedBox is { } c && c.Pointer == b.Pointer) inv.TryTakeCarriedBox(out _);
        _bypass = true;
        try { Game.World.DespawnCarrotBox(b); }
        finally { _bypass = false; }
    }

    private static void Track(Local l)
    {
        ById[l.E.Id] = l;
        ByPtr[l.Box.Pointer] = l.E.Id;
        l.LastPos = l.Target = Pos(l.E);
        l.LastRot = l.TargetRot = Rot(l.E);
    }

    private static void Untrack(Local l)
    {
        ById.Remove(l.E.Id);
        if (l.Box != null) ByPtr.Remove(l.Box.Pointer);
        if (_carried == l.E.Id) _carried = 0;
    }

    private static void SetTarget(Local l) { l.Target = Pos(l.E); l.TargetRot = Rot(l.E); }

    private static bool IsCarriedHere(Local l, Inventory inv) =>
        inv != null && inv.CarriedBox is { } c && Alive(l.Box) && c.Pointer == l.Box.Pointer;

    private static BoxHold HoldOf(CarrotBox b, Inventory inv)
    {
        if (inv != null && inv.CarriedBox is { } c && c.Pointer == b.Pointer) return BoxHold.Player;
        return !b.gameObject.activeSelf || b.IsCarried ? BoxHold.Hidden : BoxHold.Free; // inside a robot
    }

    private static bool Alive(CarrotBox b) => b != null && !b.WasCollected && b;
    private static Vector3 Pos(BoxEntry e) => new(e.Px, e.Py, e.Pz);
    private static Quaternion Rot(BoxEntry e) => new(e.Qx, e.Qy, e.Qz, e.Qw);

    private static BoxPose PoseOf(CarrotBox b)
    {
        var t = b.transform;
        Vector3 p = t.position;
        Quaternion q = t.rotation;
        return new BoxPose { Px = p.x, Py = p.y, Pz = p.z, Qx = q.x, Qy = q.y, Qz = q.z, Qw = q.w };
    }

    private static int[] ToArray(Il2CppStructArray<int> a)
    {
        if (a == null) return Array.Empty<int>();
        var r = new int[a.Length];
        for (int i = 0; i < r.Length; i++) r[i] = a[i];
        return r;
    }

    // ---- Hooks ---------------------------------------------------------------------------------------

    /// <summary>
    /// The tracked box, or null. While a world is being (re)loaded there's no player inventory: what we track then
    /// belongs to the old world, and new boxes may reuse its memory, so nothing counts as tracked.
    /// </summary>
    private static Local Lookup(CarrotBox b) =>
        b != null && Economy.LocalInventory != null && ByPtr.TryGetValue(b.Pointer, out var id) && ById.TryGetValue(id, out var l) ? l : null;

    /// <summary>The game is about to despawn a box: it's been sold.</summary>
    internal static void OnDespawn(CarrotBox b)
    {
        if (_bypass || _stopped || Lookup(b) is not { } l) return;
        ulong id = l.E.Id;
        // Boxes are pooled: the same object may be another box in a moment, so forget it now.
        Untrack(l);
        if (IsHost)
        {
            Table.Remove(id);
            Channel.Send(MsgType.BoxGone, BitConverter.GetBytes(id));
        }
        else if (IsJoiner)
        {
            Sold.Add(id);
            l.E.SetPose(PoseOf(b));
            Channel.Send(MsgType.BoxAction, BoxWire.EncodeAct(BoxAct.Gone, l.E.Pose));
        }
        Log("Boxes: sold a box here.");
    }

    /// <summary>May this game sell the box?</summary>
    internal static bool MaySell(CarrotBox b)
    {
        if (Lookup(b) is not { } l) return true;
        return l.Mine;
    }

    /// <summary>May the player pick the box up right now? If it's the host's, ask; the grant does the rest.</summary>
    internal static bool MayCarry(CarrotBox b)
    {
        if (_bypass || Lookup(b) is not { } l) return true;
        ulong id = l.E.Id;
        if (l.Mine) return true;
        if (_stopped || !IsJoiner || !_ready) return false;
        if (_claim != id || Peer.Now - _claimAt > 0.5)
        {
            _claim = id;
            _claimAt = Peer.Now;
            Channel.Send(MsgType.BoxClaim, BitConverter.GetBytes(id));
        }
        return false;
    }

    private static void Log(string s) { if (_logBudget-- > 0) Plugin.Logger.LogInfo(s); }
}

[HarmonyPatch]
internal static class BoxPatches
{
    private static int _errors;

    [HarmonyPrefix, HarmonyPatch(typeof(WorldService), nameof(WorldService.DespawnCarrotBox))]
    private static void BeforeDespawn(CarrotBox box)
    {
        try { Boxes.OnDespawn(box); }
        catch (Exception e) { Report(e); }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(SellPoint), nameof(SellPoint.TrySellBox))]
    private static bool BeforeSell(CarrotBox box, ref bool __result)
    {
        try { if (Boxes.MaySell(box)) return true; }
        catch (Exception e) { Report(e); return true; }
        __result = false;
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Inventory), nameof(Inventory.TryCarryBox))]
    private static bool BeforeCarry(CarrotBox box, ref bool __result)
    {
        try { if (Boxes.MayCarry(box)) return true; }
        catch (Exception e) { Report(e); return true; }
        __result = false;
        return false;
    }

    private static void Report(Exception e)
    {
        if (_errors++ < 3) Plugin.Logger.LogError($"Carrot box hook: {e}");
    }
}
