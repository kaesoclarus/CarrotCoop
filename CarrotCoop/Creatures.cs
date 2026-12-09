using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using QuadrillionCarrots.AI;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// Mandragoras and explosive carrots, shared. Each game would otherwise make up its own (same ids, random places).
///
/// The game keeps a list of every creature (WorldService._mandragoraSpawns / _explosiveCarrotSpawns: id, saved state
/// and, while one is near the player, the creature itself). It brings creatures to life within 90 m of its own
/// player and puts them away again past 105 m. So the list is what's shared: on joining, the host's list replaces
/// the joiner's (same places; ones the host doesn't have are gone), and each game brings them to life near its own
/// player as usual.
///
/// Asleep, nobody needs to run one: it lies in the same place everywhere. Whoever wakes it (or hits it later) has
/// their game run it, because it reacts to that game's player; the others show a copy that follows (if they're near
/// enough to have it out), and remember where it went. When it calms down, its player leaves, or it's too far from
/// them, it's asleep where it is. A knocked-out mandragora lies there for everyone, and anyone can pick it up (as
/// alone, that's how it's caught). Caught or exploded: gone for everyone (the one who did it gets the loot).
///
/// As alone, an awake one reacts to the player nearest to it: the game only knows its own player, so the host hands
/// it to whichever player is now clearly closest, and their game runs it from there (a mandragora runs from them, an
/// explosive carrot chases them). Its health and an explosive carrot's fuse go with it, so a handover changes
/// nothing else. The others hear a mandragora scream and see an explosive carrot glowing and fizzing as it chases.
/// </summary>
internal static class Creatures
{
    private const double PollInterval = 0.1;
    private const double SyncRetry = 3;
    private const double ClaimRetry = 1;
    private const float FollowSpeed = 10f;
    private const float SnapDistance = 8f;
    private const int UnloadGuard = 4; // this many vanishing at once is a world being unloaded, not a battle
    private const float HandoffMargin = 2.5f;   // another player this much closer than the one it reacts to: theirs
    private const double HandoffAfter = 0.4;    // ...for this long (no flapping between two players side by side)
    private const float HandoffRange = 80f;     // and near enough that their game has it out (it does within 90 m)
    private const double StateEvery = 1;        // an armed explosive carrot's fuse, sent this often (health: at once)
    private const float ScreamCloseUp = 10f;     // players this near a mandragora when it wakes get the game's close-up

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

        public bool Active;         // the game has it out (near our player)
        public bool Armed;          // explosive carrot: chasing when last seen
        public bool Blown;          // explosive carrot: destroyed while chasing us, i.e. it went off
        public bool Gone;           // the game destroyed it while out (caught, or went off): over, not put away
        public GameObject CatchBy;  // we grabbed it while another game ran it: catch it once it's ours
        public double CatchUntil;

        public float ArmedTime;     // explosive carrot: how long it's been chasing (the game's own timer)
        public bool RemoteArmed;    // explosive carrot someone else runs: chasing
        public bool Dead;           // mandragora knocked out: lies there until someone picks it up (as alone)
        public float SentHp = -1;   // what we last told the others (when we run it)
        public double NextState;
        public uint Candidate;      // host: the player it should go to, if they stay closest
        public double CandidateSince;

        public Component Body => Kind == CreatureKind.Mandragora ? M : X;
        public bool Exists { get { var b = Body; return Active && b != null && !b.WasCollected && b; } }
    }

    private static readonly Dictionary<string, Local> All = new();
    private static readonly Dictionary<int, Local> ByHash = new();
    private static readonly CreatureTable Table = new();              // host
    private static readonly Dictionary<Link, uint> Sessions = new();  // host
    private static readonly List<ObjectPose> Outgoing = new();

    private static IntPtr _player;
    private static NetMode _mode;
    private static bool _ready, _stopped;
    private static double _nextPoll, _nextSync, _nextRescan;
    private const double RescanInterval = 10;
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
        ch.On(MsgType.CreatureState, Guard(OnState));
        ch.On(MsgType.CreatureScream, Guard(OnScream));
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

        // New ones in the host's list (the game adds some later, e.g. when fields grow back): tell everyone.
        if (IsHost && now >= _nextRescan)
        {
            _nextRescan = now + RescanInterval;
            int before = All.Count;
            Scan();
            if (All.Count > before)
            {
                foreach (var id in All.Keys) if (!Table.Has(id)) Table.Add(id);
                Log($"Creatures: {All.Count - before} new; sharing {All.Count}.");
                SendList(null);
            }
        }

        ReadPoses();
        Follow();
        if (now < _nextPoll) return;
        _nextPoll = now + PollInterval;
        Poll(now);
    }

    /// <summary>Every creature in this game's list that's still around (out or not).</summary>
    private static void Scan()
    {
        var w = Game.World;
        foreach (var kv in w._mandragoraSpawns)
            if (kv.Value?.State != null && !kv.Value.State.Removed && !All.ContainsKey(kv.Key))
                Track(new Local { Id = kv.Key, Kind = CreatureKind.Mandragora });
        foreach (var kv in w._explosiveCarrotSpawns)
            if (kv.Value?.State != null && !kv.Value.State.Removed && !All.ContainsKey(kv.Key))
                Track(new Local { Id = kv.Key, Kind = CreatureKind.Explosive });
        Refresh(silent: true);
    }

    // ---- The game's list ---------------------------------------------------------------------------------

    private static WorldService.CreatureSpawn<Mandragora, MandragoraSave> MSpawn(string id) =>
        Game.World._mandragoraSpawns.TryGetValue(id, out var s) ? s : null;

    private static WorldService.CreatureSpawn<ExplosiveCarrot, ExplosiveCarrotSave> XSpawn(string id) =>
        Game.World._explosiveCarrotSpawns.TryGetValue(id, out var s) ? s : null;

    /// <summary>Gone from the game's list (killed, caught, exploded, or never there).</summary>
    private static bool Removed(Local c)
    {
        if (c.Kind == CreatureKind.Mandragora) { var s = MSpawn(c.Id); return s == null || s.State == null || s.State.Removed; }
        var x = XSpawn(c.Id); return x == null || x.State == null || x.State.Removed;
    }

    /// <summary>Where the game keeps it while it's put away.</summary>
    private static Vector3 Saved(Local c)
    {
        if (c.Kind == CreatureKind.Mandragora) { var s = MSpawn(c.Id)?.State; return s != null ? s.Position : c.LastSeen; }
        var x = XSpawn(c.Id)?.State; return x != null && x.HasPosition ? x.Position : c.LastSeen;
    }

    /// <summary>Move it in the game's list, so it comes out there next time.</summary>
    private static void Store(Local c, Vector3 at, float yaw)
    {
        if (c.Kind == CreatureKind.Mandragora)
        {
            var s = MSpawn(c.Id)?.State;
            if (s == null) return;
            s.Position = at;
            s.Rotation = Quaternion.Euler(0, yaw, 0);
            s.HasDestination = false;
        }
        else
        {
            var s = XSpawn(c.Id)?.State;
            if (s == null) return;
            s.Position = at;
            s.HasPosition = true;
        }
    }

    /// <summary>Which creature (if any) the game has out for each entry right now. Creatures are reused for other
    /// entries once put away, so this is looked up again every time.</summary>
    private static void Refresh(bool silent = false)
    {
        foreach (var c in All.Values)
        {
            Component actor = null;
            if (c.Kind == CreatureKind.Mandragora)
            {
                var was = c.M;
                var s = MSpawn(c.Id); c.M = s != null && Alive(s.Actor) ? s.Actor : null; actor = c.M;
                // Caught: the game destroys it on the spot (put-away ones are only switched off, for reuse).
                if (c.Active && !c.Copy && was != null && !Alive(was)) { c.Active = false; c.Gone = true; continue; }
            }
            else
            {
                var was = c.X;
                var s = XSpawn(c.Id); c.X = s != null && Alive(s.Actor) ? s.Actor : null; actor = c.X;
                // The game destroys an explosive carrot the moment it goes off (put-away ones are only switched
                // off, for reuse). That's the bang, not walking away: Poll tells everyone.
                if (c.Active && !c.Copy && c.Armed && was != null && !Alive(was)) { c.Active = false; c.Blown = c.Gone = true; continue; }
            }
            bool active = actor != null && actor.gameObject.activeInHierarchy;
            if (active == c.Active) continue;
            c.Active = active;
            if (active) CameOut(c, silent);
            else PutAway(c, actor);
        }
    }

    /// <summary>The game brought it out near our player.</summary>
    private static void CameOut(Local c, bool silent)
    {
        FixHealth(c);
        c.Hp = HealthOf(c);
        c.LastPos = c.LastSeen = c.Body.transform.position;
        if (c.Owner != 0 && c.Owner != Me) MakeCopy(c);
        else if (!silent && (c.Body.transform.position - c.Target).sqrMagnitude > 1f && c.Target != default) MakeReal(c, awake: false);
    }

    /// <summary>The game put it away (we went too far from it). Not gone: it's asleep where it was.</summary>
    private static void PutAway(Local c, Component actor)
    {
        if (c.Copy)
        {
            // It's reused for others once put away: switch its own behaviour back on.
            c.Copy = false;
            try
            {
                if (actor is Mandragora m && Alive(m)) { m.enabled = true; if (m.Agent != null) m.Agent.enabled = true; }
                else if (actor is ExplosiveCarrot x && Alive(x)) { x.enabled = true; if (x._agent != null) x._agent.enabled = true; }
            }
            catch { }
            Store(c, c.Target, c.TargetYaw);
        }
        if (c.Owner == Me)
        {
            var p = c.LastSeen;
            c.Target = p;
            if (!IsHost) { c.Owner = 0; Channel.Send(MsgType.CreatureRelease, CreatureWire.Encode(c.Id, 0, p.x, p.y, p.z, c.TargetYaw)); }
            else if (Table.Release(Me, c.Id)) Announce(c, 0);
        }
        c.M = null; c.X = null; c.Armed = false;
    }

    private static void Poll(double now)
    {
        Refresh();
        List<Local> vanished = null;
        Outgoing.Clear();
        foreach (var c in All.Values)
        {
            if (c.Gone || (c.Exists && IsOver(c)) || Removed(c)) { (vanished ??= new()).Add(c); continue; }
            if (!c.Exists) continue; // put away: asleep, or someone else runs it
            if (c.X != null) c.Armed = c.X._isArmed || c.X._hasExploded; // going off clears "armed" a frame before it is destroyed
            if (!c.Copy) FixHealth(c);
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
                if (c.M != null && c.M.IsDead && !c.Dead)
                {
                    // Knocked out: everyone sees it fall, and it lies there for anyone to pick up (nobody runs it).
                    c.Dead = true;
                    MarkDeadInSave(c);
                    SendState(c, 0, now, force: true);
                    Log("Creatures: mandragora knocked out; anyone can pick it up.");
                }
                if (!awake) { LetGo(c); continue; }
                var t = c.Body.transform;
                float speed = (pos - c.LastPos).magnitude / (float)PollInterval;
                c.LastPos = pos;
                Outgoing.Add(new ObjectPose { Id = CreatureWire.Hash(c.Id), X = pos.x, Y = pos.y, Z = pos.z, Yaw = t.eulerAngles.y, Flags = (byte)Mathf.Clamp(speed * 10f, 0, 255) });
                SendState(c, hp, now);
            }
        }
        if (Outgoing.Count > 0) Plugin.Net.Broadcast(ObjectPose.Encode(Outgoing, creatures: true));
        if (IsHost) Handoff(now);

        if (vanished == null) return;
        if (vanished.Count >= UnloadGuard) { Log($"Creatures: {vanished.Count} vanished at once; not telling anyone."); foreach (var c in vanished) Untrack(c); return; }
        foreach (var c in vanished)
        {
            // A copy only dies here if we killed it ourselves. Either way it's over.
            bool exploded = c.Kind == CreatureKind.Explosive && (c.Blown || (c.X != null && (!Alive(c.X) || c.X._hasExploded)));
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
            if (!_looksFailed)
                try { LookAlive(c); }
                catch (Exception e) { _looksFailed = true; Log($"Creatures: copies won't glow or make their sounds ({e.Message})."); }
        }
    }

    private static bool _looksFailed;

    /// <summary>A copy as it looks and sounds where it's run: a mandragora's running sound, an explosive carrot's
    /// glow, warning light and fizz while it chases.</summary>
    private static void LookAlive(Local c)
    {
        if (c.M != null)
        {
            var run = c.M.RunSource;
            if (run == null) return;
            if (c.Speed > 0.5f && !run.isPlaying) run.Play();
            else if (c.Speed < 0.2f && run.isPlaying) run.Stop();
            return;
        }
        var x = c.X;
        if (c.RemoteArmed)
        {
            c.ArmedTime += Time.deltaTime;
            x._isArmed = true;
            x._armedTime = c.ArmedTime;
            if (x._chaseAudio != null && !x._chaseAudio.isPlaying) x._chaseAudio.Play();
        }
        else if (x._isArmed)
        {
            x._isArmed = false;
            if (x._chaseAudio != null) x._chaseAudio.Stop();
        }
        x.UpdateEmission();
    }

    // ---- Health, the fuse and the scream -------------------------------------------------------------

    private static void SendState(Local c, float hp, double now, bool force = false)
    {
        bool armed = c.X != null && c.X._isArmed;
        if (!force && Math.Abs(hp - c.SentHp) < 0.001f && !(armed && now >= c.NextState)) return;
        c.SentHp = hp;
        c.NextState = now + StateEvery;
        float fuse = c.X != null ? c.X._armedTime : 0;
        Channel.Send(MsgType.CreatureState, CreatureWire.Encode(c.Id, armed ? 1u : 0u, hp, fuse));
    }

    private static void OnState(byte[] p)
    {
        if (!_ready) return;
        if (IsHost && Channel.From != null) Channel.Broadcast(MsgType.CreatureState, p, except: Channel.From);
        var m = CreatureWire.Decode(p);
        if (!All.TryGetValue(m.Id, out var c) || c.Owner == Me) return;
        c.RemoteArmed = m.Value == 1;
        c.ArmedTime = m.Y;
        float hp = m.X;
        if (c.Kind == CreatureKind.Mandragora && hp <= 0 && !c.Dead)
        {
            c.Dead = true;
            MarkDeadInSave(c);
            if (c.Exists) ShowDead(c, fall: true);
            return;
        }
        if (!c.Exists || hp <= 0) return;
        if (c.M != null) { if (c.M.Health != null && Math.Abs(c.M.Health.Current - hp) > 0.001f) c.M.Health.SetCurrent(hp); }
        else c.X._health = Mathf.RoundToInt(hp);
        c.Hp = HealthOf(c); // not a hit of ours
    }

    /// <summary>A mandragora screamed in our game (Harmony, ScreamState.Enter).</summary>
    internal static void Screamed(Mandragora m)
    {
        if (_stopped || !_ready || m == null) return;
        foreach (var c in All.Values)
            if (!c.Copy && c.M != null && c.M.Pointer == m.Pointer)
            {
                Channel.Send(MsgType.CreatureScream, CreatureWire.Encode(c.Id, 0));
                return;
            }
    }

    private static void OnScream(byte[] p)
    {
        if (!_ready) return;
        if (IsHost && Channel.From != null) Channel.Broadcast(MsgType.CreatureScream, p, except: Channel.From);
        var m = CreatureWire.Decode(p);
        if (!All.TryGetValue(m.Id, out var c) || !c.Exists || c.M == null) return;
        // What the game does when it screams, other than the close-up (that's for whoever woke it): the scream itself,
        // where it is, and it's on the map.
        try { if (c.M.WakeUpSource != null) c.M.WakeUpSource.Play(); } catch { }
        try { c.M.DiscoverOnMap(); } catch { }
        try { if (c.M.Animator != null) c.M.Animator.SetBool(MandragoraAnimId.SLEEP, false); } catch { }
        // As alone, whoever is there when it wakes gets the game's close-up of its face.
        try
        {
            var me = Game.World?.Player;
            if (me != null && Vector3.Distance(me.GetPosition(), c.M.transform.position) <= ScreamCloseUp
                && Game.Config != null && Game.Config.HasFeature(FeatureFlag.MandragoraScreamerCamera))
                Game.World.MandragoraScreamer?.Play(c.M);
        }
        catch (Exception e) { Log($"Creatures: no scream close-up ({e.Message})."); }
    }

    // ---- Nearest player (host) ---------------------------------------------------------------------

    /// <summary>Awake ones go to whichever player is clearly closest, as alone they react to the (only) player.</summary>
    private static void Handoff(double now)
    {
        var me = Game.World?.Player;
        if (me == null) return;
        foreach (var c in All.Values)
        {
            if (c.Owner == 0 || c.Dead) { c.Candidate = 0; continue; }
            Vector3 at = c.Owner == Me && c.Exists ? c.Body.transform.position : c.Target;
            float ownerD = DistanceTo(c.Owner, at, me);
            uint best = 0;
            float bestD = float.MaxValue;
            foreach (var s in Players())
            {
                float d = DistanceTo(s, at, me);
                if (d < bestD) { bestD = d; best = s; }
            }
            if (best == 0 || best == c.Owner || bestD > HandoffRange || bestD + HandoffMargin >= ownerD) { c.Candidate = 0; continue; }
            if (c.Candidate != best) { c.Candidate = best; c.CandidateSince = now; continue; }
            if (now - c.CandidateSince < HandoffAfter) continue;
            c.Candidate = 0;
            if (!Table.Give(best, c.Id)) continue;
            Log($"Creatures: {c.Kind} goes to the nearest player.");
            SetOwner(c, best, c.Owner == Me ? default : c.Target, announce: true);
        }
    }

    private static IEnumerable<uint> Players()
    {
        yield return Me;
        foreach (var s in Sessions.Values) if (s != 0) yield return s;
    }

    private static float DistanceTo(uint session, Vector3 at, PlayerCharacter me)
    {
        if (session == Me) return Vector3.Distance(me.GetPosition(), at);
        return Ghosts.TryPose(session, out var p, out _) ? Vector3.Distance(p, at) : float.MaxValue;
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
            if (c.Owner == 0 || c.Owner == Me) continue;
            c.Target = new Vector3(p.X, p.Y, p.Z);
            c.TargetYaw = p.Yaw;
            c.Speed = p.Flags / 10f;
            if (!c.Exists) Store(c, c.Target, c.TargetYaw); // not out here: it comes out where it's got to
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
        Vector3 p = c.Copy ? c.Target : c.Exists ? c.Body.transform.position : c.Owner != 0 && c.Owner != Me ? c.Target : Saved(c);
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
        if (!c.Exists) { if (at != default) { c.Target = at; Store(c, at, c.TargetYaw); } return; }
        if (owner == Me)
        {
            if (c.Copy) MakeReal(c, awake: true);
            c.LastPos = c.Body.transform.position;
            // We grabbed it while it was someone else's: now it's ours, catch it as the game would have.
            if (c.CatchBy != null && Peer.Now < c.CatchUntil && c.M != null)
            {
                var by = c.CatchBy;
                c.CatchBy = null;
                try { if (c.M.CanInteract(by)) c.M.Interact(new InteractionData(by, default)); }
                catch (Exception e) { Log($"Creatures: couldn't catch it: {e.Message}"); }
            }
        }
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
        if (!c.Exists)
        {
            // Not out here (too far for the game to bring it out), but it may well be in sight: the bang still shows.
            if (m.Value == 1 && c.Kind == CreatureKind.Explosive) BangFar(new Vector3(m.X, m.Y, m.Z));
            MarkRemoved(c);
            Log($"Creatures: {c.Kind} {(m.Value == 1 ? "exploded" : "is gone")} for another player.");
            return;
        }
        if (m.Value == 1 && c.X != null)
        {
            // The bang, and it throws us about if we're close, as alone (the game checks the distance, and we drop
            // carrots as alone). What it digs up happened in the other game.
            var at = new Vector3(m.X, m.Y, m.Z);
            try { _blastRadius = c.X._explosionRadius; } catch { }
            try { Game.World.PlayExplosionVfx(at, _blastRadius); } catch { } // the game's bang: effect and sound
            try { c.X.PushPlayer(at); } catch (Exception e) { Log($"Creatures: couldn't throw you about ({e.Message})."); }
        }
        MarkRemoved(c);
        Log($"Creatures: {c.Kind} {(m.Value == 1 ? "exploded" : "is gone")} for another player.");
    }

    private static float _blastRadius = 6f; // an explosive carrot's, once we've seen one

    private static void BangFar(Vector3 at)
    {
        var cam = Camera.main;
        if (cam != null && (cam.transform.position - at).sqrMagnitude > 300f * 300f) return;
        foreach (var o in All.Values)
            if (o.X != null && Alive(o.X)) { try { _blastRadius = o.X._explosionRadius; } catch { } break; }
        try { Game.World.PlayExplosionVfx(at, _blastRadius); } catch { }
    }

    // ---- Catching one another player runs ------------------------------------------------------------

    private static Local CopyOf(Mandragora m)
    {
        if (m == null || !_ready) return null;
        foreach (var c in All.Values) if (c.Copy && c.M != null && c.M.Pointer == m.Pointer) return c;
        return null;
    }

    /// <summary>A knocked-out mandragora someone else's game still shows can be picked up, as alone (the game only
    /// lets you pick up one it runs itself).</summary>
    internal static bool CanGrabCopy(Mandragora m) =>
        !_stopped && CopyOf(m) is { } c && c.Dead && !c.M.IsCollected;

    /// <summary>Grabbed one someone else runs: take it over (as a hit would), and catch it as soon as it's ours.</summary>
    internal static bool GrabCopy(Mandragora m, GameObject by)
    {
        var c = CopyOf(m);
        if (c == null || _stopped) return false;
        c.CatchBy = by;
        c.CatchUntil = Peer.Now + 3;
        c.ClaimedAt = 0;
        Claim(c, Peer.Now, hit: true);
        return true;
    }

    // ---- The host's list -----------------------------------------------------------------------------

    private static void SendList(Link to)
    {
        var list = new List<CreatureEntry>();
        foreach (var c in All.Values)
        {
            if (Removed(c)) continue;
            Vector3 p; float yaw;
            if (c.Exists) { var t = c.Body.transform; p = c.Copy ? c.Target : t.position; yaw = c.Copy ? c.TargetYaw : t.eulerAngles.y; }
            else if (c.Owner != 0 && c.Owner != Me) { p = c.Target; yaw = c.TargetYaw; }
            else { p = Saved(c); yaw = c.Kind == CreatureKind.Mandragora ? ((Quaternion)MSpawn(c.Id).State.Rotation).eulerAngles.y : 0; }
            var e = new CreatureEntry { Id = c.Id, Kind = c.Kind, Owner = c.Owner, Px = p.x, Py = p.y, Pz = p.z, Yaw = yaw, Health = c.Dead ? -1 : c.Exists ? HealthOf(c) : 0 }; // -1: knocked out
            if (c.Kind == CreatureKind.Mandragora) e.Area = MSpawn(c.Id)?.State?.AreaId ?? "";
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
            // Ours alone (our own save's, or gone in the host's world).
            Untrack(c);
            MarkRemoved(c);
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
        if (!Ensure(e, pos)) return;
        if (!All.TryGetValue(e.Id, out var c)) { c = new Local { Id = e.Id, Kind = e.Kind }; Track(c); }
        c.Target = pos;
        c.TargetYaw = e.Yaw;
        Store(c, pos, e.Yaw);
        Refresh(silent: true);
        if (e.Owner != 0 && e.Owner != Me) { c.Owner = e.Owner; if (c.Exists) MakeCopy(c); }
        else if (e.Owner == 0)
        {
            c.Owner = 0;
            if (c.Exists && (c.Copy || (c.Body.transform.position - pos).sqrMagnitude > 0.25f)) MakeReal(c, awake: false);
        }
        if (e.Kind == CreatureKind.Mandragora && e.Health < 0 && !c.Dead)
        {
            c.Dead = true;
            MarkDeadInSave(c);
            if (c.Exists) ShowDead(c, fall: false);
        }
        if (c.Exists) c.Hp = HealthOf(c);
    }

    /// <summary>Make sure our list has it, and that it isn't gone in our world (it isn't in the host's).</summary>
    private static bool Ensure(CreatureEntry e, Vector3 pos)
    {
        var w = Game.World;
        if (e.Kind == CreatureKind.Mandragora)
        {
            var s = MSpawn(e.Id);
            if (s == null)
            {
                if (!w._saveAreas.ContainsKey(e.Area)) { Log($"Creatures: no field area '{e.Area}' here."); return false; }
                var st = new MandragoraSave { AreaId = e.Area, Position = pos, Rotation = Quaternion.Euler(0, e.Yaw, 0), Activity = MandragoraActivity.Sleeping };
                w.RegisterMandragoraSpawn(e.Id, w._saveAreas[e.Area].TryCast<FieldArea>(), st);
                return MSpawn(e.Id) != null;
            }
            if (s.State == null || s.State.Removed)
            {
                if (Alive(s.Actor)) return false; // out and dead here: leave it to the game
                s.State = new MandragoraSave { AreaId = e.Area, Position = pos, Rotation = Quaternion.Euler(0, e.Yaw, 0), Activity = MandragoraActivity.Sleeping };
            }
            return true;
        }
        else
        {
            var s = XSpawn(e.Id);
            if (s == null)
            {
                w.RegisterExplosiveCarrotSpawn(e.Id, new ExplosiveCarrotSave { Position = pos, HasPosition = true }, w.FindCreatureField(pos));
                return XSpawn(e.Id) != null;
            }
            if (s.State == null || s.State.Removed)
            {
                if (Alive(s.Actor)) return false;
                s.State = new ExplosiveCarrotSave { Position = pos, HasPosition = true };
            }
            return true;
        }
    }

    /// <summary>Gone for good in our game's list too (and if it's out, put away without a reward).</summary>
    private static void MarkRemoved(Local c)
    {
        try
        {
            if (c.Exists) RemoveForGood(c);
            if (c.Kind == CreatureKind.Mandragora) { var s = MSpawn(c.Id); if (s != null) { s.State ??= new MandragoraSave(); s.State.Removed = true; } }
            else { var s = XSpawn(c.Id); if (s != null) { s.State ??= new ExplosiveCarrotSave(); s.State.Removed = true; } }
        }
        catch (Exception e) { Log($"Creatures: couldn't put one away: {e.Message}"); }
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
            if (c.Dead) ShowDead(c, fall: false);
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
            if (c.Dead) { ShowDead(c, fall: false); return; } // lies there, for anyone to pick up
            if (c.M.Machine == null) return; // just spawned: it starts asleep by itself
            var s = c.M.Capture();
            s.Position = pos;
            s.Rotation = rot;
            s.HasDestination = false;
            s.TimeInState = 0;
            s.Activity = awake ? MandragoraActivity.Running : MandragoraActivity.Sleeping;
            c.M.Restore(s);
            FixHealth(c);
        }
        else
        {
            c.X.enabled = true;
            if (awake && c.RemoteArmed)
            {
                // Taken over while it chases: it chases us now, the fuse carrying on where it was.
                c.X._isArmed = true;
                c.X._armedTime = c.ArmedTime;
                c.RemoteArmed = false;
            }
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

    private static bool IsOver(Local c) => c.M != null ? c.M.IsCollected : c.X._hasExploded || c.X._health <= 0;
    private static bool IsAwake(Local c) => c.M != null ? c.M.Machine != null && !c.M.IsSleeping && !c.M.IsRestoring && !c.M.IsDead : c.X._isArmed;
    private static float HealthOf(Local c) => c.M != null ? (c.M.Health != null ? c.M.Health.Current : 0) : c.X._health;
    private static Animator AnimatorOf(Local c) => c.M != null ? c.M.Animator : c.X._animator;
    private static int SpeedId(Local c) => c.M != null ? MandragoraAnimId.SPEED : ExplosiveCarrot.SPEED;
    private static bool Alive(Object o) => o != null && !o.WasCollected && o;

    /// <summary>
    /// A mandragora that isn't dead has its health, as alone. Moving one here (MakeReal) goes through the game's save
    /// path, which keeps the health it had; one brought out here for the first time can have none yet, and the game
    /// then takes it for dead and ignores hits (alone, a hit wakes it).
    /// </summary>
    private static void FixHealth(Local c)
    {
        var m = c.M;
        if (m == null || m.IsDead || m.IsCollected || m.Health == null) return;
        if (!m.Health.IsDead && m.Health.Current > 0) return;
        m.Health.ResetToMax();
        if (_healthLogs++ == 0) Log($"Creatures: a mandragora here had no health; set to full ({m.Health.Current:0}), as alone.");
    }

    private static int _healthLogs;

    /// <summary>Knocked out in another game: it falls here too (the game's death sound, pose and sparkle).</summary>
    private static void ShowDead(Local c, bool fall)
    {
        var m = c.M;
        if (m == null || !Alive(m)) return;
        try
        {
            m.IsSleeping = false;
            m.IsDead = true;
            c.Speed = 0;
            if (m.RunSource != null && m.RunSource.isPlaying) m.RunSource.Stop();
            if (m.Animator != null) { m.Animator.SetBool(MandragoraAnimId.SLEEP, false); m.Animator.SetBool(MandragoraAnimId.IS_DEAD, true); m.Animator.SetFloat(MandragoraAnimId.SPEED, 0f); }
            if (m.LootVfx != null && !m.LootVfx.isPlaying) m.LootVfx.Play();
            if (fall && m.DeathSource != null) m.DeathSource.Play();
        }
        catch (Exception e) { Log($"Creatures: couldn't show a knocked-out mandragora: {e.Message}"); }
    }

    /// <summary>In the game's list as knocked out, so it comes out that way here later.</summary>
    private static void MarkDeadInSave(Local c)
    {
        var s = MSpawn(c.Id)?.State;
        if (s != null) s.Activity = MandragoraActivity.Dead;
    }

    private static void Track(Local c)
    {
        All[c.Id] = c;
        ByHash[CreatureWire.Hash(c.Id)] = c;
        c.LastPos = c.LastSeen = c.Target = Saved(c);
    }

    private static void Untrack(Local c)
    {
        All.Remove(c.Id);
        ByHash.Remove(CreatureWire.Hash(c.Id));
    }

    private static void Log(string s) { if (_logBudget-- > 0) Plugin.Logger.LogInfo(s); }

    // Testing aid: guests reported they couldn't pull mandragoras out of the ground. Say what each hit found.
    private static int _hitLogs = 30;
    private static (IntPtr M, string When) _lastHit;

    internal static void NoteHit(Mandragora m, float damage, string when)
    {
        if (_hitLogs <= 0 || m == null) return;
        if (_lastHit.M == m.Pointer && _lastHit.When == when) return; // one line per mandragora and stage, not per frame
        _lastHit = (m.Pointer, when);
        _hitLogs--;
        Local c = null;
        foreach (var l in All.Values) if (l.M != null && l.M.Pointer == m.Pointer) { c = l; break; }
        string state = "?";
        try { var cur = m.Machine?.Current; state = cur == null ? "none" : cur.Cast<Il2CppSystem.Object>().GetIl2CppType().Name; } catch { }
        Plugin.Logger.LogInfo($"Creatures: mandragora hit {when} ({damage:0.##} damage): " +
            (c == null ? "not in the shared list" : $"'{c.Id}' owner {c.Owner} copy {c.Copy}") +
            $", sleeping {m.IsSleeping}, dead {m.IsDead}, enabled {m.enabled}, restoring {m.IsRestoring}, state {state}, health {(m.Health != null ? m.Health.Current : -1):0.##}, mode {Plugin.Net.Mode}");
    }
}

[HarmonyLib.HarmonyPatch]
internal static class CreaturePatches
{
    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(Mandragora), nameof(Mandragora.CanInteract))]
    private static void AfterCanInteract(Mandragora __instance, ref bool __result)
    {
        if (__result) return;
        try { if (Creatures.CanGrabCopy(__instance)) __result = true; } catch { }
    }

    [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(Mandragora), nameof(Mandragora.ReceiveDamage), typeof(float), typeof(bool))]
    private static void BeforeDamage(Mandragora __instance, float damage)
    {
        try { if (Plugin.Net.Mode != NetMode.Off) Creatures.NoteHit(__instance, damage, "before"); } catch { }
    }

    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(Mandragora), nameof(Mandragora.ReceiveDamage), typeof(float), typeof(bool))]
    private static void AfterDamage(Mandragora __instance, float damage)
    {
        try { if (Plugin.Net.Mode != NetMode.Off) Creatures.NoteHit(__instance, damage, "after"); } catch { }
    }

    [HarmonyLib.HarmonyPrefix, HarmonyLib.HarmonyPatch(typeof(Mandragora), nameof(Mandragora.Interact))]
    private static bool BeforeInteract(Mandragora __instance, InteractionData data)
    {
        try { return !Creatures.GrabCopy(__instance, data.Interactor); }
        catch { return true; }
    }
}

[HarmonyLib.HarmonyPatch]
internal static class CreatureScreamPatch
{
    [HarmonyLib.HarmonyPostfix, HarmonyLib.HarmonyPatch(typeof(QuadrillionCarrots.AI.MandragoraStates.ScreamState), nameof(QuadrillionCarrots.AI.MandragoraStates.ScreamState.Enter))]
    private static void AfterEnter(QuadrillionCarrots.AI.MandragoraStates.ScreamState __instance)
    {
        try { Creatures.Screamed(__instance.Context); } catch { }
    }
}
