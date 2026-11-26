using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// "Look here": click the middle mouse button (or the configured key) to drop a marker where you're looking. Everyone sees a tall beam in your
/// colour with your name on it for a few seconds, plus a message saying how far away it is.
/// </summary>
internal static class Pings
{
    internal static Key PingKey = Key.None;
    private enum MouseButtonChoice { None, Middle, Back, Forward }
    private static MouseButtonChoice _mouseButton = MouseButtonChoice.Middle;
    internal static string BindingName => _mouseButton switch
    {
        MouseButtonChoice.Middle => "middle mouse",
        MouseButtonChoice.Back => "mouse back button",
        MouseButtonChoice.Forward => "mouse forward button",
        _ => PingKey.ToString(),
    };
    private const double Duration = 8;
    private const float MaxDistance = 300f;
    private const double Cooldown = 0.5;

    private sealed class Marker
    {
        public GameObject Root, Tag;
        public double Until;
    }

    private static readonly Dictionary<uint, Marker> Markers = new();
    private static double _nextAllowed;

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
            return b != null && b.wasPressedThisFrame;
        }
        var key = Keyboard.current?[PingKey];
        return key != null && key.wasPressedThisFrame;
    }

    public static void Tick()
    {
        if (Pressed() && Peer.Now >= _nextAllowed) PingHere();

        // Expire old markers; keep name tags facing the camera.
        List<uint> done = null;
        foreach (var (session, m) in Markers)
        {
            if (Peer.Now > m.Until || m.Root == null || m.Root.WasCollected || !m.Root) { (done ??= new()).Add(session); continue; }
            if (m.Tag != null && !m.Tag.WasCollected && m.Tag) NameTag.Face(m.Tag);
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
        Show(me, point, "You");
        if (Plugin.Net.Mode == NetMode.Echo) return;
        var b = new byte[16];
        BitConverter.TryWriteBytes(b.AsSpan(0), me);
        BitConverter.TryWriteBytes(b.AsSpan(4), point.x);
        BitConverter.TryWriteBytes(b.AsSpan(8), point.y);
        BitConverter.TryWriteBytes(b.AsSpan(12), point.z);
        Plugin.Reliable.Send(MsgType.Ping, b);
    }

    private static void OnPing(byte[] p)
    {
        if (p.Length < 16) return;
        uint session = BitConverter.ToUInt32(p, 0);
        if (session == Plugin.Reliable.Session) return;
        var pos = new Vector3(BitConverter.ToSingle(p, 4), BitConverter.ToSingle(p, 8), BitConverter.ToSingle(p, 12));
        string name = Connection.NameOf(session);
        Show(session, pos, name);
        var cam = Camera.main;
        string where = cam != null ? $" ({Vector3.Distance(cam.transform.position, pos):0} m away)" : "";
        Hud.Show($"{name} pinged a spot{where}.");
    }

    private static void Show(uint session, Vector3 pos, string name)
    {
        Clear(session);
        var color = Ghosts.ColorOf(session);
        var root = new GameObject($"CarrotCoop Ping {session:X8}");
        Object.DontDestroyOnLoad(root);
        root.transform.position = pos;
        // A thin tall beam you can spot from far away, and a ball where it touches the ground.
        Ghost.Tint(Ghost.Part(PrimitiveType.Cylinder, root.transform, new Vector3(0, 10f, 0), new Vector3(0.12f, 10f, 0.12f)), color);
        Ghost.Tint(Ghost.Part(PrimitiveType.Sphere, root.transform, new Vector3(0, 0.3f, 0), new Vector3(0.6f, 0.6f, 0.6f)), color);
        GameObject tag = null;
        try
        {
            tag = NameTag.Attach(root.transform, name);
            if (tag != null) tag.transform.localPosition = new Vector3(0, 2.5f, 0);
        }
        catch { /* the marker works without its label */ }
        Markers[session] = new Marker { Root = root, Tag = tag, Until = Peer.Now + Duration };
    }

    private static void Clear(uint session)
    {
        if (!Markers.Remove(session, out var m)) return;
        if (m.Root != null && !m.Root.WasCollected && m.Root) Object.Destroy(m.Root);
    }
}
