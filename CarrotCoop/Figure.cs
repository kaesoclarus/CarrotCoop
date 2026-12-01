using System;
using System.Collections.Generic;
using QuadrillionCarrots;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CarrotCoop;

internal enum Emote : byte { None = 0, Wave = 1, Cheer = 2, Point = 3, Dance = 4, Nod = 5 }

/// <summary>
/// Another player's body: a little farmer put together from simple shapes (none of the game's own characters), in the
/// player's colour. Walks, looks around, waves, and holds a copy of the tool the player has selected.
/// </summary>
internal sealed class Figure
{
    private const float ToolSize = 0.75f;
    private const double EmoteSeconds = 2.5;

    private readonly Transform _root;
    private readonly Color _color;
    private Transform _body, _legL, _legR, _armL, _armR;
    public Transform Head { get; private set; }

    private GameObject _tool;
    private ToolType _toolType = ToolType.Hands;
    private double _toolRetry;
    private float _stride, _moving;
    private Emote _emote;
    private double _emoteStart;

    public Figure(Transform root, Color color)
    {
        _root = root;
        _color = color;
        Build();
    }

    private void Build()
    {
        var skin = new Color(0.95f, 0.78f, 0.62f);
        var dark = new Color(0.22f, 0.25f, 0.35f);
        var straw = new Color(0.93f, 0.82f, 0.45f);

        _body = Pivot(_root, new Vector3(0, 0, 0));
        Shape(PrimitiveType.Capsule, _body, new Vector3(0, 1.05f, 0), new Vector3(0.46f, 0.36f, 0.32f), _color);      // shirt
        Shape(PrimitiveType.Cube, _body, new Vector3(0, 0.82f, 0), new Vector3(0.36f, 0.18f, 0.26f), dark);           // trousers
        _legL = Limb(_body, new Vector3(-0.12f, 0.8f, 0), 0.4f, 0.15f, dark);
        _legR = Limb(_body, new Vector3(0.12f, 0.8f, 0), 0.4f, 0.15f, dark);
        _armL = Limb(_body, new Vector3(-0.31f, 1.3f, 0), 0.3f, 0.12f, _color);
        _armR = Limb(_body, new Vector3(0.31f, 1.3f, 0), 0.3f, 0.12f, _color);
        Shape(PrimitiveType.Sphere, _armL, new Vector3(0, -0.62f, 0), Vector3.one * 0.14f, skin);
        Shape(PrimitiveType.Sphere, _armR, new Vector3(0, -0.62f, 0), Vector3.one * 0.14f, skin);

        Head = Pivot(_body, new Vector3(0, 1.45f, 0));
        Shape(PrimitiveType.Sphere, Head, new Vector3(0, 0.17f, 0), Vector3.one * 0.38f, skin);
        Shape(PrimitiveType.Sphere, Head, new Vector3(-0.08f, 0.2f, 0.165f), Vector3.one * 0.05f, Color.black);
        Shape(PrimitiveType.Sphere, Head, new Vector3(0.08f, 0.2f, 0.165f), Vector3.one * 0.05f, Color.black);
        Shape(PrimitiveType.Sphere, Head, new Vector3(0, 0.13f, 0.19f), Vector3.one * 0.08f, new Color(1f, 0.6f, 0.4f));
        Shape(PrimitiveType.Cylinder, Head, new Vector3(0, 0.3f, 0), new Vector3(0.62f, 0.015f, 0.62f), straw);       // hat
        Shape(PrimitiveType.Cylinder, Head, new Vector3(0, 0.37f, 0), new Vector3(0.34f, 0.07f, 0.34f), straw);
        Shape(PrimitiveType.Cylinder, Head, new Vector3(0, 0.325f, 0), new Vector3(0.355f, 0.02f, 0.355f), _color);   // band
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

    public void Play(Emote e)
    {
        _emote = e;
        _emoteStart = Peer.Now;
    }

    /// <param name="speed">metres per second over the ground</param>
    public void Update(float speed, float pitch, ToolType tool)
    {
        float dt = Time.deltaTime;
        _moving = Mathf.Lerp(_moving, Mathf.Clamp01(speed / 4f), 1f - Mathf.Exp(-10f * dt));
        _stride += Mathf.Min(speed, 12f) * 2.2f * dt;
        float swing = Mathf.Sin(_stride) * 42f * _moving;

        _legL.localRotation = Quaternion.Euler(swing, 0, 0);
        _legR.localRotation = Quaternion.Euler(-swing, 0, 0);
        var armL = Quaternion.Euler(-swing * 0.8f, 0, -6);
        // With a tool in hand the right arm holds it up front and follows the look.
        var armR = _tool != null ? Quaternion.Euler(-55f + pitch * 0.6f + swing * 0.1f, 0, 4) : Quaternion.Euler(swing * 0.8f, 0, 6);
        float bob = Mathf.Abs(Mathf.Cos(_stride)) * 0.04f * _moving, turn = 0, nod = 0;

        double t = Peer.Now - _emoteStart;
        if (_emote != Emote.None && t < EmoteSeconds)
        {
            float w = Mathf.Sin((float)t * 12f);
            switch (_emote)
            {
                case Emote.Wave: armL = Quaternion.Euler(0, 0, -150 + w * 20); break;
                case Emote.Cheer: armL = Quaternion.Euler(0, 0, -160 + w * 8); armR = Quaternion.Euler(0, 0, 160 - w * 8); bob += Mathf.Abs(Mathf.Sin((float)t * 7f)) * 0.2f; break;
                case Emote.Point: armL = Quaternion.Euler(-90 + pitch, 0, -4); break;
                case Emote.Dance: armL = Quaternion.Euler(w * 60, 0, -60); armR = Quaternion.Euler(-w * 60, 0, 60); turn = Mathf.Sin((float)t * 5f) * 40f; bob += Mathf.Abs(w) * 0.08f; break;
                case Emote.Nod: nod = Mathf.Sin((float)t * 8f) * 18f; break;
            }
        }
        else _emote = Emote.None;

        _armL.localRotation = armL;
        _armR.localRotation = armR;
        _body.localPosition = new Vector3(0, bob, 0);
        _body.localRotation = Quaternion.Euler(0, turn, 0);
        Head.localRotation = Quaternion.Euler(Mathf.Clamp(pitch, -60, 60) + nod, 0, 0);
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
            root.transform.localPosition = new Vector3(0, -0.62f, 0.05f) - root.transform.localRotation * (bounds.center * scale);
            _tool = root;
        }
        catch (Exception e)
        {
            _toolRetry = double.MaxValue;
            Plugin.Logger.LogWarning($"Couldn't show a teammate's {type}: {e.Message}");
        }
    }
}
