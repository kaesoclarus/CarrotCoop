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

    private const float Opacity = 0.35f;     // see-through, so it doesn't hide what you're pointing at
    private const double FadeTime = 2.5;     // fades out over its last seconds

    private sealed class Marker
    {
        public GameObject Root, Tag;
        public double Until;
        public readonly List<(Material Mat, Color Color)> Parts = new();
        public float LastAlpha = -1;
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
            Fade(m);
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
        var marker = new Marker { Root = root, Until = Peer.Now + Duration };
        // A slim, see-through beam you can still spot from a distance, and a small ball where it touches the ground.
        AddPart(marker, PrimitiveType.Cylinder, new Vector3(0, 3f, 0), new Vector3(0.06f, 3f, 0.06f), color);
        AddPart(marker, PrimitiveType.Sphere, new Vector3(0, 0.2f, 0), new Vector3(0.35f, 0.35f, 0.35f), color);
        try
        {
            marker.Tag = NameTag.Attach(root.transform, name);
            if (marker.Tag != null)
            {
                marker.Tag.transform.localPosition = new Vector3(0, 1.6f, 0);
                marker.Tag.transform.localScale = Vector3.one * 0.8f;
            }
        }
        catch { /* the marker works without its label */ }
        Markers[session] = marker;
        Fade(marker);
    }

    private static void AddPart(Marker m, PrimitiveType type, Vector3 pos, Vector3 scale, Color color)
    {
        var go = Ghost.Part(type, m.Root.transform, pos, scale);
        Ghost.Tint(go, color);
        try
        {
            var r = go.GetComponent<Renderer>();
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            var mat = r.material;
            MakeSeeThrough(mat);
            m.Parts.Add((mat, color));
        }
        catch (Exception e) { Plugin.Logger.LogWarning($"Ping marker: couldn't make it see-through ({e.Message})."); }
    }

    /// <summary>Switch a URP Lit material to transparent (alpha blended, no depth writes). Each step is tried on its
    /// own: some Unity calls that take names aren't usable through the interop on this Unity version, so the log says
    /// which step failed and the others still apply.</summary>
    private static void MakeSeeThrough(Material mat)
    {
        Try("surface", () => mat.SetFloat(Shader.PropertyToID("_Surface"), 1f));
        Try("blend", () => mat.SetFloat(Shader.PropertyToID("_Blend"), 0f));
        Try("src-blend", () => mat.SetFloat(Shader.PropertyToID("_SrcBlend"), (float)UnityEngine.Rendering.BlendMode.SrcAlpha));
        Try("dst-blend", () => mat.SetFloat(Shader.PropertyToID("_DstBlend"), (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha));
        Try("src-blend-alpha", () => mat.SetFloat(Shader.PropertyToID("_SrcBlendAlpha"), (float)UnityEngine.Rendering.BlendMode.One));
        Try("dst-blend-alpha", () => mat.SetFloat(Shader.PropertyToID("_DstBlendAlpha"), (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha));
        Try("zwrite", () => mat.SetFloat(Shader.PropertyToID("_ZWrite"), 0f));
        Try("render-queue", () => mat.renderQueue = 3000);
        Try("render-type-tag", () => mat.SetOverrideTag("RenderType", "Transparent"));
        // The transparent shader variant: by name, else through the keyword list.
        if (!Try("keyword", () => mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT")))
            Try("keyword-list", () =>
            {
                var kw = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStringArray(1);
                kw[0] = "_SURFACE_TYPE_TRANSPARENT";
                mat.shaderKeywords = kw;
            });
    }

    private static readonly HashSet<string> FailedSteps = new();

    private static bool Try(string step, Action a)
    {
        try { a(); return true; }
        catch (Exception e)
        {
            if (FailedSteps.Add(step)) Plugin.Logger.LogWarning($"Ping marker: see-through step '{step}' failed: {e.Message}");
            return false;
        }
    }

    /// <summary>Set the marker's opacity: steady, then fading out over its last seconds.</summary>
    private static void Fade(Marker m)
    {
        float k = (float)Math.Clamp((m.Until - Peer.Now) / FadeTime, 0, 1);
        float a = Opacity * k;
        if (Math.Abs(a - m.LastAlpha) < 0.005f) return;
        m.LastAlpha = a;
        foreach (var (mat, c) in m.Parts)
        {
            if (mat == null || mat.WasCollected) continue;
            var col = new Color(c.r, c.g, c.b, a);
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", col);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", col);
        }
        if (m.Tag != null && !m.Tag.WasCollected && m.Tag) NameTag.SetAlpha(m.Tag, Math.Min(1f, 0.4f + k * 0.6f) * 0.85f);
    }

    private static void Clear(uint session)
    {
        if (!Markers.Remove(session, out var m)) return;
        if (m.Root != null && !m.Root.WasCollected && m.Root) Object.Destroy(m.Root);
    }
}
