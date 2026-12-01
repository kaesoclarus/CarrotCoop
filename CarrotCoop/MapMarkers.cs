using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using QuadrillionCarrots;
using QuadrillionCarrots.UI;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// Teammates and markers on the game's own map, as the game's own map markers: the player's icon in each player's
/// colour, turning with them, and a small one where someone pinged (for a while) or set a waypoint (until it's moved or
/// taken away).
/// </summary>
internal static class MapMarkers
{
    private const double PingSeconds = 45;

    private sealed class Marker { public GameObject Go; public double Until; public bool Waypoint; }

    private static readonly Dictionary<uint, Marker> Players = new();
    private static readonly Dictionary<uint, Marker> Spots = new();
    private static WorldMapMarker _mine;
    private static double _nextLook;
    private static IntPtr _player;

    public static void Tick(PlayerCharacter player)
    {
        if (_player != player.Pointer)
        {
            _player = player.Pointer;
            Clear(Players); Clear(Spots);
            _mine = null; _nextLook = 0;
        }
        if (!Alive(_mine))
        {
            if (Peer.Now < _nextLook) return;
            _nextLook = Peer.Now + 5;
            _mine = FindMine(player);
            if (_mine == null) return;
        }

        foreach (var session in Ghosts.Sessions)
        {
            if (!Ghosts.TryPose(session, out var pos, out var rot)) continue;
            if (!Players.TryGetValue(session, out var m) || !Alive(m.Go))
                Players[session] = m = new Marker { Go = Make("Player", Ghosts.ColorOf(session), 1f, turns: true) };
            if (m.Go == null) continue;
            m.Go.transform.SetPositionAndRotation(pos, rot);
            if (!m.Go.activeSelf) m.Go.SetActive(true);
        }
        List<uint> gone = null;
        foreach (var (session, m) in Players)
            if (Alive(m.Go) && m.Go.activeSelf && !Ghosts.TryPose(session, out _, out _)) m.Go.SetActive(false);
        foreach (var (session, m) in Spots)
            if (!m.Waypoint && Peer.Now > m.Until) (gone ??= new()).Add(session);
        if (gone != null) foreach (var s in gone) Remove(s);
    }

    /// <summary>Someone pinged or set a waypoint. One spot per player.</summary>
    public static void Spot(uint session, Vector3 at, Color color, bool waypoint)
    {
        // A ping doesn't take a waypoint away.
        if (!waypoint && Spots.TryGetValue(session, out var have) && have.Waypoint) return;
        Remove(session);
        if (!Alive(_mine)) return;
        var go = Make("Spot", color, waypoint ? 0.8f : 0.6f, turns: false);
        if (go == null) return;
        go.transform.SetPositionAndRotation(at, Quaternion.Euler(0, 0, 0));
        go.SetActive(true);
        Spots[session] = new Marker { Go = go, Waypoint = waypoint, Until = Peer.Now + PingSeconds };
    }

    public static void Remove(uint session)
    {
        if (Spots.Remove(session, out var m) && Alive(m.Go)) Object.Destroy(m.Go);
    }

    public static void RemovePlayer(uint session)
    {
        if (Players.Remove(session, out var m) && Alive(m.Go)) Object.Destroy(m.Go);
        Remove(session);
    }

    private static WorldMapMarker FindMine(PlayerCharacter player)
    {
        var m = player.GetComponentInChildren<WorldMapMarker>(true);
        if (m != null) return m;
        // Not on the player itself in this version: any marker will do for its looks.
        foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<WorldMapMarker>()))
        {
            var x = o.TryCast<WorldMapMarker>();
            if (x != null && x.gameObject.scene.IsValid() && x._icon != null) return x;
        }
        return null;
    }

    private static GameObject Make(string name, Color color, float size, bool turns)
    {
        try
        {
            var go = new GameObject("CarrotCoop Map " + name);
            go.SetActive(false); // set up before it registers itself
            var m = go.AddComponent(Il2CppType.Of<WorldMapMarker>()).Cast<WorldMapMarker>();
            m._icon = _mine._icon;
            m._color = color;
            m._size = _mine._size * size;
            m._priority = _mine._priority - 1; // our own stays on top
            m._positionOffset = Vector3.zero;
            m._rotateWithObject = turns && _mine._rotateWithObject;
            // The map only shows markers of its own scene.
            SceneManager.MoveGameObjectToScene(go, _mine.gameObject.scene);
            return go;
        }
        catch (Exception e)
        {
            if (!_warned) { _warned = true; Plugin.Logger.LogWarning($"Map markers: {e.Message}"); }
            return null;
        }
    }

    private static bool _warned;

    private static void Clear(Dictionary<uint, Marker> d)
    {
        foreach (var m in d.Values) if (Alive(m.Go)) Object.Destroy(m.Go);
        d.Clear();
    }

    private static bool Alive(Object o) => o != null && !o.WasCollected && o;
}
