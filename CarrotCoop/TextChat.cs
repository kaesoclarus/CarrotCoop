using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using Key = UnityEngine.InputSystem.Key;

namespace CarrotCoop;

/// <summary>
/// Typed chat. Enter (Network/TextChatKey) opens a line to type in, Enter sends it, Escape cancels. While typing the
/// game's own controls are switched off (so W doesn't walk you forward), and so are CarrotCoop's other keys, and the
/// mouse is free (to resize or scroll the chat window). Messages show in the chat window (bottom-right, always on
/// screen while playing together, see ChatWindow) and over the sender's figure.
/// Typing reads key presses: the layout's own letters, shift for capitals and the usual symbols. The keyboard's text
/// event can't be hooked from here (IL2CPP can't wrap a char delegate), so accents and dead keys don't type.
/// </summary>
internal static class TextChat
{
    private const int MaxChars = 120;
    private const double MinGap = 0.4;   // between two messages of ours
    private const double ShowFor = 12;
    private const string MeColor = "8FD3FF", ThemColor = "FFD966";

    private static Key _key = Key.Enter;
    private static bool _typing, _registered, _stopped;
    private static int _openedFrame = -1, _closedFrame = -1;
    private static readonly StringBuilder Line = new();
    private static readonly List<InputAction> Paused = new();
    private static double _nextSend, _backRepeat;

    private const double RepeatDelay = 0.45, RepeatEvery = 0.05;

    private static readonly Key[] TextKeys = BuildTextKeys();

    private static Key[] BuildTextKeys()
    {
        var l = new List<Key>();
        for (var k = Key.A; k <= Key.Z; k++) l.Add(k);
        for (var k = Key.Digit1; k <= Key.Digit0; k++) l.Add(k);
        for (var k = Key.Numpad0; k <= Key.Numpad9; k++) l.Add(k);
        l.AddRange(new[]
        {
            Key.Space, Key.Backquote, Key.Quote, Key.Semicolon, Key.Comma, Key.Period, Key.Slash, Key.Backslash,
            Key.LeftBracket, Key.RightBracket, Key.Minus, Key.Equals, Key.OEM1, Key.OEM2, Key.OEM3, Key.OEM4, Key.OEM5,
            Key.NumpadDivide, Key.NumpadMultiply, Key.NumpadPlus, Key.NumpadMinus, Key.NumpadPeriod,
        });
        return l.ToArray();
    }

    // A US keyboard's character for each key, plain and with shift (used when the layout's label isn't one character,
    // and for shifted symbols).
    private static readonly Dictionary<Key, (char Plain, char Shifted)> Us = new()
    {
        [Key.Backquote] = ('`', '~'), [Key.Quote] = ('\'', '"'), [Key.Semicolon] = (';', ':'), [Key.Comma] = (',', '<'),
        [Key.Period] = ('.', '>'), [Key.Slash] = ('/', '?'), [Key.Backslash] = ('\\', '|'), [Key.LeftBracket] = ('[', '{'),
        [Key.RightBracket] = (']', '}'), [Key.Minus] = ('-', '_'), [Key.Equals] = ('=', '+'),
        [Key.Digit1] = ('1', '!'), [Key.Digit2] = ('2', '@'), [Key.Digit3] = ('3', '#'), [Key.Digit4] = ('4', '$'),
        [Key.Digit5] = ('5', '%'), [Key.Digit6] = ('6', '^'), [Key.Digit7] = ('7', '&'), [Key.Digit8] = ('8', '*'),
        [Key.Digit9] = ('9', '('), [Key.Digit0] = ('0', ')'),
    };

    private static readonly Dictionary<char, char> UsShift = BuildUsShift();

    private static Dictionary<char, char> BuildUsShift()
    {
        var d = new Dictionary<char, char>();
        foreach (var (plain, shifted) in Us.Values) d[plain] = shifted;
        return d;
    }

    /// <summary>The character a key types on this keyboard (its layout's label), or '\0'.</summary>
    private static char CharOf(Keyboard kb, Key k, bool shift)
    {
        switch (k)
        {
            case Key.Space: return ' ';
            case Key.NumpadDivide: return '/';
            case Key.NumpadMultiply: return '*';
            case Key.NumpadPlus: return '+';
            case Key.NumpadMinus: return '-';
            case Key.NumpadPeriod: return '.';
        }
        if (k >= Key.Numpad0 && k <= Key.Numpad9) return (char)('0' + (k - Key.Numpad0));
        string name = null;
        try { name = kb[k].displayName; } catch { }
        char c;
        if (name != null && name.Length == 1) c = name[0];
        else if (k >= Key.A && k <= Key.Z) c = (char)('a' + (k - Key.A));
        else if (Us.TryGetValue(k, out var us)) c = us.Plain;
        else return '\0';
        if (char.IsLetter(c)) return shift ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c);
        if (shift && UsShift.TryGetValue(c, out var sh)) return sh;
        return c;
    }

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
            try { Close(restoreCursor: false); } catch { } // the game's menu now decides the cursor
            Plugin.Logger.LogInfo("Text chat closed (the game moved on); controls are back.");
        }
        ChatWindow.Watchdog();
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
                ChatWindow.Tick(_typing ? "" : null, connected);
                return;
            }
            if (!connected) { Close(); ChatWindow.Tick(null, false); return; }

            KeepGamePaused();
            FreeCursor();
            bool changed = false;
            if (Time.frameCount != _openedFrame && !kb.ctrlKey.isPressed && !kb.altKey.isPressed)
            {
                bool shift = kb.shiftKey.isPressed;
                foreach (var k in TextKeys)
                {
                    if (!Keys.PressedRaw(kb[k]) || Line.Length >= MaxChars) continue;
                    char c = CharOf(kb, k, shift);
                    if (c >= ' ' && c != '\u007f') { Line.Append(c); changed = true; }
                }
            }
            // Backspace; held down, it repeats.
            var back = kb[Key.Backspace];
            if (Keys.PressedRaw(back)) { _backRepeat = Peer.Now + RepeatDelay; if (Line.Length > 0) { Line.Length--; changed = true; } }
            else if (back.isPressed && Peer.Now >= _backRepeat && Line.Length > 0) { _backRepeat = Peer.Now + RepeatEvery; Line.Length--; changed = true; }
            if (Time.frameCount != _openedFrame)
            {
                if (Keys.PressedRaw(kb[Key.Escape])) { Close(); ChatWindow.Tick(null, true); return; }
                if (Keys.PressedRaw(kb[Key.Enter]) || Keys.PressedRaw(kb[Key.NumpadEnter]) || (_key != Key.Enter && Keys.PressedRaw(kb[_key])))
                {
                    Send(Line.ToString());
                    Close();
                    ChatWindow.Tick(null, true);
                    return;
                }
            }
            ChatWindow.Tick(Line.ToString(), true);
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
        PauseGame();
        _cursorLock = Cursor.lockState;
        _cursorVisible = Cursor.visible;
        FreeCursor();
    }

    private static void Close(bool restoreCursor = true)
    {
        bool was = _typing;
        _typing = false;
        _closedFrame = Time.frameCount;
        Keys.Suppressed = false;
        Line.Clear();
        ResumeGame();
        if (was && restoreCursor && !ChatWindow.Failed)
            try { Cursor.lockState = _cursorLock; Cursor.visible = _cursorVisible; } catch { }
    }

    private static CursorLockMode _cursorLock = CursorLockMode.Locked;
    private static bool _cursorVisible;

    /// <summary>While typing the mouse is free, to resize the chat window and scroll it (the game may lock it again).</summary>
    private static void FreeCursor()
    {
        if (ChatWindow.Failed) return;
        if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
        if (!Cursor.visible) Cursor.visible = true;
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
        if (Peer.Now < _nextSend) { Note("One message at a time, please."); return; }
        _nextSend = Peer.Now + MinGap;
        var t = Encoding.UTF8.GetBytes(text);
        var b = new byte[4 + t.Length];
        BitConverter.TryWriteBytes(b, Channel.Session);
        t.CopyTo(b, 4);
        Channel.Send(MsgType.TextChat, b);
        Show("You", MeColor, text);
    }

    private static void OnText(byte[] p)
    {
        if (p == null || p.Length < 5 || p.Length > 4 + MaxChars * 4) return;
        uint s = BitConverter.ToUInt32(p, 0);
        if (s == Channel.Session) return;
        string text = Clean(Encoding.UTF8.GetString(p, 4, p.Length - 4));
        if (text.Length == 0) return;
        string who = Connection.NameOf(s);
        Show(who, ThemColor, text);
        Ghosts.Say(s, text.Length > 60 ? text.Substring(0, 57) + "..." : text, Emote.None);
    }

    /// <summary>Into the chat window (and the log); in the message list if the window couldn't be built.</summary>
    private static void Show(string who, string color, string text)
    {
        Plugin.Logger.LogInfo($"Chat: {who}: {text}");
        if (ChatWindow.Failed) Hud.Show($"{who}: {text}", seconds: ShowFor);
        else ChatWindow.Add(who, color, text);
    }

    private static void Note(string text)
    {
        if (ChatWindow.Failed) Hud.Show(text, warn: true, seconds: 3);
        else ChatWindow.Note(text);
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

}
