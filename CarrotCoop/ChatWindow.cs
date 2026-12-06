using System;
using System.Collections.Generic;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// The text chat's window, bottom-right and always on screen while playing together: the conversation so far, and the
/// line being typed. While typing the mouse is free: drag the corner grip (top-left of the window) to resize it, and
/// scroll the wheel to read back. The size is kept in the config (Network/ChatWidth, ChatHeight).
/// Built on the HUD's own canvas; if anything here fails, chat still works through the message list.
/// </summary>
internal static class ChatWindow
{
    private const float Margin = 30f, Pad = 10f, InputHeight = 34f, Grip = 22f;
    private const float MinW = 280, MinH = 130, MaxW = 1500, MaxH = 950;
    private const int MaxLines = 200;

    internal static BepInEx.Configuration.ConfigEntry<float> Width, Height;

    private static GameObject _go;
    private static RectTransform _rt, _gripRt;
    private static Image _bg, _grip;
    private static TextMeshProUGUI _log, _input;
    private static Canvas _canvas;
    private static bool _failed, _dragging, _typing, _dirty = true;
    private static int _scroll;            // lines scrolled back from the newest
    private static string _line = "";
    private static int _lastFrame = -1;
    private static readonly List<string> Lines = new();

    private static bool Alive => _go != null && !_go.WasCollected && _go;

    public static void Add(string who, string whoColor, string text)
    {
        Lines.Add($"<color=#{whoColor}>{Esc(who)}:</color> {Esc(text)}");
        if (Lines.Count > MaxLines) Lines.RemoveAt(0);
        if (_scroll > 0) _scroll++; // keep looking at the same lines
        _dirty = true;
    }

    public static void Note(string text)
    {
        Lines.Add($"<color=#AAAAAA>{Esc(text)}</color>");
        if (Lines.Count > MaxLines) Lines.RemoveAt(0);
        _dirty = true;
    }

    /// <summary>Every frame while playing together. typing: the line being typed (null: not typing).</summary>
    public static void Tick(string typing, bool show)
    {
        if (_failed) return;
        _lastFrame = Time.frameCount;
        try
        {
            if (!show) { if (Alive && _go.activeSelf) _go.SetActive(false); return; }
            if (!Alive && !Build()) return;
            if (!_go.activeSelf) _go.SetActive(true);

            bool typingNow = typing != null;
            if (typingNow != _typing)
            {
                _typing = typingNow;
                _bg.color = new Color(0, 0, 0, _typing ? 0.72f : 0.38f);
                _grip.gameObject.SetActive(_typing);
                if (!_typing) { _scroll = 0; _dragging = false; }
                _dirty = true;
            }
            if (_typing) Mouse();
            string line = typing ?? "";
            bool cursor = (int)(Peer.Now * 2) % 2 == 0;
            string hint = line.Length == 0 ? "   <color=#FFFFFF66><i>drag the yellow corner to resize</i></color>" : "";
            string input = _typing ? $"<color=#FFD966>> {Esc(line)}{(cursor ? "|" : " ")}</color>{hint}" : "<color=#FFFFFF55>Enter to chat</color>";
            if (input != _line) { _line = input; _input.text = input; }
            if (_dirty) Redraw();
        }
        catch (Exception e)
        {
            _failed = true;
            Plugin.Logger.LogWarning($"Chat window off (chat still shows in the message list): {e.Message}");
            try { if (Alive) Object.Destroy(_go); } catch { }
        }
    }

    /// <summary>From the game's own update: hide the window when we stopped being ticked (left the world).</summary>
    public static void Watchdog()
    {
        if (Alive && _go.activeSelf && Time.frameCount - _lastFrame > 2)
            try { _go.SetActive(false); } catch { }
    }

    public static bool Failed => _failed;

    // ---- Mouse: resize and scroll --------------------------------------------------------------------

    private static void Mouse()
    {
        var m = UnityEngine.InputSystem.Mouse.current;
        if (m == null) return;
        Vector2 pos = m.position.ReadValue();
        if (m.leftButton.wasPressedThisFrame && RectTransformUtility.RectangleContainsScreenPoint(_gripRt, pos, null)) _dragging = true;
        if (_dragging)
        {
            if (!m.leftButton.isPressed)
            {
                _dragging = false;
                Width.Value = _rt.sizeDelta.x; // saved to the config
                Height.Value = _rt.sizeDelta.y;
            }
            else
            {
                float scale = _canvas != null && _canvas.scaleFactor > 0 ? _canvas.scaleFactor : 1f;
                Vector3 corner = _rt.position; // the pivot: bottom-right, in screen pixels on an overlay canvas
                float w = Mathf.Clamp((corner.x - pos.x) / scale, MinW, MaxW);
                float h = Mathf.Clamp((pos.y - corner.y) / scale, MinH, MaxH);
                _rt.sizeDelta = new Vector2(w, h);
                _dirty = true;
            }
        }
        float wheel = m.scroll.ReadValue().y;
        if (wheel != 0 && RectTransformUtility.RectangleContainsScreenPoint(_rt, pos, null))
        {
            _scroll = Math.Clamp(_scroll + (wheel > 0 ? 3 : -3), 0, Math.Max(0, Lines.Count - 1));
            _dirty = true;
        }
    }

    // ---- Drawing -------------------------------------------------------------------------------------

    private static void Redraw()
    {
        _dirty = false;
        var sb = new StringBuilder();
        int end = Lines.Count - _scroll;
        int start = Math.Max(0, end - 60); // more than fit; the mask cuts the top off
        for (int i = start; i < end; i++) sb.Append(Lines[i]).Append('\n');
        if (_scroll > 0) sb.Append($"<color=#AAAAAA><i>... {_scroll} newer below (scroll down)</i></color>\n");
        _log.text = sb.ToString();
    }

    private static bool Build()
    {
        var root = HudView.Root;
        var font = HudView.Font();
        if (root == null || font == null) return false;
        _canvas = root.GetComponent<Canvas>();

        _go = new GameObject("CarrotCoop Chat");
        _go.transform.SetParent(root, false);
        _rt = _go.AddComponent<RectTransform>();
        _rt.anchorMin = _rt.anchorMax = _rt.pivot = new Vector2(1, 0);
        _rt.anchoredPosition = new Vector2(-Margin, Margin);
        _rt.sizeDelta = new Vector2(Mathf.Clamp(Width.Value, MinW, MaxW), Mathf.Clamp(Height.Value, MinH, MaxH));
        _bg = _go.AddComponent<Image>();
        _bg.color = new Color(0, 0, 0, 0.38f);
        _bg.raycastTarget = false;

        // The conversation: bottom-aligned in a clipped area above the input line.
        var view = new GameObject("View");
        view.transform.SetParent(_go.transform, false);
        var vrt = view.AddComponent<RectTransform>();
        vrt.anchorMin = Vector2.zero;
        vrt.anchorMax = Vector2.one;
        vrt.offsetMin = new Vector2(Pad, InputHeight + Pad * 0.5f);
        vrt.offsetMax = new Vector2(-Pad, -Pad);
        view.AddComponent<RectMask2D>();

        var lg = new GameObject("Log");
        lg.transform.SetParent(view.transform, false);
        _log = lg.AddComponent<TextMeshProUGUI>();
        Style(_log, font, 22);
        _log.alignment = TextAlignmentOptions.BottomLeft;
        _log.overflowMode = TextOverflowModes.Overflow;
        var lrt = _log.rectTransform;
        lrt.anchorMin = Vector2.zero;
        lrt.anchorMax = Vector2.one;
        lrt.offsetMin = lrt.offsetMax = Vector2.zero;

        var ig = new GameObject("Input");
        ig.transform.SetParent(_go.transform, false);
        _input = ig.AddComponent<TextMeshProUGUI>();
        Style(_input, font, 22);
        _input.alignment = TextAlignmentOptions.Left;
        _input.overflowMode = TextOverflowModes.Ellipsis;
        var irt = _input.rectTransform;
        irt.anchorMin = new Vector2(0, 0);
        irt.anchorMax = new Vector2(1, 0);
        irt.pivot = new Vector2(0.5f, 0);
        irt.offsetMin = new Vector2(Pad, 4);
        irt.offsetMax = new Vector2(-Pad, 4 + InputHeight - 4);

        // Resize grip, top-left corner (the window grows up and to the left).
        var gg = new GameObject("Grip");
        gg.transform.SetParent(_go.transform, false);
        _grip = gg.AddComponent<Image>();
        _grip.color = new Color(1f, 0.85f, 0.4f, 0.8f);
        _grip.raycastTarget = false;
        _gripRt = _grip.rectTransform;
        _gripRt.anchorMin = _gripRt.anchorMax = _gripRt.pivot = new Vector2(0, 1);
        _gripRt.anchoredPosition = Vector2.zero;
        _gripRt.sizeDelta = new Vector2(Grip, Grip);
        gg.SetActive(false);

        _typing = false;
        _dirty = true;
        _line = null;
        Plugin.Logger.LogInfo("Chat window ready (bottom-right).");
        return true;
    }

    private static void Style(TextMeshProUGUI t, TMP_FontAsset font, float size)
    {
        t.font = font;
        t.fontSize = size;
        t.richText = true;
        t.raycastTarget = false;
        t.enableWordWrapping = true;
        t.color = Color.white;
        try { t.outlineWidth = 0.18f; t.outlineColor = new Color32(0, 0, 0, 255); } catch { }
    }

    private static string Esc(string s) => s.Replace("<", "<​");
}
