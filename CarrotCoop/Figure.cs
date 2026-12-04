using System;
using System.Collections.Generic;
using QuadrillionCarrots;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

internal enum Emote : byte { None = 0, Wave = 1, Cheer = 2, Point = 3, Dance = 4, Nod = 5 }

/// <summary>The body a player picks for the others to see (Network/PlayerModel, or the player list).</summary>
internal enum Model : byte { Farmer = 0, Rabbit = 1, Snowman = 2, Carrot = 3 }

/// <summary>
/// What a player is doing right now (sent with every position update): with their tool, and with their body.
/// Mods before 0.15 only send the first two.
/// </summary>
[Flags]
internal enum ToolAction : byte { None = 0, Using = 1, Fired = 2, Crouched = 4, Sprinting = 8, Airborne = 16 }

/// <summary>
/// Another player's body, put together from simple shapes (none of the game's own characters), in the player's colour:
/// a farmer, a rabbit, a snowman or a giant carrot. Walks, looks around, waves, holds a copy of the tool the player has
/// selected, and uses it when they do: pulls with both hands, stabs with the fork, sweeps the rake, holds the vacuum
/// steady, kicks back when something is fired.
/// </summary>
internal sealed class Figure
{
    private const float ToolSize = 0.75f;
    private const double EmoteSeconds = 2.5;

    private readonly Transform _root;
    private readonly Color _color;
    public Model Model { get; }
    private Transform _body, _legL, _legR, _armL, _armR;
    public Transform Head { get; private set; }
    private float _handY = 0.62f;   // how far down the arm the hand is
    private float _spread = 6f;     // arms held out this far from the sides
    private float _pitchScale = 1f; // how much the head follows the look up and down
    private Transform[] _pupils;    // eyes painted on the body (the carrot): these look up and down instead of the head
    private bool _hops, _waddles;
    private float _legLen;          // hip to sole (0 = no legs: crouching squashes instead)
    private float _crouch, _sprint, _air;

    private GameObject _tool;
    private ToolType _toolType = ToolType.Hands;
    private double _toolRetry;
    private float _stride, _moving;
    private float _use, _usePhase, _recoil;
    private bool _wasFired;
    private Emote _emote;
    private double _emoteStart;

    public Figure(Transform root, Color color, Model model)
    {
        _root = root;
        _color = color;
        Model = model;
        _body = Pivot(_root, Vector3.zero);
        switch (model)
        {
            case Model.Rabbit: BuildRabbit(); break;
            case Model.Snowman: BuildSnowman(); break;
            case Model.Carrot: BuildCarrot(); break;
            default: BuildFarmer(); break;
        }
    }

    /// <summary>Draw only the legs (and what's on them): our own body under the first-person camera.</summary>
    public void LegsOnly()
    {
        foreach (var r in _body.GetComponentsInChildren<Renderer>(true))
        {
            var t = r.transform;
            if (t.IsChildOf(_legL) || t.IsChildOf(_legR)) continue;
            r.enabled = false;
        }
    }

    /// <summary>Take the body away (to build a different one).</summary>
    public void Destroy()
    {
        if (_body != null && !_body.WasCollected && _body) Object.Destroy(_body.gameObject);
        _body = null;
        _tool = null;
    }

    private static readonly Color Skin = new(0.95f, 0.78f, 0.62f), Coal = new(0.1f, 0.1f, 0.12f);

    private void BuildFarmer()
    {
        var dark = new Color(0.22f, 0.25f, 0.35f);
        var straw = new Color(0.93f, 0.82f, 0.45f);

        Shape(PrimitiveType.Capsule, _body, new Vector3(0, 1.05f, 0), new Vector3(0.46f, 0.36f, 0.32f), _color);      // shirt
        Shape(PrimitiveType.Cube, _body, new Vector3(0, 0.82f, 0), new Vector3(0.36f, 0.18f, 0.26f), dark);           // trousers
        _legLen = 0.8f;
        _legL = Limb(_body, new Vector3(-0.12f, 0.8f, 0), 0.4f, 0.15f, dark);
        _legR = Limb(_body, new Vector3(0.12f, 0.8f, 0), 0.4f, 0.15f, dark);
        _armL = Limb(_body, new Vector3(-0.31f, 1.3f, 0), 0.3f, 0.12f, _color);
        _armR = Limb(_body, new Vector3(0.31f, 1.3f, 0), 0.3f, 0.12f, _color);
        Shape(PrimitiveType.Sphere, _armL, new Vector3(0, -0.62f, 0), Vector3.one * 0.14f, Skin);
        Shape(PrimitiveType.Sphere, _armR, new Vector3(0, -0.62f, 0), Vector3.one * 0.14f, Skin);

        Head = Pivot(_body, new Vector3(0, 1.45f, 0));
        Shape(PrimitiveType.Sphere, Head, new Vector3(0, 0.17f, 0), Vector3.one * 0.38f, Skin);
        Shape(PrimitiveType.Sphere, Head, new Vector3(-0.08f, 0.2f, 0.165f), Vector3.one * 0.05f, Color.black);
        Shape(PrimitiveType.Sphere, Head, new Vector3(0.08f, 0.2f, 0.165f), Vector3.one * 0.05f, Color.black);
        Shape(PrimitiveType.Sphere, Head, new Vector3(0, 0.13f, 0.19f), Vector3.one * 0.08f, new Color(1f, 0.6f, 0.4f));
        Shape(PrimitiveType.Cylinder, Head, new Vector3(0, 0.3f, 0), new Vector3(0.62f, 0.015f, 0.62f), straw);       // hat
        Shape(PrimitiveType.Cylinder, Head, new Vector3(0, 0.37f, 0), new Vector3(0.34f, 0.07f, 0.34f), straw);
        Shape(PrimitiveType.Cylinder, Head, new Vector3(0, 0.325f, 0), new Vector3(0.355f, 0.02f, 0.355f), _color);   // band
    }

    /// <summary>A rabbit: soft grey fur, ears lined and scarf in the player's colour. Hops instead of walking.</summary>
    private void BuildRabbit()
    {
        var fur = new Color(0.86f, 0.84f, 0.8f);
        var belly = new Color(0.98f, 0.96f, 0.93f);
        var pink = new Color(1f, 0.62f, 0.68f);
        _hops = true;
        _handY = 0.46f;
        _spread = 10f;

        Shape(PrimitiveType.Capsule, _body, new Vector3(0, 0.78f, 0), new Vector3(0.52f, 0.38f, 0.44f), fur);
        Shape(PrimitiveType.Sphere, _body, new Vector3(0, 0.74f, 0.12f), new Vector3(0.36f, 0.44f, 0.24f), belly);
        Shape(PrimitiveType.Sphere, _body, new Vector3(0, 0.6f, -0.24f), Vector3.one * 0.2f, belly);                  // tail
        Shape(PrimitiveType.Cylinder, _body, new Vector3(0, 1.1f, 0), new Vector3(0.38f, 0.045f, 0.38f), _color);     // scarf
        Shape(PrimitiveType.Cube, _body, new Vector3(0.1f, 0.98f, 0.17f), new Vector3(0.09f, 0.22f, 0.03f), _color);
        _legLen = 0.45f;
        _legL = Limb(_body, new Vector3(-0.14f, 0.45f, 0), 0.2f, 0.17f, fur);
        _legR = Limb(_body, new Vector3(0.14f, 0.45f, 0), 0.2f, 0.17f, fur);
        Shape(PrimitiveType.Sphere, _legL, new Vector3(0, -0.41f, 0.09f), new Vector3(0.15f, 0.08f, 0.28f), fur);    // big feet
        Shape(PrimitiveType.Sphere, _legR, new Vector3(0, -0.41f, 0.09f), new Vector3(0.15f, 0.08f, 0.28f), fur);
        _armL = Limb(_body, new Vector3(-0.25f, 1.0f, 0), 0.22f, 0.11f, fur);
        _armR = Limb(_body, new Vector3(0.25f, 1.0f, 0), 0.22f, 0.11f, fur);
        Shape(PrimitiveType.Sphere, _armL, new Vector3(0, -0.46f, 0), Vector3.one * 0.12f, belly);
        Shape(PrimitiveType.Sphere, _armR, new Vector3(0, -0.46f, 0), Vector3.one * 0.12f, belly);

        Head = Pivot(_body, new Vector3(0, 1.15f, 0));
        Shape(PrimitiveType.Sphere, Head, new Vector3(0, 0.17f, 0), new Vector3(0.42f, 0.38f, 0.4f), fur);
        Shape(PrimitiveType.Sphere, Head, new Vector3(0, 0.1f, 0.13f), new Vector3(0.24f, 0.16f, 0.16f), belly);     // muzzle
        Shape(PrimitiveType.Sphere, Head, new Vector3(-0.09f, 0.23f, 0.17f), Vector3.one * 0.065f, Color.black);
        Shape(PrimitiveType.Sphere, Head, new Vector3(0.09f, 0.23f, 0.17f), Vector3.one * 0.065f, Color.black);
        Shape(PrimitiveType.Sphere, Head, new Vector3(0, 0.15f, 0.21f), new Vector3(0.07f, 0.05f, 0.05f), pink);      // nose
        Shape(PrimitiveType.Cube, Head, new Vector3(0, 0.05f, 0.2f), new Vector3(0.07f, 0.06f, 0.02f), Color.white);  // teeth
        foreach (float side in new[] { -1f, 1f })
        {
            var ear = Pivot(Head, new Vector3(side * 0.09f, 0.32f, -0.02f));
            ear.localRotation = Quaternion.Euler(-8f, 0, -side * 12f);
            Shape(PrimitiveType.Capsule, ear, new Vector3(0, 0.22f, 0), new Vector3(0.11f, 0.24f, 0.06f), fur);
            Shape(PrimitiveType.Capsule, ear, new Vector3(0, 0.22f, 0.022f), new Vector3(0.065f, 0.18f, 0.03f), _color);
        }
    }

    /// <summary>A snowman: three snowballs, coal eyes and buttons, a carrot nose, stick arms, top hat and scarf in the player's colour. Waddles.</summary>
    private void BuildSnowman()
    {
        var snow = new Color(0.96f, 0.97f, 1f);
        var stick = new Color(0.42f, 0.28f, 0.15f);
        var carrot = new Color(1f, 0.5f, 0.1f);
        _waddles = true;
        _handY = 0.58f;
        _spread = 55f;

        Shape(PrimitiveType.Sphere, _body, new Vector3(0, 0.42f, 0), Vector3.one * 0.84f, snow);
        Shape(PrimitiveType.Sphere, _body, new Vector3(0, 1.0f, 0), Vector3.one * 0.62f, snow);
        Shape(PrimitiveType.Sphere, _body, new Vector3(0, 1.1f, 0.29f), Vector3.one * 0.06f, Coal);
        Shape(PrimitiveType.Sphere, _body, new Vector3(0, 0.94f, 0.305f), Vector3.one * 0.06f, Coal);
        Shape(PrimitiveType.Sphere, _body, new Vector3(0, 0.6f, 0.4f), Vector3.one * 0.07f, Coal);
        Shape(PrimitiveType.Cylinder, _body, new Vector3(0, 1.28f, 0), new Vector3(0.46f, 0.05f, 0.46f), _color);     // scarf
        Shape(PrimitiveType.Cube, _body, new Vector3(0.12f, 1.12f, 0.2f), new Vector3(0.1f, 0.28f, 0.03f), _color);
        _legL = Pivot(_body, new Vector3(-0.1f, 0.4f, 0)); // rolls along: no legs to swing
        _legR = Pivot(_body, new Vector3(0.1f, 0.4f, 0));
        _armL = Limb(_body, new Vector3(-0.26f, 1.1f, 0), 0.3f, 0.05f, stick);
        _armR = Limb(_body, new Vector3(0.26f, 1.1f, 0), 0.3f, 0.05f, stick);
        foreach (var arm in new[] { _armL, _armR })
        {
            var twig = Pivot(arm, new Vector3(0, -0.45f, 0));
            twig.localRotation = Quaternion.Euler(0, 0, 35f);
            Shape(PrimitiveType.Capsule, twig, new Vector3(0, -0.08f, 0), new Vector3(0.035f, 0.08f, 0.035f), stick);
        }

        Head = Pivot(_body, new Vector3(0, 1.3f, 0));
        Shape(PrimitiveType.Sphere, Head, new Vector3(0, 0.2f, 0), Vector3.one * 0.44f, snow);
        Shape(PrimitiveType.Sphere, Head, new Vector3(-0.08f, 0.27f, 0.19f), Vector3.one * 0.06f, Coal);
        Shape(PrimitiveType.Sphere, Head, new Vector3(0.08f, 0.27f, 0.19f), Vector3.one * 0.06f, Coal);
        var nose = Pivot(Head, new Vector3(0, 0.2f, 0.2f));
        nose.localRotation = Quaternion.Euler(90f, 0, 0);
        Shape(PrimitiveType.Cylinder, nose, new Vector3(0, 0.1f, 0), new Vector3(0.07f, 0.1f, 0.07f), carrot);
        Shape(PrimitiveType.Sphere, nose, new Vector3(0, 0.2f, 0), Vector3.one * 0.05f, carrot);
        for (int i = -2; i <= 2; i++)
            Shape(PrimitiveType.Sphere, Head, new Vector3(i * 0.045f, 0.11f + Mathf.Abs(i) * 0.015f, 0.2f), Vector3.one * 0.035f, Coal); // smile
        Shape(PrimitiveType.Cylinder, Head, new Vector3(0, 0.4f, 0), new Vector3(0.48f, 0.015f, 0.48f), Coal);       // top hat
        Shape(PrimitiveType.Cylinder, Head, new Vector3(0, 0.56f, 0), new Vector3(0.3f, 0.16f, 0.3f), Coal);
        Shape(PrimitiveType.Cylinder, Head, new Vector3(0, 0.45f, 0), new Vector3(0.31f, 0.035f, 0.31f), _color);
    }

    /// <summary>A giant carrot on little legs, with a leafy top, big eyes, white gloves and a belt in the player's colour.</summary>
    private void BuildCarrot()
    {
        var orange = new Color(1f, 0.52f, 0.12f);
        var ridge = new Color(0.88f, 0.42f, 0.08f);
        var leaf = new Color(0.3f, 0.7f, 0.25f);
        var glove = new Color(0.97f, 0.97f, 0.97f);
        _handY = 0.52f;
        _spread = 15f;
        // The face is on the body itself, so it can't tip with the look (it sank into the carrot or stood off it):
        // the eyes look up and down instead.
        _pitchScale = 0f;

        Shape(PrimitiveType.Capsule, _body, new Vector3(0, 1.1f, 0), new Vector3(0.62f, 0.55f, 0.62f), orange);
        Shape(PrimitiveType.Capsule, _body, new Vector3(0, 0.62f, 0), new Vector3(0.42f, 0.25f, 0.42f), orange);
        Shape(PrimitiveType.Cylinder, _body, new Vector3(0, 0.85f, 0), new Vector3(0.58f, 0.012f, 0.58f), ridge);
        Shape(PrimitiveType.Cylinder, _body, new Vector3(0, 0.62f, 0), new Vector3(0.43f, 0.012f, 0.43f), ridge);
        Shape(PrimitiveType.Cylinder, _body, new Vector3(0, 1.05f, 0), new Vector3(0.64f, 0.05f, 0.64f), _color);     // belt
        _legLen = 0.5f;
        _legL = Limb(_body, new Vector3(-0.12f, 0.5f, 0), 0.22f, 0.1f, orange);
        _legR = Limb(_body, new Vector3(0.12f, 0.5f, 0), 0.22f, 0.1f, orange);
        Shape(PrimitiveType.Sphere, _legL, new Vector3(0, -0.44f, 0.05f), new Vector3(0.14f, 0.08f, 0.22f), leaf);
        Shape(PrimitiveType.Sphere, _legR, new Vector3(0, -0.44f, 0.05f), new Vector3(0.14f, 0.08f, 0.22f), leaf);
        _armL = Limb(_body, new Vector3(-0.32f, 1.25f, 0), 0.25f, 0.08f, orange);
        _armR = Limb(_body, new Vector3(0.32f, 1.25f, 0), 0.25f, 0.08f, orange);
        Shape(PrimitiveType.Sphere, _armL, new Vector3(0, -0.52f, 0), Vector3.one * 0.13f, glove);
        Shape(PrimitiveType.Sphere, _armR, new Vector3(0, -0.52f, 0), Vector3.one * 0.13f, glove);

        Head = Pivot(_body, new Vector3(0, 1.34f, 0));
        const float r = 0.31f; // the body's radius here: the face sits on its surface
        _pupils = new Transform[2];
        for (int e = 0; e < 2; e++)
        {
            float x = e == 0 ? -0.1f : 0.1f, z = Mathf.Sqrt(r * r - x * x);
            Shape(PrimitiveType.Sphere, Head, new Vector3(x, 0.08f, z - 0.02f), Vector3.one * 0.11f, Color.white);
            _pupils[e] = Pivot(Head, new Vector3(x, 0.08f, z - 0.02f));
            Shape(PrimitiveType.Sphere, _pupils[e], new Vector3(0, 0, 0.04f), Vector3.one * 0.05f, Color.black);
        }
        for (int i = -3; i <= 3; i++) // smile: dots along a curve, each on the surface
        {
            float x = i * 0.026f, z = Mathf.Sqrt(r * r - x * x);
            Shape(PrimitiveType.Sphere, Head, new Vector3(x, -0.08f + x * x * 4f, z), new Vector3(0.034f, 0.026f, 0.03f), Coal);
        }
        for (int i = 0; i < 5; i++)
        {
            var stem = Pivot(Head, new Vector3(0, 0.29f, 0));
            stem.localRotation = Quaternion.Euler(i == 0 ? 0 : 28f, i * 90f, 0);
            Shape(PrimitiveType.Capsule, stem, new Vector3(0, 0.2f, 0), new Vector3(0.09f, 0.2f, 0.05f), leaf);
        }
    }

    private static Transform Pivot(Transform parent, Vector3 at)
    {
        var t = new GameObject("Pivot").transform;
        t.SetParent(parent, false);
        t.localPosition = at;
        return t;
    }

    private static void Shape(PrimitiveType type, Transform parent, Vector3 at, Vector3 scale, Color color) =>
        Ghost.Tint(Ghost.Part(type, parent, at, scale), color);

    /// <summary>Hangs down from its pivot, so turning the pivot swings it.</summary>
    private static Transform Limb(Transform parent, Vector3 at, float halfLength, float width, Color color)
    {
        var p = Pivot(parent, at);
        Shape(PrimitiveType.Capsule, p, new Vector3(0, -halfLength, 0), new Vector3(width, halfLength, width), color);
        return p;
    }

    /// <summary>What our own body is doing, for the others' copies of it (ToolAction body flags).</summary>
    public static byte BodyFlags(PlayerCharacter p)
    {
        byte a = 0;
        try
        {
            if (p.IsCrouched()) a |= (byte)ToolAction.Crouched;
            if (p.IsSprinting()) a |= (byte)ToolAction.Sprinting;
            if (!p.IsGrounded() && !p.IsSwimming()) a |= (byte)ToolAction.Airborne;
        }
        catch { }
        return a;
    }

    public void Play(Emote e)
    {
        _emote = e;
        _emoteStart = Peer.Now;
    }

    /// <param name="speed">metres per second over the ground</param>
    /// <param name="action">what they're doing with the tool (ToolAction flags)</param>
    public void Update(float speed, float pitch, ToolType tool, byte action)
    {
        if (_body == null) return;
        float dt = Time.deltaTime;
        float ease = 1f - Mathf.Exp(-10f * dt);
        _crouch = Mathf.Lerp(_crouch, (action & (byte)ToolAction.Crouched) != 0 ? 1f : 0f, ease);
        _sprint = Mathf.Lerp(_sprint, (action & (byte)ToolAction.Sprinting) != 0 && speed > 1f ? 1f : 0f, ease);
        _air = Mathf.Lerp(_air, (action & (byte)ToolAction.Airborne) != 0 ? 1f : 0f, 1f - Mathf.Exp(-14f * dt));
        _moving = Mathf.Lerp(_moving, Mathf.Clamp01(speed / 3f), ease);
        // Steps: longer and quicker when running, short and shuffling when crouched. The legs don't swing in the air.
        float strideLen = Mathf.Lerp(1f, 0.7f, _crouch);
        _stride += Mathf.Min(speed, 12f) * 2.4f / strideLen * dt * (1f - _air * 0.8f);
        float reach = Mathf.Lerp(Mathf.Lerp(38f, 55f, _sprint), 22f, _crouch) * (1f - _air);
        float swing = Mathf.Sin(_stride) * reach * _moving;
        float bob, roll = 0;
        if (_hops)
        {
            float hop = Mathf.Sin(_stride * 0.5f);
            bob = Mathf.Abs(hop) * Mathf.Lerp(0.22f, 0.32f, _sprint) * (1f - _crouch * 0.6f) * _moving;
            _legL.localRotation = _legR.localRotation = Quaternion.Euler(-Mathf.Abs(hop) * 35f * _moving, 0, 0);
        }
        else
        {
            // Up on each step (twice a stride), more so running.
            bob = Mathf.Abs(Mathf.Cos(_stride)) * Mathf.Lerp(0.045f, 0.09f, _sprint) * (1f - _crouch * 0.5f) * _moving;
            _legL.localRotation = Quaternion.Euler(swing, 0, 0);
            _legR.localRotation = Quaternion.Euler(-swing, 0, 0);
        }
        if (_waddles) roll = Mathf.Sin(_stride) * 8f * _moving;
        // Swaying from side to side with each step.
        roll += Mathf.Sin(_stride) * 3f * _moving * (1f - _crouch * 0.5f);

        // Crouched: knees forward and the body down, so the feet stay on the ground; leaning forward over them.
        // (A body without legs squashes down instead.) In the air the legs tuck up.
        float drop = 0, squash = 1f;
        float bend = Mathf.Max(_crouch * 55f, _air * 40f);
        if (_legLen > 0)
        {
            if (bend > 0.1f)
            {
                var knees = Quaternion.Euler(-bend, 0, 0);
                _legL.localRotation = knees * _legL.localRotation;
                _legR.localRotation = knees * _legR.localRotation;
            }
            drop = _legLen * (1f - Mathf.Cos(_crouch * 55f * Mathf.Deg2Rad));
        }
        else squash = 1f - 0.22f * _crouch;
        float forward = _crouch * 16f + _sprint * 10f * _moving;

        // Using the tool: eased in and out, so a quick tap still shows.
        bool using_ = (action & (byte)ToolAction.Using) != 0;
        _use = Mathf.MoveTowards(_use, using_ ? 1f : 0f, dt * 8f);
        _usePhase += dt;
        bool fired = (action & (byte)ToolAction.Fired) != 0;
        if (fired && !_wasFired) _recoil = 1f;
        _wasFired = fired;
        _recoil = Mathf.MoveTowards(_recoil, 0f, dt * 4f);

        bool holding = _tool != null;
        // Arms swing against the legs (bent and pumping when running; out for balance in the air).
        float armSwing = Mathf.Lerp(0.8f, 1.3f, _sprint);
        float armBend = -_sprint * 25f * _moving - _crouch * 20f;
        float armOut = _air * 30f;
        var armL = Quaternion.Euler(-swing * armSwing + armBend, 0, -_spread - armOut);
        // With a tool in hand the right arm holds it up front and follows the look.
        var armR = holding ? Quaternion.Euler(-55f + pitch * 0.6f + swing * 0.1f, 0, 4) : Quaternion.Euler(swing * armSwing + armBend, 0, _spread + armOut);
        float lean = 0, turn = 0, nod = 0;

        if (_use > 0.001f)
        {
            float u = _use, t = _usePhase;
            Quaternion useL = armL, useR = armR;
            switch (tool)
            {
                case ToolType.Hands:
                {
                    // Both hands down on the carrot, tugging back.
                    float tug = Mathf.Sin(t * 14f);
                    useL = Quaternion.Euler(-70f + pitch * 0.4f + tug * 12f, 0, -8f);
                    useR = Quaternion.Euler(-70f + pitch * 0.4f + tug * 12f, 0, 8f);
                    lean = (-6f - tug * 5f) * u;
                    break;
                }
                case ToolType.Fork:
                {
                    // Stabbing down into the ground, again and again.
                    float stab = 0.5f + 0.5f * Mathf.Sin(t * 9f);
                    useR = Quaternion.Euler(-30f + pitch * 0.5f - stab * 40f, 0, 4f);
                    useL = Quaternion.Euler(-40f + pitch * 0.3f - stab * 25f, 0, -18f);
                    lean = stab * 8f * u;
                    break;
                }
                case ToolType.Rake:
                {
                    // Sweeping side to side.
                    float sweep = Mathf.Sin(t * 6f);
                    useR = Quaternion.Euler(-45f + pitch * 0.4f, sweep * 30f, 4f);
                    useL = Quaternion.Euler(-40f + pitch * 0.3f, sweep * 30f, -16f);
                    turn = sweep * 15f * u;
                    break;
                }
                case ToolType.Vacuum:
                {
                    // Held steady on the aim, shaking a little with the suction.
                    useR = Quaternion.Euler(-58f + pitch * 0.6f + Mathf.Sin(t * 41f) * 2f, Mathf.Sin(t * 33f) * 2f, 4f);
                    useL = Quaternion.Euler(-45f + pitch * 0.4f, 0, -24f);
                    break;
                }
                default:
                    useR = Quaternion.Euler(-60f + pitch * 0.6f + Mathf.Sin(t * 30f) * 1.5f, 0, 4f);
                    useL = Quaternion.Euler(-40f + pitch * 0.3f, 0, -22f);
                    break;
            }
            armL = Quaternion.Slerp(armL, useL, u);
            armR = Quaternion.Slerp(armR, useR, u);
        }
        if (_recoil > 0.001f)
        {
            float k = _recoil * _recoil;
            armR *= Quaternion.Euler(-30f * k, 0, 0);
            lean -= 7f * k;
        }

        double et = Peer.Now - _emoteStart;
        if (_emote != Emote.None && et < EmoteSeconds)
        {
            float w = Mathf.Sin((float)et * 12f);
            switch (_emote)
            {
                case Emote.Wave: armL = Quaternion.Euler(0, 0, -150 + w * 20); break;
                case Emote.Cheer: armL = Quaternion.Euler(0, 0, -160 + w * 8); armR = Quaternion.Euler(0, 0, 160 - w * 8); bob += Mathf.Abs(Mathf.Sin((float)et * 7f)) * 0.2f; break;
                case Emote.Point: armL = Quaternion.Euler(-90 + pitch, 0, -4); break;
                case Emote.Dance: armL = Quaternion.Euler(w * 60, 0, -60); armR = Quaternion.Euler(-w * 60, 0, 60); turn = Mathf.Sin((float)et * 5f) * 40f; bob += Mathf.Abs(w) * 0.08f; break;
                case Emote.Nod: nod = Mathf.Sin((float)et * 8f) * 18f; break;
            }
        }
        else _emote = Emote.None;

        _armL.localRotation = armL;
        _armR.localRotation = armR;
        _body.localPosition = new Vector3(0, bob - drop, 0);
        _body.localRotation = Quaternion.Euler(lean + forward, turn, roll);
        _body.localScale = new Vector3(1f + (1f - squash) * 0.5f, squash, 1f + (1f - squash) * 0.5f);
        if (_pupils != null)
        {
            // Pupils roll around the eyeball to look up and down (and nod).
            var look = Quaternion.Euler(Mathf.Clamp(pitch, -60, 60) * 0.6f + nod * 1.5f, 0, 0);
            foreach (var p in _pupils) p.localRotation = look;
            Head.localRotation = Quaternion.identity;
        }
        else Head.localRotation = Quaternion.Euler(Mathf.Clamp(pitch * _pitchScale, -60, 60) + nod, 0, 0);
        if (tool != _toolType || (_tool == null && tool != ToolType.Hands && Peer.Now >= _toolRetry)) SetTool(tool);
    }

    // ---- The tool in hand ------------------------------------------------------------------------------

    /// <summary>
    /// A still copy of what our own game shows for that tool: just its meshes, none of its behaviour. Sized to fit the
    /// hand, whatever size the original is.
    /// </summary>
    private void SetTool(ToolType type)
    {
        _toolType = type;
        _toolRetry = Peer.Now + 5;
        if (_tool != null && !_tool.WasCollected && _tool) Object.Destroy(_tool);
        _tool = null;
        if (type == ToolType.Hands) return;
        var source = Unlocks.ToolOf(type);
        if (source == null) return;
        try
        {
            var root = new GameObject("Tool");
            var from = source.transform.worldToLocalMatrix;
            var bounds = new Bounds();
            bool any = false;
            foreach (var mf in source.GetComponentsInChildren<MeshFilter>(true))
            {
                var r = mf.GetComponent<MeshRenderer>();
                if (r != null) Copy(mf.sharedMesh, r, mf.transform);
            }
            foreach (var s in source.GetComponentsInChildren<SkinnedMeshRenderer>(true)) Copy(s.sharedMesh, s, s.transform);

            void Copy(Mesh mesh, Renderer r, Transform at)
            {
                // First-person arms belong to the player, not the tool.
                var n = at.name.ToLowerInvariant();
                if (mesh == null || n.Contains("arm") || n.Contains("hand") || n.Contains("finger") || n.Contains("glove")) return;
                var go = new GameObject(at.name);
                go.transform.SetParent(root.transform, false);
                var m = from * at.localToWorldMatrix;
                go.transform.localPosition = m.GetColumn(3);
                go.transform.localRotation = m.rotation;
                go.transform.localScale = m.lossyScale;
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                go.AddComponent<MeshRenderer>().sharedMaterials = r.sharedMaterials;
                var b = mesh.bounds;
                var center = m.MultiplyPoint3x4(b.center);
                var size = Vector3.Scale(b.size, m.lossyScale);
                var world = new Bounds(center, new Vector3(Mathf.Abs(size.x), Mathf.Abs(size.y), Mathf.Abs(size.z)));
                if (any) bounds.Encapsulate(world); else { bounds = world; any = true; }
            }

            float biggest = Mathf.Max(bounds.size.x, Mathf.Max(bounds.size.y, bounds.size.z));
            if (!any || biggest < 1e-4f) { Object.Destroy(root); return; }
            float scale = ToolSize / biggest;
            root.transform.SetParent(_armR, false);
            root.transform.localScale = Vector3.one * scale;
            root.transform.localRotation = Quaternion.Euler(90, 0, 0); // forward, with the arm hanging down
            root.transform.localPosition = new Vector3(0, -_handY, 0.05f) - root.transform.localRotation * (bounds.center * scale);
            _tool = root;
        }
        catch (Exception e)
        {
            _toolRetry = double.MaxValue;
            Plugin.Logger.LogWarning($"Couldn't show a teammate's {type}: {e.Message}");
        }
    }
}
