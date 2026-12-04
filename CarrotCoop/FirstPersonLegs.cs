using System;
using QuadrillionCarrots;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

/// <summary>
/// Your own body's legs, under the first-person camera: look down and you see the farmer's boots (or the rabbit's
/// feet, the snowman's base, the carrot's little legs) walking, running and crouching as the others see them. Only the
/// legs are drawn, so nothing gets in the way of the view, and they're attached to the game's body pivot so they move
/// exactly with the player.
/// </summary>
internal static class FirstPersonLegs
{
    public static bool Enabled = true;
    private const float Behind = 0.22f; // stand the body a little behind the eyes, so looking down shows the legs ahead

    private static GameObject _root;
    private static Figure _figure;
    private static Model _model;
    private static Color _color;
    private static float _speed;
    private static bool _failed;

    public static void Tick(PlayerCharacter p)
    {
        if (!Enabled || _failed) return;
        try { Update(p); }
        catch (Exception e)
        {
            _failed = true;
            Plugin.Logger.LogWarning($"First-person legs turned off after an error: {e.Message}");
            Remove();
        }
    }

    private static void Update(PlayerCharacter p)
    {
        var pivot = p.BodyPivot;
        if (pivot == null) { Remove(); return; }

        uint me = Plugin.Reliable.Session;
        var model = Plugin.SocialEnabled ? Social.ModelOf(me) : Model.Farmer;
        var color = Ghost.ColorFor(me);
        if (!Alive(_root) || _root.transform.parent != pivot)
        {
            Remove();
            _root = new GameObject("CarrotCoop First-person legs");
            _root.transform.SetParent(pivot, false);
            _figure = null;
        }
        if (_figure == null || _model != model || _color != color)
        {
            _figure?.Destroy();
            _model = model;
            _color = color;
            _figure = new Figure(_root.transform, color, model);
            _figure.LegsOnly();
        }

        // At the feet, a little behind, facing where we look; held in the pivot's space so it moves with the body.
        var yaw = Quaternion.Euler(0, p._yaw, 0);
        var feet = p.GetPosition() - yaw * Vector3.forward * Behind;
        _root.transform.localPosition = pivot.InverseTransformPoint(feet);
        _root.transform.localRotation = Quaternion.Inverse(pivot.rotation) * yaw;

        var v = p.GetVelocity();
        v.y = 0;
        _speed = Mathf.Lerp(_speed, v.magnitude, 1f - Mathf.Exp(-12f * Time.deltaTime));
        _figure.Update(_speed, 0f, ToolType.Hands, Figure.BodyFlags(p));
    }

    public static void Remove()
    {
        _figure?.Destroy();
        _figure = null;
        if (Alive(_root)) Object.Destroy(_root);
        _root = null;
    }

    private static bool Alive(Object o) => o != null && !o.WasCollected && o;
}
