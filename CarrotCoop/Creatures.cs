using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// Mandragoras and explosive carrots, shared. Each game would otherwise make up its own (random places, random ids).
///
/// On joining, the host's creatures take the place of the joiner's. Asleep, nobody needs to run one: it lies in the
/// same place everywhere. Whoever wakes it (or hits it later) has their game run it, because it reacts to that game's
/// player; the others show a copy that follows. When it calms down, or its player leaves, it's asleep where it is.
/// Killed, caught or exploded: gone for everyone (the one who did it gets the loot, as before).
///
/// The game only makes creatures while loading a world, so there's nothing to share about new ones.
/// Polled, no hooks.
/// </summary>
internal static class Creatures
{
    private const double PollInterval = 0.1;
    private const double SyncRetry = 3;
    private const double ClaimRetry = 1;
    private const float FollowSpeed = 10f;
    private const float SnapDistance = 8f;
    private const int UnloadGuard = 4; // this many vanishing at once is a world being unloaded, not a battle

    private sealed class Local
    {
        public string Id;
        public CreatureKind Kind;
        public Mandragora M;
        public ExplosiveCarrot X;
        public uint Owner;          // who runs it (0 = nobody, asleep)
        public bool Copy;           // following someone else's
        public float Hp;            // last health we know of, to notice hits
        public double ClaimedAt;
        public Vector3 Target, LastPos, LastSeen;
        public float TargetYaw, Speed;

        public Component Body => Kind == CreatureKind.Mandragora ? M : X;
        public bool Exists { get { var b = Body; return b != null && !b.WasCollected && b; } }
    }

    private static readonly Dictionary<string, Local> All = new();
    private static readonly Dictionary<int, Local> ByHash = new();
    private static readonly CreatureTable Table = new();              // host
    private static readonly Dictionary<Link, uint> Sessions = new();  // host
    private static readonly List<ObjectPose> Outgoing = new();

    private static IntPtr _player;
    private static NetMode _mode;
    private static bool _ready, _stopped;
    private static double _nextPoll, _nextSync;
    private static HashSet<string> _seen;
    private static int _logBudget = 40;

    private static ReliableChannel Channel => Plugin.Reliable;
    private static uint Me => Plugin.Reliable.Session;
    private static bool IsHost => Plugin.Net.Mode == NetMode.Host;
    private static bool IsJoiner => Plugin.Net.Mode == NetMode.Join;

    public static string StatusLine()
    {
        if (_stopped) return "Creatures: stopped after an error (see log)";
        if (!_ready) return IsJoiner ? "Creatures: waiting for the host" : "Creatures: not loaded yet";
        int mine = 0, copies = 0;
        foreach (var c in All.Values) { if (c.Owner == Me) mine++; if (c.Copy) copies++; }
        return $"Creatures: {All.Count} shared, {mine} after you, {copies} after others";
    }

    public static void Register(Peer net, ReliableChannel ch)
    {
        ch.On(MsgType.CreatureSync, Guard(_ => { if (IsHost && _ready && Channel.From != null) SendList(Channel.From); }));
        ch.On(MsgType.CreatureList, Guard(OnList));
        ch.On(MsgType.CreatureClaim, Guard(OnClaim));
        ch.On(MsgType.CreatureRelease, Guard(OnRelease));
        ch.On(MsgType.CreatureOwner, Guard(OnOwner));
        ch.On(MsgType.CreatureGone, Guard(OnGone));
        net.LinkSessionChanged += (l, first) =>
        {
            if (!first && Sessions.TryGetValue(l, out var old)) ReleaseAll(old);
            Sessions[l] = l.RemoteSession;
        };
        net.LinkRemoved += l => { Sessions.Remove(l); ReleaseAll(l.RemoteSession); };
    }

    private static Action<byte[]> Guard(Action<byte[]> f) => p => { if (!_stopped) f(p); };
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
            All.Clear(); ByHash.Clear(); Table.Clear();
            _ready = false; _seen = null; _nextSync = 0;
        }
        double now = Peer.Now;
        if (_stopped || !(IsHost || IsJoiner) || Game.World == null || Economy.LocalInventory == null || now < Economy.ReadyAt) return;

        if (IsHost && !_ready)
        {
            Scan();
            foreach (var id in All.Keys) Table.Add(id);
            _ready = true;
            Log($"Creatures: sharing {All.Count}.");
            SendList(null);
        }
        if (IsJoiner && !_ready && now >= _nextSync)
        {
            _nextSync = now + SyncRetry;
            Channel.Send(MsgType.CreatureSync, Array.Empty<byte>());
        }
        if (!_ready) return;

        ReadPoses();
        Follow();
        if (now < _nextPoll) return;
        _nextPoll = now + PollInterval;
        Poll(now);
    }

    /// <summary>What this game made while loading, by the game's own ids.</summary>
    private static void Scan()
    {
        foreach (var kv in Game.World._mandragoras)
            if (Alive(kv.Value) && !kv.Value.IsDead) Track(new Local { Id = kv.Key, Kind = CreatureKind.Mandragora, M = kv.Value });
        foreach (var kv in Game.World._explosiveCarrots)
            if (Alive(kv.Value)) Track(new Local { Id = kv.Key, Kind = CreatureKind.Explosive, X = kv.Value });
    }

    private static void Poll(double now)
    {
        List<Local> vanished = null;
        Outgoing.Clear();
        foreach (var c in All.Values)
        {
            if (!c.Exists || IsOver(c)) { (vanished ??= new()).Add(c); continue; }
            var pos = c.Body.transform.position;
            c.LastSeen = pos;
            float hp = HealthOf(c);
            bool hit = hp < c.Hp - 0.001f;
            c.Hp = hp;

            if (c.Copy) { if (hit) Claim(c, now, hit: true); continue; }
            bool awake = IsAwake(c);
            if (c.Owner == 0 && awake) Claim(c, now, hit);
            else if (c.Owner == Me)
            {
                if (!awake) { LetGo(c); continue; }
                var t = c.Body.transform;
                float speed = (pos - c.LastPos).magnitude / (float)PollInterval;
                c.LastPos = pos;
                Outgoing.Add(new ObjectPose { Id = CreatureWire.Hash(c.Id), X = pos.x, Y = pos.y, Z = pos.z, Yaw = t.eulerAngles.y, Flags = (byte)Mathf.Clamp(speed * 10f, 0, 255) });
            }
        }
        if (Outgoing.Count > 0) Plugin.Net.Broadcast(ObjectPose.Encode(Outgoing, creatures: true));

        if (vanished == null) return;
        if (vanished.Count >= UnloadGuard) { Log($"Creatures: {vanished.Count} vanished at once; not telling anyone."); foreach (var c in vanished) Untrack(c); return; }
        foreach (var c in vanished)
        {
            // A copy only dies here if we killed it ourselves. Either way it's over.
            bool exploded = c.Kind == CreatureKind.Explosive && !c.Exists;
            var p = c.LastSeen;
            Untrack(c);
            if (IsHost) Table.Remove(c.Id);
            Channel.Send(MsgType.CreatureGone, CreatureWire.Encode(c.Id, exploded ? 1u : 0u, p.x, p.y, p.z));
            Log($"Creatures: {c.Kind} {(exploded ? "exploded" : "is gone")}.");
        }
    }

    private static void Follow()
    {
        float k = 1f - Mathf.Exp(-FollowSpeed * Time.deltaTime);
        foreach (var c in All.Values)
        {
            if (!c.Copy || !c.Exists) continue;
            var t = c.Body.transform;
            var rot = Quaternion.Euler(0, c.TargetYaw, 0);
            if ((c.Target - t.position).sqrMagnitude > SnapDistance * SnapDistance) t.SetPositionAndRotation(c.Target, rot);
            else t.SetPositionAndRotation(Vector3.Lerp(t.position, c.Target, k), Quaternion.Slerp(t.rotation, rot, k));
            var a = AnimatorOf(c);
            // Same calculation as the game's: speed relative to the creature's size.
            if (a != null) a.SetFloat(SpeedId(c), c.Speed / Mathf.Max(0.01f, t.localScale.x), 0.2f, Time.deltaTime);
        }
    }

    private static void ReadPoses()
    {
        while (Plugin.Net.CreaturePoses.TryDequeue(out var m))
        {
            var (from, p) = m;
            if (!ByHash.TryGetValue(p.Id, out var c)) continue;
            if (IsHost)
            {
                if (c.Owner == 0 || c.Owner != from.RemoteSession) continue;
                // Pass it on to the other joiners.
                var one = ObjectPose.Encode(new[] { p }, creatures: true);
                Plugin.Net.Broadcast(one, except: from);
            }
            if (!c.Copy) continue;
            c.Target = new Vector3(p.X, p.Y, p.Z);
            c.TargetYaw = p.Yaw;
            c.Speed = p.Flags / 10f;
        }
    }

    // ---- Who runs it ---------------------------------------------------------------------------------

    private static void Claim(Local c, double now, bool hit)
    {
        if (now - c.ClaimedAt < ClaimRetry) return;
        c.ClaimedAt = now;
        if (!IsHost) { Channel.Send(MsgType.CreatureClaim, CreatureWire.Encode(c.Id, hit ? 1u : 0u)); return; }
        if (Table.Claim(Me, c.Id, hit)) SetOwner(c, Me, default, announce: true);
    }

    /// <summary>It calmed down: asleep where it is.</summary>
    private static void LetGo(Local c)
    {
        var t = c.Body.transform;
        var p = t.position;
        if (!IsHost)
        {
            c.Owner = 0;
            Channel.Send(MsgType.CreatureRelease, CreatureWire.Encode(c.Id, 0, p.x, p.y, p.z, t.eulerAngles.y));
        }
        else if (Table.Release(Me, c.Id)) Announce(c, 0);
    }

    private static void OnClaim(byte[] p)
    {
        if (!IsHost || !_ready || Channel.From == null) return;
        var m = CreatureWire.Decode(p);
        uint who = Channel.From.RemoteSession;
        if (!Table.Has(m.Id)) { Channel.Reply(MsgType.CreatureGone, CreatureWire.Encode(m.Id, 0)); return; }
        if (!All.TryGetValue(m.Id, out var c)) return;
        if (Table.Claim(who, m.Id, m.Value == 1)) SetOwner(c, who, default, announce: true);
        else Channel.Reply(MsgType.CreatureOwner, OwnerMessage(c, Table.OwnerOf(m.Id)));
    }

    private static void OnRelease(byte[] p)
    {
        if (!IsHost || !_ready || Channel.From == null) return;
        var m = CreatureWire.Decode(p);
        if (!All.TryGetValue(m.Id, out var c) || !Table.Release(Channel.From.RemoteSession, m.Id)) return;
        c.Target = new Vector3(m.X, m.Y, m.Z);
        c.TargetYaw = m.Yaw;
        SetOwner(c, 0, c.Target, announce: true);
    }

    private static void ReleaseAll(uint session)
    {
        if (!IsHost || _stopped) return;
        foreach (var id in Table.ReleaseAll(session))
            if (All.TryGetValue(id, out var c)) SetOwner(c, 0, c.Target, announce: true);
    }

    private static byte[] OwnerMessage(Local c, uint owner)
    {
        Vector3 p = c.Copy ? c.Target : c.Exists ? c.Body.transform.position : c.LastSeen;
        float yaw = c.Copy ? c.TargetYaw : c.Exists ? c.Body.transform.eulerAngles.y : 0;
        return CreatureWire.Encode(c.Id, owner, p.x, p.y, p.z, yaw);
    }

    private static void Announce(Local c, uint owner)
    {
        c.Owner = owner;
        Channel.Send(MsgType.CreatureOwner, OwnerMessage(c, owner));
    }

    private static void SetOwner(Local c, uint owner, Vector3 at, bool announce)
    {
        if (announce) Channel.Send(MsgType.CreatureOwner, OwnerMessage(c, owner));
        bool wasMine = c.Owner == Me;
        c.Owner = owner;
        c.ClaimedAt = 0;
        if (!c.Exists) return;
        if (owner == Me) { if (c.Copy) MakeReal(c, awake: true); c.LastPos = c.Body.transform.position; }
        else if (owner != 0) MakeCopy(c);
        else if (c.Copy || !wasMine) { if (at != default) c.Target = at; MakeReal(c, awake: false); }
        c.Hp = HealthOf(c);
    }

    private static void OnOwner(byte[] p)
    {
        if (!IsJoiner || !_ready) return;
        var m = CreatureWire.Decode(p);
        if (!All.TryGetValue(m.Id, out var c)) return;
        var at = new Vector3(m.X, m.Y, m.Z);
        if (!c.Copy) { c.Target = at; c.TargetYaw = m.Yaw; }
        else if (m.Value == 0) c.TargetYaw = m.Yaw;
        if (m.Value == 0 && c.Owner == 0 && !c.Copy && IsAwake(c)) return; // we just woke it; our claim is on the way
        SetOwner(c, m.Value, at, announce: false);
    }

    private static void OnGone(byte[] p)
    {
        if (!_ready || Channel.From == null) return;
        var m = CreatureWire.Decode(p);
        if (IsHost)
        {
            Table.Remove(m.Id);
            Channel.Broadcast(MsgType.CreatureGone, p, except: Channel.From);
        }
        if (!All.TryGetValue(m.Id, out var c)) return;
        Untrack(c);
        if (!c.Exists) return;
        if (m.Value == 1 && c.X != null)
        {
            // The bang, and it throws us about if we're close, as alone (the game checks the distance, and we drop
            // carrots as alone). What it digs up happened in the other game.
            var at = new Vector3(m.X, m.Y, m.Z);
            try { Game.World.PlayVfx(c.X._explosionParticles, at); } catch { }
            try { Game.Audio.PlayExplosionAt(at); } catch { }
            try { c.X.PushPlayer(at); } catch (Exception e) { Log($"Creatures: couldn't throw you about ({e.Message})."); }
        }
        RemoveForGood(c);
        Log($"Creatures: {c.Kind} {(m.Value == 1 ? "exploded" : "is gone")} for another player.");
    }

    // ---- The host's list -----------------------------------------------------------------------------

    private static void SendList(Link to)
    {
        var list = new List<CreatureEntry>();
        foreach (var c in All.Values)
        {
            if (!c.Exists) continue;
            var t = c.Body.transform;
            Vector3 p = c.Copy ? c.Target : t.position;
            var e = new CreatureEntry { Id = c.Id, Kind = c.Kind, Owner = c.Owner, Px = p.x, Py = p.y, Pz = p.z, Yaw = t.eulerAngles.y, Health = HealthOf(c) };
            if (c.M != null && Game.World._mandragoraAreaIds.ContainsKey(c.Id)) e.Area = Game.World._mandragoraAreaIds[c.Id];
            list.Add(e);
        }
        foreach (var packet in CreatureWire.EncodeList(list))
            if (to != null) Channel.SendTo(to, MsgType.CreatureList, packet);
            else Channel.Send(MsgType.CreatureList, packet);
    }

    private static void OnList(byte[] p)
    {
        if (!IsJoiner || Game.World == null || Economy.LocalInventory == null || Peer.Now < Economy.ReadyAt) return;
        var (flags, list) = CreatureWire.DecodeList(p);
        if ((flags & CreatureWire.First) != 0)
        {
            _seen = new HashSet<string>();
            if (All.Count == 0) Scan();
        }
        if (_seen == null) return;
        foreach (var e in list)
        {
            _seen.Add(e.Id);
            try { Apply(e); }
            catch (Exception ex) { Plugin.Logger.LogWarning($"Creatures: couldn't place {e.Kind}: {ex.Message}"); }
        }
        if ((flags & CreatureWire.Last) == 0) return;
        int removed = 0;
        foreach (var c in new List<Local>(All.Values))
        {
            if (_seen.Contains(c.Id)) continue;
            // Ours alone (our own save's): not in the host's world.
            Untrack(c);
            Forget(c.Id);
            if (c.Exists) Object.Destroy(c.Body.gameObject);
            removed++;
        }
        _seen = null;
        _ready = true;
        Log($"Creatures: {All.Count} from the host, {removed} of your own put away.");
    }

    private static void Apply(CreatureEntry e)
    {
        var w = Game.World;
        var pos = new Vector3(e.Px, e.Py, e.Pz);
        if (!All.TryGetValue(e.Id, out var c) || !c.Exists)
        {
            if (c != null) Untrack(c);
            Forget(e.Id); // a leftover entry for one that's dead in our save
            c = new Local { Id = e.Id, Kind = e.Kind };
            if (e.Kind == CreatureKind.Mandragora)
            {
                if (!w._saveAreas.ContainsKey(e.Area)) { Log($"Creatures: no field area '{e.Area}' here."); return; }
                c.M = w.SpawnMandragora(pos, w._saveAreas[e.Area], e.Id);
            }
            else c.X = w.SpawnExplosiveCarrot(pos, e.Id);
            if (!c.Exists) return;
            Track(c);
        }
        c.Target = pos;
        c.TargetYaw = e.Yaw;
        if (e.Owner != 0 && e.Owner != Me) { c.Owner = e.Owner; MakeCopy(c); }
        else if (e.Owner == 0)
        {
            c.Owner = 0;
            if (c.Copy || (c.Body.transform.position - pos).sqrMagnitude > 0.25f) MakeReal(c, awake: false);
        }
        c.Hp = HealthOf(c);
    }

    /// <summary>The game's own books: without this it would count the creature as caught.</summary>
    private static void Forget(string id)
    {
        var w = Game.World;
        w._mandragoras.Remove(id);
        w._mandragoraZones.Remove(id);
        w._mandragoraAreaIds.Remove(id);
        w._explosiveCarrots.Remove(id);
    }

    // ---- The game's creatures ------------------------------------------------------------------------

    private static void MakeCopy(Local c)
    {
        if (!c.Copy)
        {
            c.Target = c.Body.transform.position;
            c.TargetYaw = c.Body.transform.eulerAngles.y;
        }
        c.Copy = true;
        var agent = c.M != null ? c.M.Agent : c.X._agent;
        if (agent != null) agent.enabled = false;
        if (c.M != null)
        {
            c.M.enabled = false;
            c.M.IsSleeping = false;
            if (c.M.Animator != null) c.M.Animator.SetBool(MandragoraAnimId.SLEEP, false);
            if (c.M.RunSource != null) c.M.RunSource.Stop();
        }
        else
        {
            c.X.enabled = false;
            if (c.X._animator != null) c.X._animator.SetBool(ExplosiveCarrot.SLEEP, false);
        }
    }

    /// <summary>Run it here again: after us, or asleep where it was last seen.</summary>
    private static void MakeReal(Local c, bool awake)
    {
        c.Copy = false;
        var pos = awake ? c.Body.transform.position : c.Target;
        var rot = Quaternion.Euler(0, c.TargetYaw, 0);
        c.Body.transform.SetPositionAndRotation(pos, rot);
        var agent = c.M != null ? c.M.Agent : c.X._agent;
        if (agent != null) { agent.enabled = true; agent.Warp(pos); }
        if (c.M != null)
        {
            c.M.enabled = true;
            if (c.M.Machine == null) return; // just spawned: it starts asleep by itself
            var s = c.M.Capture();
            s.Position = pos;
            s.Rotation = rot;
            s.HasDestination = false;
            s.TimeInState = 0;
            s.Activity = awake ? MandragoraActivity.Running : MandragoraActivity.Sleeping;
            c.M.Restore(s);
        }
        else
        {
            c.X.enabled = true;
            if (!awake)
            {
                c.X._isArmed = false;
                if (c.X._animator != null)
                {
                    c.X._animator.SetBool(ExplosiveCarrot.SLEEP, true);
                    c.X._animator.SetFloat(ExplosiveCarrot.SPEED, 0f);
                }
                if (c.X._chaseAudio != null) c.X._chaseAudio.Stop();
                if (c.X._fuseAudio != null) c.X._fuseAudio.Stop();
            }
        }
    }

    private static void RemoveForGood(Local c)
    {
        // Through the game's save-loading path: gone without a reward.
        if (c.M != null) { var s = c.M.Capture(); s.Removed = true; c.M.Restore(s); }
        else { var s = c.X.Capture(); s.Removed = true; c.X.Restore(s); }
    }

    private static bool IsOver(Local c) => c.M != null ? c.M.IsDead || c.M.IsCollected : c.X._hasExploded || c.X._health <= 0;
    private static bool IsAwake(Local c) => c.M != null ? c.M.Machine != null && !c.M.IsSleeping && !c.M.IsRestoring : c.X._isArmed;
    private static float HealthOf(Local c) => c.M != null ? (c.M.Health != null ? c.M.Health.Current : 0) : c.X._health;
    private static Animator AnimatorOf(Local c) => c.M != null ? c.M.Animator : c.X._animator;
    private static int SpeedId(Local c) => c.M != null ? MandragoraAnimId.SPEED : ExplosiveCarrot.SPEED;
    private static bool Alive(Object o) => o != null && !o.WasCollected && o;

    private static void Track(Local c)
    {
        All[c.Id] = c;
        ByHash[CreatureWire.Hash(c.Id)] = c;
        c.LastPos = c.LastSeen = c.Target = c.Body.transform.position;
        c.TargetYaw = c.Body.transform.eulerAngles.y;
        c.Hp = HealthOf(c);
    }

    private static void Untrack(Local c)
    {
        All.Remove(c.Id);
        ByHash.Remove(CreatureWire.Hash(c.Id));
    }

    private static void Log(string s) { if (_logBudget-- > 0) Plugin.Logger.LogInfo(s); }
}
