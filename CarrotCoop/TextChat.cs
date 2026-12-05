using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using Key = UnityEngine.InputSystem.Key;

namespace CarrotCoop;

/// <summary>
/// Typed chat. Enter (Network/TextChatKey) opens a line to type in, Enter sends it, Escape cancels. While typing the
/// game's own controls are switched off (so W doesn't walk you forward), and so are CarrotCoop's other keys. Messages
/// show in the message list and over the sender's figure; the last few are listed while typing.
/// Text comes from the keyboard's own text input, so any layout and accents work.
/// </summary>
internal static class TextChat
{
    private const int MaxChars = 120;
    private const int HistoryLines = 8;
    private const double MinGap = 0.4;   // between two messages of ours
    private const double ShowFor = 10;

    private static Key _key = Key.Enter;
    private static bool _typing, _registered, _stopped, _sawBackspaceChar;
    private static int _openedFrame = -1, _closedFrame = -1;
    private static readonly StringBuilder Line = new();
    private static readonly List<char> Typed = new();
    private static readonly object TypedLock = new();
    private static readonly List<(string Who, string Text, bool Me)> History = new();
    private static readonly List<InputAction> Paused = new();
    private static double _nextSend, _nextDraw;
    private static string _drawn;
    private static Keyboard _hooked;
    private static Il2CppSystem.Action<char> _onText;

    private static ReliableChannel Channel => Plugin.Reliable;

    /// <summary>True while the chat line is open: other keys (ours and the game's) are off.</summary>
    public static bool Typing => _typing;

    public static void SetKey(string s)
    {
        if (Enum.TryParse<Key>(s?.Trim(), true, out var k) && k != Key.None) _key = k;
        else Plugin.Logger.LogWarning($"TextChatKey '{s}' isn't a key name; using Enter.");
    }

    public static void Register(ReliableChannel ch)
    {
        ch.On(MsgType.TextChat, OnText);
        _registered = true;
    }

    // ---- Per frame -----------------------------------------------------------------------------------

    private static int _lastTick = -1;

    /// <summary>From the game's own update (runs even with no player): if typing stopped being ticked (the world
    /// unloaded, the player went), give the game its controls back.</summary>
    public static void Watchdog()
    {
        if (_typing && Time.frameCount - _lastTick > 2)
        {
            try { Close(); } catch { }
            Plugin.Logger.LogInfo("Text chat closed (the game moved on); controls are back.");
        }
    }

    public static void Tick(bool otherPanelOpen)
    {
        if (_stopped || !_registered) return;
        _lastTick = Time.frameCount;
        try
        {
            var kb = Keyboard.current;
            if (kb == null) { if (_typing) Close(); return; }
            bool connected = Plugin.Net.Mode == NetMode.Echo || (Plugin.Net.Mode is NetMode.Host or NetMode.Join && Plugin.Net.Links.Count > 0);
            if (!_typing)
            {
                // Not the frame we just closed on (that Enter sent the line), and not over another CarrotCoop list.
                if (connected && !otherPanelOpen && Time.frameCount != _closedFrame && Keys.PressedRaw(kb[_key])) Open(kb);
                return;
            }
            if (!connected) { Close(); return; }

            KeepGamePaused();
            bool changed = false;
            lock (TypedLock)
            {
                foreach (var c in Typed)
                {
                    if (c == '\b') { _sawBackspaceChar = true; if (Line.Length > 0) Line.Length--; changed = true; }
                    else if (c >= ' ' && c != '\u007f' && Line.Length < MaxChars) { Line.Append(c); changed = true; }
                }
                Typed.Clear();
            }
            if (!_sawBackspaceChar && Keys.PressedRaw(kb[Key.Backspace]) && Line.Length > 0) { Line.Length--; changed = true; }
            if (Time.frameCount != _openedFrame)
            {
                if (Keys.PressedRaw(kb[Key.Escape])) { Close(); return; }
                if (Keys.PressedRaw(kb[Key.Enter]) || Keys.PressedRaw(kb[Key.NumpadEnter]) || (_key != Key.Enter && Keys.PressedRaw(kb[_key])))
                {
                    Send(Line.ToString());
                    Close();
                    return;
                }
            }
            if (changed) _nextDraw = 0;
            if (Peer.Now >= _nextDraw) { _nextDraw = Peer.Now + 0.25; Draw(); } // the cursor blinks
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError($"Text chat stopped: {e}");
            try { Close(); } catch { }
            _stopped = true;
        }
    }

    private static void Open(Keyboard kb)
    {
        _typing = true;
        Keys.Suppressed = true;
        _openedFrame = Time.frameCount;
        Line.Clear();
        lock (TypedLock) Typed.Clear();
        if (_hooked == null || _hooked.Pointer != kb.Pointer)
        {
            Unhook();
            _onText ??= (Il2CppSystem.Action<char>)new Action<char>(c => { lock (TypedLock) if (Typed.Count < 256) Typed.Add(c); });
            kb.add_onTextInput(_onText);
            _hooked = kb;
        }
        PauseGame();
        _nextDraw = 0;
    }

    private static void Close()
    {
        _typing = false;
        _closedFrame = Time.frameCount;
        Keys.Suppressed = false;
        Line.Clear();
        ResumeGame();
        _drawn = null;
        HudView.SetPanel("");
    }

    private static void Unhook()
    {
        if (_hooked != null && _onText != null)
            try { if (!_hooked.WasCollected) _hooked.remove_onTextInput(_onText); } catch { }
        _hooked = null;
    }

    // ---- The game's controls ---------------------------------------------------------------------------

    /// <summary>Switch off every input action the game has on (walking, tools, menus), to switch them on again later.</summary>
    private static void PauseGame()
    {
        Paused.Clear();
        KeepGamePaused();
    }

    /// <summary>The game may switch some on again (a menu opening): off with them too.</summary>
    private static void KeepGamePaused()
    {
        var on = InputSystem.ListEnabledActions();
        if (on == null) return;
        for (int i = 0; i < on.Count; i++)
        {
            var a = on[i];
            if (a == null) continue;
            a.Disable();
            Paused.Add(a);
        }
    }

    private static void ResumeGame()
    {
        foreach (var a in Paused)
            try { if (a != null && !a.WasCollected) a.Enable(); } catch { }
        Paused.Clear();
    }

    // ---- Messages --------------------------------------------------------------------------------------

    private static void Send(string text)
    {
        text = Clean(text);
        if (text.Length == 0) return;
        if (Peer.Now < _nextSend) { Hud.Show("Chat: one message at a time, please.", warn: true, seconds: 3); return; }
        _nextSend = Peer.Now + MinGap;
        var t = Encoding.UTF8.GetBytes(text);
        var b = new byte[4 + t.Length];
        BitConverter.TryWriteBytes(b, Channel.Session);
        t.CopyTo(b, 4);
        Channel.Send(MsgType.TextChat, b);
        Remember("You", text, true);
        Hud.Show($"You: {text}", seconds: ShowFor);
    }

    private static void OnText(byte[] p)
    {
        if (p == null || p.Length < 5 || p.Length > 4 + MaxChars * 4) return;
        uint s = BitConverter.ToUInt32(p, 0);
        if (s == Channel.Session) return;
        string text = Clean(Encoding.UTF8.GetString(p, 4, p.Length - 4));
        if (text.Length == 0) return;
        string who = Connection.NameOf(s);
        Remember(who, text, false);
        Hud.Show($"{who}: {text}", seconds: ShowFor);
        Ghosts.Say(s, text.Length > 60 ? text.Substring(0, 57) + "..." : text, Emote.None);
        if (_typing) _nextDraw = 0;
    }

    /// <summary>One line, no control characters, no rich-text tags taking effect, not too long.</summary>
    private static string Clean(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(Math.Min(s.Length, MaxChars));
        foreach (var c in s)
        {
            if (sb.Length >= MaxChars) break;
            if (c < ' ' || c == '\u007f') continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static void Remember(string who, string text, bool me)
    {
        History.Add((who, text, me));
        if (History.Count > HistoryLines) History.RemoveAt(0);
    }

    // ---- Drawing ---------------------------------------------------------------------------------------

    private static void Draw()
    {
        if (!HudView.Ready) return;
        var sb = new StringBuilder();
        void Row(string s, string color) =>
            sb.Append($"<mark=#000000C0 padding=\"14,14,5,5\"><color=#{color}>{s.Replace("<", "<​")}</color></mark>\n");
        Row("Chat", "9BE37B");
        foreach (var (who, text, me) in History) Row($"{who}: {text}", me ? "BFD7FF" : "FFFFFF");
        bool cursor = (int)(Peer.Now * 2) % 2 == 0;
        Row($"> {Line}{(cursor ? "|" : " ")}", "FFD966");
        Row($"Enter sends, Escape cancels.  {Line.Length}/{MaxChars}", "AAAAAA");
        var s = sb.ToString();
        if (s == _drawn) return;
        _drawn = s;
        HudView.SetPanel(s);
    }
}
