using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// "Look here", shooter-style: click the middle mouse button (or the configured key) and a small diamond in your colour
/// appears on everyone's screen over that spot, with your name and the distance under it. It's drawn on the screen (so
/// it shows through walls and terrain), sticks to the screen edge when the spot is behind you, and fades after a few
/// seconds. Nothing is placed in the world.
/// </summary>
internal static class Pings
{
    internal static Key PingKey = Key.None;
    private enum MouseButtonChoice { None, Middle, Back, Forward }
    private static MouseButtonChoice _mouseButton = MouseButtonChoice.Middle;

    private const double Duration = 6;
    private const double FadeTime = 1.5;    // fades out over its last seconds
    private const double PopTime = 0.25;    // quick "pop" when it appears
    private const float MaxDistance = 300f;
    private const double Cooldown = 0.5;
    private const float IconSize = 14f;     // px at 1080p
    private const float EdgeMargin = 40f;   // px kept from the screen edge when off screen

    private sealed class Marker
    {
        public Vector3 World;
        public string Name;                 // null for our own ping (distance only)
        public Color Color;
        public double Born, Until;
        public bool Waypoint;
        public GameObject Root;
        public RectTransform Rect;
        public Image Icon;
        public TextMeshProUGUI Label;
    }

    private static readonly Dictionary<uint, Marker> Markers = new();
    private static double _nextAllowed, _nextLeaveCheck;
    private const float ArriveDistance = 6f;   // our own waypoint goes away when we get this close...
    private const float ArmDistance = 15f;     // ...having been at least this far from it since it was set
    private static bool _waypointArmed;

    public static void Register(ReliableChannel ch) => ch.On(MsgType.Ping, OnPing);

    /// <summary>"MiddleMouse" (default), "MouseBack", "MouseForward", or a keyboard key name like "F6".</summary>
    public static void SetKey(string name)
    {
        var n = (name ?? "").Trim().Replace(" ", "").ToLowerInvariant();
        _mouseButton = n switch
        {
            "" or "middlemouse" or "mousemiddle" or "mouse3" or "middle" => MouseButtonChoice.Middle,
            "mouseback" or "mouse4" or "back" => MouseButtonChoice.Back,
            "mouseforward" or "mouse5" or "forward" => MouseButtonChoice.Forward,
            _ => MouseButtonChoice.None,
        };
        if (_mouseButton != MouseButtonChoice.None) return;
        if (Enum.TryParse<Key>(name.Trim(), true, out var k) && k != Key.None) PingKey = k;
        else { Plugin.Logger.LogWarning($"PingKey '{name}' isn't a key or mouse button name; using the middle mouse button."); _mouseButton = MouseButtonChoice.Middle; }
    }

    private static bool Pressed()
    {
        if (_mouseButton != MouseButtonChoice.None)
        {
            var mouse = Mouse.current;
            if (mouse == null) return false;
            var b = _mouseButton switch
            {
                MouseButtonChoice.Middle => mouse.middleButton,
                MouseButtonChoice.Back => mouse.backButton,
                _ => mouse.forwardButton,
            };
            return Keys.Pressed(b);
        }
        var key = Keyboard.current?[PingKey];
        return Keys.Pressed(key);
    }

    public static void Tick()
    {
        if (Pressed() && Peer.Now >= _nextAllowed) PingHere();
        CheckArrived();
        if (Peer.Now >= _nextLeaveCheck) { _nextLeaveCheck = Peer.Now + 1; DropLeavers(); }

        List<uint> done = null;
        var cam = Camera.main;
        foreach (var (session, m) in Markers)
        {
            if (Peer.Now > m.Until) { (done ??= new()).Add(session); continue; }
            if (m.Root == null && !Build(m)) continue;
            if (m.Root == null || m.Root.WasCollected || !m.Root) { (done ??= new()).Add(session); continue; }
            Place(m, cam);
        }
        if (done != null) foreach (var s in done) Clear(s);
    }

    private static void PingHere()
    {
        _nextAllowed = Peer.Now + Cooldown;
        var cam = Camera.main;
        if (cam == null) return;
        var t = cam.transform;
        var origin = t.position + t.forward * 0.5f;
        var point = Physics.Raycast(origin, t.forward, out var hit, MaxDistance, ~0, QueryTriggerInteraction.Ignore)
            ? hit.point : origin + t.forward * 40f;

        uint me = Plugin.Reliable.Session;
        // With Shift: a waypoint, which stays (also on the map) until you set another or ping it again.
        bool shift = Keyboard.current is { } kb && kb.shiftKey != null && kb.shiftKey.isPressed;
        byte kind = 0;
        if (shift) kind = Markers.TryGetValue(me, out var had) && had.Waypoint && Vector3.Distance(had.World, point) < 8f ? (byte)2 : (byte)1;
        Take(me, point, null, kind);
        if (kind == 1) _waypointArmed = false;
        Send(me, point, kind);
    }

    private static void Send(uint me, Vector3 point, byte kind)
    {
        if (Plugin.Net.Mode == NetMode.Echo) return;
        var b = new byte[17];
        b[16] = kind;
        BitConverter.TryWriteBytes(b.AsSpan(0), me);
        BitConverter.TryWriteBytes(b.AsSpan(4), point.x);
        BitConverter.TryWriteBytes(b.AsSpan(8), point.y);
        BitConverter.TryWriteBytes(b.AsSpan(12), point.z);
        Plugin.Reliable.Send(MsgType.Ping, b);
    }

    /// <summary>Our waypoint is taken away (for everyone) when we walk up to it.</summary>
    private static void CheckArrived()
    {
        uint me = Plugin.Reliable.Session;
        var cam = Camera.main;
        if (cam == null || !Markers.TryGetValue(me, out var m) || !m.Waypoint) return;
        var d = m.World - cam.transform.position;
        d.y = 0;
        float dist = d.magnitude;
        if (dist >= ArmDistance) _waypointArmed = true;
        else if (_waypointArmed && dist < ArriveDistance)
        {
            _waypointArmed = false;
            Take(me, m.World, null, 2);
            Send(me, m.World, 2);
        }
    }

    /// <summary>
    /// Someone who's gone (left, or reconnected: that's a new session) leaves no waypoint behind.
    /// </summary>
    private static void DropLeavers()
    {
        if (Plugin.Net.Mode == NetMode.Echo) return;
        uint me = Plugin.Reliable.Session;
        var present = new HashSet<uint>(Connection.SessionsPresent);
        foreach (var s in Ghosts.Sessions) present.Add(s);
        List<uint> gone = null;
        foreach (var (session, m) in Markers)
            if (session != me && m.Waypoint && !present.Contains(session)) (gone ??= new()).Add(session);
        if (gone == null) return;
        foreach (var s in gone)
        {
            Clear(s);
            if (Plugin.MapEnabled) MapMarkers.Remove(s);
        }
    }

    private static void OnPing(byte[] p)
    {
        if (p.Length < 16) return;
        uint session = BitConverter.ToUInt32(p, 0);
        if (session == Plugin.Reliable.Session) return;
        var pos = new Vector3(BitConverter.ToSingle(p, 4), BitConverter.ToSingle(p, 8), BitConverter.ToSingle(p, 12));
        if (!float.IsFinite(pos.x + pos.y + pos.z)) return;
        Take(session, pos, Connection.NameOf(session), p.Length > 16 ? p[16] : (byte)0);
    }

    /// <param name="kind">0 ping, 1 waypoint, 2 take the waypoint away</param>
    private static void Take(uint session, Vector3 pos, string name, byte kind)
    {
        if (kind == 2)
        {
            Clear(session);
            if (Plugin.MapEnabled) MapMarkers.Remove(session);
            return;
        }
        // A ping while you have a waypoint shows for a moment beside it.
        bool waypoint = kind == 1;
        if (Plugin.MapEnabled) MapMarkers.Spot(session, pos, name == null ? new Color(1f, 0.85f, 0.3f) : Ghosts.ColorOf(session), waypoint);
        Show(session, pos, name, waypoint);
    }

    /// <summary>Where a teammate is, just for us.</summary>
    internal static void ShowPlayer(uint session, Vector3 pos) => Show(session, pos, Connection.NameOf(session), false);

    private static void Show(uint session, Vector3 pos, string name, bool waypoint)
    {
        if (!waypoint && Markers.TryGetValue(session, out var had) && had.Waypoint) return; // the waypoint stays
        Clear(session);
        Markers[session] = new Marker
        {
            World = pos, Name = name, Born = Peer.Now, Until = waypoint ? double.MaxValue : Peer.Now + Duration, Waypoint = waypoint,
            Color = name == null ? new Color(1f, 0.85f, 0.3f) : Ghosts.ColorOf(session),
        };
    }

    // ---- Drawing (on the HUD canvas) -------------------------------------------------------------

    private static bool Build(Marker m)
    {
        var parent = HudView.Root;
        var font = Hud.GameFont();
        if (parent == null || font == null) return false;

        m.Root = new GameObject("CarrotCoop Ping");
        m.Root.transform.SetParent(parent, false);
        m.Rect = m.Root.AddComponent<RectTransform>();
        m.Rect.sizeDelta = new Vector2(IconSize, IconSize);

        // The diamond: a small square turned 45 degrees, with a thin dark outline so it reads on any background.
        var icon = new GameObject("Icon");
        icon.transform.SetParent(m.Root.transform, false);
        m.Icon = icon.AddComponent<Image>();
        m.Icon.raycastTarget = false;
        var irt = m.Icon.rectTransform;
        irt.sizeDelta = new Vector2(IconSize, IconSize);
        irt.localRotation = Quaternion.Euler(0, 0, 45);
        var outline = icon.AddComponent<Outline>();
        outline.effectColor = new Color(0, 0, 0, 0.6f);
        outline.effectDistance = new Vector2(1.5f, -1.5f);

        // Name and distance under it.
        var label = new GameObject("Label");
        label.transform.SetParent(m.Root.transform, false);
        m.Label = label.AddComponent<TextMeshProUGUI>();
        m.Label.font = font;
        m.Label.fontSize = 16;
        m.Label.alignment = TextAlignmentOptions.Top;
        m.Label.raycastTarget = false;
        m.Label.richText = false;
        var lrt = m.Label.rectTransform;
        lrt.sizeDelta = new Vector2(240, 24);
        lrt.anchoredPosition = new Vector2(0, -IconSize - 6);
        return true;
    }

    private static void Place(Marker m, Camera cam)
    {
        if (cam == null) return;
        double age = Peer.Now - m.Born;
        float alpha = (float)Math.Clamp((m.Until - Peer.Now) / FadeTime, 0, 1) * 0.9f;
        float pop = age < PopTime ? 1f + 0.6f * (1f - (float)(age / PopTime)) : 1f;

        var sp = cam.WorldToScreenPoint(m.World);
        bool behind = sp.z < 0;
        float w = Screen.width, h = Screen.height;
        bool onScreen = !behind && sp.x >= EdgeMargin && sp.x <= w - EdgeMargin && sp.y >= EdgeMargin && sp.y <= h - EdgeMargin;
        if (!onScreen)
        {
            // Off screen or behind: slide to the screen edge in the right direction.
            var c = new Vector2(w / 2, h / 2);
            var d = new Vector2(sp.x, sp.y) - c;
            if (behind) d = -d;
            if (d.sqrMagnitude < 1e-3f) d = Vector2.down;
            float sx = (w / 2 - EdgeMargin) / Mathf.Max(Mathf.Abs(d.x), 1e-3f);
            float sy = (h / 2 - EdgeMargin) / Mathf.Max(Mathf.Abs(d.y), 1e-3f);
            var e = c + d * Mathf.Min(sx, sy);
            sp = new Vector3(e.x, e.y, 0);
        }
        m.Rect.position = new Vector3(sp.x, sp.y, 0);
        m.Rect.localScale = Vector3.one * pop;

        m.Icon.color = new Color(m.Color.r, m.Color.g, m.Color.b, alpha);
        int dist = Mathf.RoundToInt(Vector3.Distance(cam.transform.position, m.World));
        string text = m.Name == null ? $"{dist} m" : $"{m.Name} · {dist} m";
        if (m.Label.text != text) m.Label.text = text;
        m.Label.color = new Color(1f, 1f, 1f, onScreen ? alpha : 0f); // edge markers show the diamond only
    }

    private static void Clear(uint session)
    {
        if (!Markers.Remove(session, out var m)) return;
        if (m.Root != null && !m.Root.WasCollected && m.Root) Object.Destroy(m.Root);
    }
}
