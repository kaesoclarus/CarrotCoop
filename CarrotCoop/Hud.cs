using System;
using System.Collections.Generic;
using System.Text;
using Il2CppInterop.Runtime;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// On-screen messages (top-left): short notices that fade out ("Sam joined"), plus one persistent prompt line
/// ("Sam is hosting, press F7 to join"). Everything is also written to the log.
///
/// This class only queues text; drawing is in <see cref="HudView"/>, which uses the game's TextMeshPro. If that
/// fails (or a game update removes it), messages still go to the log and nothing else is affected.
/// </summary>
internal static class Hud
{
    internal static bool Enabled = true;
    private const int MaxNotices = 5;

    private static readonly object Lock = new();
    private static readonly List<(string Text, bool Warn, double Until)> Notices = new();
    private static string _prompt;
    private static bool _failed;
    private static string _lastRendered;

    public static void Show(string text, bool warn = false, double seconds = 7)
    {
        if (warn) Plugin.Logger.LogWarning(text); else Plugin.Logger.LogInfo(text);
        lock (Lock)
        {
            Notices.Add((text, warn, Peer.Now + seconds));
            if (Notices.Count > MaxNotices) Notices.RemoveAt(0);
        }
    }

    /// <summary>Set or clear (null) the persistent prompt line.</summary>
    public static void SetPrompt(string text)
    {
        if (text == _prompt) return;
        if (text != null) Plugin.Logger.LogInfo($"Prompt: {text}");
        _prompt = text;
    }

    /// <summary>Main thread, once per frame while the player exists.</summary>
    public static void Tick()
    {
        if (!Enabled || _failed) return;
        string text = Compose();
        try
        {
            if (!HudView.Ready && !HudView.Build()) return;
            if (text == _lastRendered) return;
            HudView.SetText(text);
            _lastRendered = text;
        }
        catch (Exception e)
        {
            _failed = true;
            Plugin.Logger.LogError($"On-screen messages disabled (they'll only be in the log): {e}");
        }
    }

    private static string Compose()
    {
        double now = Peer.Now;
        var sb = new StringBuilder();
        lock (Lock)
        {
            Notices.RemoveAll(n => n.Until < now);
            foreach (var n in Notices)
            {
                // Fade during the last second.
                int alpha = (int)(Math.Clamp(n.Until - now, 0, 1) * 255);
                string color = n.Warn ? "FFD966" : "FFFFFF";
                sb.Append($"<alpha=#{alpha:X2}><mark=#00000088 padding=\"14,14,6,6\"><color=#{color}>{Escape(n.Text)}</color></mark>\n");
            }
        }
        if (_prompt != null)
            sb.Append($"<alpha=#FF><mark=#000000AA padding=\"14,14,6,6\"><color=#9BE37B>{Escape(_prompt)}</color></mark>\n");
        return sb.ToString();
    }

    // Names come from Steam: keep them from injecting TextMeshPro tags.
    private static string Escape(string s) => s.Replace("<", "<​");

    /// <summary>The font the game's own UI uses (for the HUD and the ghost's name tag).</summary>
    internal static TMP_FontAsset GameFont() => HudView.Font();
}

/// <summary>The actual on-screen text: a screen-space canvas with one TextMeshPro label.</summary>
internal static class HudView
{
    private static GameObject _root;
    private static TextMeshProUGUI _text, _status, _panel, _stats;
    private static TMP_FontAsset _font;
    private static double _nextTry;

    /// <summary>The HUD canvas (null until it's built), for other on-screen elements like ping markers.</summary>
    public static Transform Root => Ready ? _root.transform : null;

    public static bool Ready => _root != null && !_root.WasCollected && _root && _text != null && !_text.WasCollected;

    public static bool Build()
    {
        if (Peer.Now < _nextTry) return false;
        _nextTry = Peer.Now + 5; // the font may not be loaded yet: retry now and then, not every frame
        var font = Font();
        if (font == null) return false;

        _root = new GameObject("CarrotCoop HUD");
        Object.DontDestroyOnLoad(_root);
        var canvas = _root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 30000; // above the game's UI
        var scaler = _root.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);
        scaler.matchWidthOrHeight = 0.5f;

        var go = new GameObject("Messages");
        go.transform.SetParent(_root.transform, false);
        _text = go.AddComponent<TextMeshProUGUI>();
        _text.font = font;
        _text.fontSize = 28;
        _text.richText = true;
        _text.raycastTarget = false;
        _text.alignment = TextAlignmentOptions.TopLeft;
        _text.lineSpacing = 18;
        var rt = _text.rectTransform;
        rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0, 1);
        rt.anchoredPosition = new Vector2(40, -40);
        rt.sizeDelta = new Vector2(1200, 600);
        Outline(_text);
        // Status panel (F8), top-right.
        var sgo = new GameObject("Status");
        sgo.transform.SetParent(_root.transform, false);
        _status = sgo.AddComponent<TextMeshProUGUI>();
        _status.font = font;
        _status.fontSize = 22;
        _status.richText = true;
        _status.raycastTarget = false;
        _status.alignment = TextAlignmentOptions.TopRight;
        _status.lineSpacing = 10;
        var srt = _status.rectTransform;
        srt.anchorMin = srt.anchorMax = srt.pivot = new Vector2(1, 1);
        srt.anchoredPosition = new Vector2(-40, -40);
        srt.sizeDelta = new Vector2(900, 700);

        // Quick chat and player list, left of the middle.
        var pgo = new GameObject("Panel");
        pgo.transform.SetParent(_root.transform, false);
        _panel = pgo.AddComponent<TextMeshProUGUI>();
        _panel.font = font;
        _panel.fontSize = 26;
        _panel.richText = true;
        _panel.raycastTarget = false;
        _panel.alignment = TextAlignmentOptions.Left;
        _panel.lineSpacing = 14;
        var prt = _panel.rectTransform;
        prt.anchorMin = prt.anchorMax = prt.pivot = new Vector2(0, 0.5f);
        prt.anchoredPosition = new Vector2(60, 0);
        prt.sizeDelta = new Vector2(900, 700);
        Outline(_panel);

        // Statistics (F10), top-centre.
        var tgo = new GameObject("Stats");
        tgo.transform.SetParent(_root.transform, false);
        _stats = tgo.AddComponent<TextMeshProUGUI>();
        _stats.font = font;
        _stats.fontSize = 22;
        _stats.richText = true;
        _stats.raycastTarget = false;
        _stats.alignment = TextAlignmentOptions.TopLeft;
        _stats.lineSpacing = 10;
        var trt = _stats.rectTransform;
        trt.anchorMin = trt.anchorMax = trt.pivot = new Vector2(0.5f, 1);
        trt.anchoredPosition = new Vector2(0, -40);
        trt.sizeDelta = new Vector2(1200, 700);

        Plugin.Logger.LogInfo($"On-screen messages ready (font '{font.name}').");
        return true;
    }

    /// <summary>A thin black edge on the letters, so text stays readable over bright ground and sky.</summary>
    private static void Outline(TextMeshProUGUI t)
    {
        try { t.outlineWidth = 0.18f; t.outlineColor = new Color32(0, 0, 0, 255); }
        catch (Exception e) { Plugin.Logger.LogWarning($"On-screen messages: no text outline ({e.Message})."); }
    }

    public static void SetText(string s) => _text.text = s;
    public static void SetPanel(string s) { if (_panel != null && !_panel.WasCollected) _panel.text = s; }
    public static void SetStatus(string s) { if (_status != null && !_status.WasCollected) _status.text = s; }
    public static void SetStats(string s) { if (_stats != null && !_stats.WasCollected) _stats.text = s; }

    public static TMP_FontAsset Font()
    {
        if (_font != null && !_font.WasCollected && _font) return _font;
        // Prefer the font of a label that's actually in the scene, so it matches the game's look.
        foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<TextMeshProUGUI>()))
        {
            var t = o.TryCast<TextMeshProUGUI>();
            if (t != null && t.font != null && t.gameObject.scene.IsValid()) { _font = t.font; return _font; }
        }
        try { _font = TMP_Settings.defaultFontAsset; } catch { }
        if (_font != null) return _font;
        foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<TMP_FontAsset>()))
        {
            _font = o.TryCast<TMP_FontAsset>();
            if (_font != null) return _font;
        }
        return null;
    }
}

/// <summary>The teammate's name floating above the ghost, always facing the camera.</summary>
internal static class NameTag
{
    public static GameObject Attach(Transform ghostRoot, string name)
    {
        var font = Hud.GameFont();
        if (font == null) return null;
        var go = new GameObject("Name Tag");
        go.transform.SetParent(ghostRoot, false);
        go.transform.localPosition = new Vector3(0, 2.25f, 0);
        var t = go.AddComponent<TextMeshPro>();
        t.font = font;
        t.fontSize = 3;
        t.alignment = TextAlignmentOptions.Center;
        t.richText = false;
        t.color = new Color(1f, 0.85f, 0.55f);
        t.rectTransform.sizeDelta = new Vector2(8, 1);
        t.text = name;
        return go;
    }

    public static void SetAlpha(GameObject tag, float alpha)
    {
        var t = tag.GetComponent<TextMeshPro>();
        if (t != null) t.alpha = alpha;
    }

    public static void SetName(GameObject tag, string name)
    {
        var t = tag.GetComponent<TextMeshPro>();
        if (t != null && t.text != name) t.text = name;
    }

    /// <summary>Turn the tag to face the camera (call every frame).</summary>
    public static void Face(GameObject tag)
    {
        var cam = Camera.main;
        if (cam == null) return;
        tag.transform.rotation = cam.transform.rotation;
    }
}

/// <summary>
/// Press F8 for a panel (top-right) showing who's connected, each player's ping, the team wallet and what each sync
/// feature has done. Handy during a session to see whether things arrive, without reading the log.
/// </summary>
internal static class StatusPanel
{
    internal static Key ToggleKey = Key.F8;
    private static bool _visible, _shown;
    private static double _next;

    public static void SetKey(string name)
    {
        if (Enum.TryParse<Key>(name?.Trim(), true, out var k) && k != Key.None) ToggleKey = k;
        else Plugin.Logger.LogWarning($"StatusKey '{name}' isn't a key name; using F8.");
    }

    /// <summary>The statistics panel was opened.</summary>
    internal static void Hide() => _visible = false;

    public static void Tick()
    {
        var kb = Keyboard.current;
        var key = kb?[ToggleKey];
        if (Keys.Pressed(key)) { _visible = !_visible; _next = 0; if (_visible) Stats.Hide(); }
        if (!HudView.Ready) return;
        if (!_visible)
        {
            if (_shown) { HudView.SetStatus(""); _shown = false; }
            return;
        }
        if (Peer.Now < _next) return;
        _next = Peer.Now + 0.5;
        HudView.SetStatus(Compose());
        _shown = true;
    }

    private static string Compose()
    {
        var net = Plugin.Net;
        var sb = new StringBuilder();
        void Line(string s, string color = "FFFFFF") =>
            sb.Append($"<mark=#000000AA padding=\"12,12,4,4\"><color=#{color}>{s.Replace("<", "<​")}</color></mark>\n");

        string role = net.Mode switch
        {
            NetMode.Host => $"Hosting ({net.GetType().Name.Replace("Peer", "")}), {net.Links.Count + 1}/{net.MaxPlayers} players",
            NetMode.Join => "Joined a game",
            NetMode.Echo => "Echo test (single PC)",
            _ => net.Mode.ToString(),
        };
        Line($"CarrotCoop {Plugin.Version}: {role}", "9BE37B");

        double now = Peer.Now;
        foreach (var l in net.Links)
        {
            string name = l.RemoteSession != 0 ? Connection.NameOf(l.RemoteSession) : (net.NameOf(l) ?? l.ToString());
            string ping = l.Rtt > 0 ? $"{l.Rtt * 1000:0} ms" : "?";
            string state = l.RemoteSession == 0 ? "connecting" : !l.Alive ? $"silent {now - l.LastReceive:0} s" : "ok";
            int pending = Plugin.Reliable?.PendingTo(l) ?? 0;
            Line($"{name}: {state}, ping {ping}" + (pending > 0 ? $", {pending} message(s) unconfirmed" : ""), l.Alive ? "FFFFFF" : "FFD966");
        }
        if (net.Mode == NetMode.Join)
        {
            var others = string.Join(", ", Connection.OthersPresent);
            if (others.Length > 0) Line($"In this game: {others}");
        }
        if (net.Links.Count == 0 && net.Mode != NetMode.Echo) Line("Nobody connected yet", "FFD966");

        if (Plugin.EconomyEnabled) Line(Economy.StatusLine());
        if (Plugin.HarvestEnabled) Line(HarvestSync.StatusLine());
        if (Plugin.UnlocksEnabled) Line(Unlocks.StatusLine());
        if (Plugin.BoxesEnabled) Line(Boxes.StatusLine());
        if (Plugin.CreaturesEnabled) Line(Creatures.StatusLine());
        if (Plugin.FieldsEnabled) Line(Fields.StatusLine());
        if (Plugin.WorldPartsEnabled) Line(WorldParts.StatusLine());
        if (Plugin.RobotsEnabled) Line(Robots.StatusLine());
        Line($"{ToggleKey} to hide", "AAAAAA");
        return sb.ToString();
    }
}
