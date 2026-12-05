using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem.Controls;

namespace CarrotCoop;

/// <summary>
/// "Was this key just pressed?", worked out by us from whether it is held. The game's input system may update on
/// physics steps rather than frames, and then wasPressedThisFrame stays true for more than one frame: a menu key would
/// open the menu and close it again straight away. Ask once per frame per key, as our features do.
/// </summary>
internal static class Keys
{
    private sealed class State { public bool Down; public int Frame = -1; public bool Result; }

    private static readonly Dictionary<string, State> States = new();

    /// <summary>While typing in the text chat: CarrotCoop's other keys don't react.</summary>
    public static bool Suppressed;

    public static bool Pressed(ButtonControl c)
    {
        bool r = PressedRaw(c);
        return r && !Suppressed;
    }

    /// <summary>Pressed, even while typing (the text chat's own keys).</summary>
    public static bool PressedRaw(ButtonControl c)
    {
        if (c == null) return false;
        string id = c.path;
        if (!States.TryGetValue(id, out var s)) States[id] = s = new State();
        int frame = Time.frameCount;
        if (s.Frame == frame) return s.Result; // asked twice this frame: same answer
        bool down = c.isPressed;
        s.Result = down && !s.Down;
        s.Down = down;
        s.Frame = frame;
        return s.Result;
    }
}
