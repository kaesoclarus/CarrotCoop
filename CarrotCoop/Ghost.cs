using System.Collections.Generic;
using UnityEngine;

namespace CarrotCoop;

/// <summary>All the other players' ghosts, one per player (session ID), each in its own colour.</summary>
internal static class Ghosts
{
    public static readonly Vector3 EchoOffset = new(3f, 0f, 0f); // echo mode: stand your own ghost beside you
    private const double ForgetAfter = 60;                       // no updates this long: remove the ghost

    private static readonly Dictionary<uint, Ghost> All = new();
    internal static readonly string[] ColorNames = { "Orange", "Blue", "Purple", "Yellow", "Pink", "Green", "White", "Red" };
    internal const byte AutoColor = 255;
    internal static int AutoIndex(string name)
    {
        uint h = 2166136261;
        foreach (char c in name ?? "") { h ^= c; h *= 16777619; }
        return (int)(h % (uint)Palette.Length);
    }

    internal static readonly Color[] Palette =
    {
        new(1f, 0.55f, 0.1f),   // orange
        new(0.15f, 0.7f, 1f),   // blue
        new(0.7f, 0.35f, 1f),   // purple
        new(1f, 0.9f, 0.2f),    // yellow
        new(1f, 0.4f, 0.65f),   // pink
        new(0.35f, 0.9f, 0.35f),// green
        new(0.95f, 0.95f, 0.95f),// white
        new(0.9f, 0.2f, 0.2f),  // red
    };

    public static bool Enabled = true;
    public static int Count => All.Count;
    public static IEnumerable<uint> Sessions => All.Keys;

    /// <summary>A speech bubble over a player for a moment, with a gesture.</summary>
    public static void Say(uint session, string text, Emote emote)
    {
        if (All.TryGetValue(session, out var g)) g.Say(text, emote);
    }

    public static void Add(PlayerState s)
    {
        if (!Enabled) return;
        bool echo = Plugin.Net.Mode == NetMode.Echo;
        if (s.Session == Plugin.Reliable.Session && !echo) return;
        if (!All.TryGetValue(s.Session, out var g))
        {
            g = new Ghost(s.Session, echo ? EchoOffset : Vector3.zero);
            All[s.Session] = g;
        }
        g.Add(s);
    }

    public static void Update()
    {
        if (!Enabled) return;
        List<uint> stale = null;
        foreach (var (session, g) in All)
        {
            g.Update();
            if (g.IdleFor > ForgetAfter) (stale ??= new()).Add(session);
        }
        if (stale != null) foreach (var s in stale) Remove(s);
    }

    /// <summary>A player's colour (their ghost's), or gold for players without a ghost yet (and ourselves).</summary>
    public static Color ColorOf(uint session) => All.TryGetValue(session, out var g) ? g.Color : new Color(1f, 0.85f, 0.3f);

    /// <summary>Where a player's ghost stands, if it's showing. For things they carry.</summary>
    public static bool TryPose(uint session, out Vector3 position, out Quaternion rotation)
    {
        position = default; rotation = Quaternion.identity;
        return All.TryGetValue(session, out var g) && g.TryPose(out position, out rotation);
    }

    /// <summary>A player's ghost object (for things that need to point at them, like an angry robot), if it's showing.</summary>
    public static Transform RootOf(uint session) => All.TryGetValue(session, out var g) ? g.Root : null;

    public static void Remove(uint session)
    {
        if (All.Remove(session, out var g)) g.Destroy();
        if (Plugin.MapEnabled) MapMarkers.RemovePlayer(session);
    }
}

/// <summary>
/// Another player's body: a buffer of received states, interpolated slightly in the past
/// so movement looks smooth even though updates arrive only ~20 times a second.
/// </summary>
internal sealed class Ghost
{
    private const double MaxExtrapolate = 0.25; // keep moving on velocity this long after updates stop
    private const double Timeout = 3.0;         // hide after this long without updates

    private readonly List<PlayerState> _buffer = new();
    private readonly Smoothing _smooth = new(); // how far behind to show them, from their connection
    private uint _lastSeq;
    private double _lastRecv = -999;

    private GameObject _root;
    public Transform Root => _root ? _root.transform : null;
    private Figure _figure;
    private Vector3 _lastPos;
    private float _speed;
    private string _said;
    private double _saidUntil;
    private readonly uint _session;
    private Color _color;
    public Color Color => _color;
    private readonly Vector3 _offset;           // echo mode stands the ghost beside you

    public Ghost(uint session, Vector3 offset)
    {
        _session = session;
        _offset = offset;
        _color = ColorNow;
    }

    /// <summary>
    /// The colour a player picked (Network/PlayerColor, or the player list), else one picked from their name, so
    /// they keep the same colour when they reconnect and look the same on everyone's screen.
    /// </summary>
    internal static Color ColorFor(uint session)
    {
        byte pick = Plugin.SocialEnabled ? Social.ColorOf(session) : Ghosts.AutoColor;
        if (pick < Ghosts.Palette.Length) return Ghosts.Palette[pick];
        return Ghosts.Palette[Ghosts.AutoIndex(Connection.NameOf(session))];
    }

    private Color ColorNow => ColorFor(_session);

    public double IdleFor => Peer.Now - _lastRecv;

    public void Say(string text, Emote emote)
    {
        _said = text;
        _saidUntil = Peer.Now + 4;
        _nextTagRefresh = 0;
        _figure?.Play(emote);
    }

    private string Name => _said != null && Peer.Now < _saidUntil ? $"{PlainName}: {_said}" : PlainName;
    private string PlainName => Plugin.Net.Mode == NetMode.Echo ? "You (echo)" : Connection.NameOf(_session);

    public void Destroy()
    {
        if (Alive(_root)) Object.Destroy(_root);
        _root = null;
    }

    /// <summary>Forget everything received so far (the other game restarted: its sequence numbers start over).</summary>
    public void Reset()
    {
        _buffer.Clear();
        _smooth.Reset();
        _lastSeq = 0;
        _lastRecv = -999;
    }

    public void Add(PlayerState s)
    {
        if (_buffer.Count > 0 && s.Seq <= _lastSeq) return; // duplicate or out of order
        _lastSeq = s.Seq;
        _lastRecv = s.RecvTime;

        _smooth.Add(s.SentTime, s.RecvTime);

        _buffer.Add(s);
        if (_buffer.Count > 32) _buffer.RemoveAt(0);
    }

    public void Update()
    {
        double now = Peer.Now;
        bool active = _buffer.Count > 0 && now - _lastRecv < Timeout;

        if (!active)
        {
            if (Alive(_root)) _root.SetActive(false);
            return;
        }
        if (!Alive(_root)) Build();
        if (!_root.activeSelf) _root.SetActive(true);

        // Target time in the sender's clock.
        _smooth.Step(Time.unscaledDeltaTime);
        double t = now - _smooth.Offset - _smooth.Delay;

        PlayerState a = _buffer[0], b = a;
        int i = 0;
        while (i < _buffer.Count - 1 && _buffer[i + 1].SentTime <= t) i++;
        a = _buffer[i];
        b = i + 1 < _buffer.Count ? _buffer[i + 1] : a;

        Vector3 pos;
        float yaw, pitch;
        if (b.Seq != a.Seq && b.SentTime > a.SentTime)
        {
            float k = Mathf.Clamp01((float)((t - a.SentTime) / (b.SentTime - a.SentTime)));
            pos = Vector3.Lerp(P(a), P(b), k);
            yaw = Mathf.LerpAngle(a.Yaw, b.Yaw, k);
            pitch = Mathf.Lerp(a.Pitch, b.Pitch, k);
        }
        else
        {
            // Past the newest update: carry on along its velocity for a short while.
            float dt = (float)System.Math.Clamp(t - a.SentTime, 0, MaxExtrapolate);
            pos = P(a) + new Vector3(a.Vx, a.Vy, a.Vz) * dt;
            yaw = a.Yaw;
            pitch = a.Pitch;
        }

        _root.transform.SetPositionAndRotation(pos + _offset, Quaternion.Euler(0, yaw, 0));
        var flat = pos - _lastPos;
        flat.y = 0;
        _lastPos = pos;
        float moved = flat.magnitude / Mathf.Max(Time.deltaTime, 1e-4f);
        _speed = Mathf.Lerp(_speed, moved > 40f ? 0f : moved, 1f - Mathf.Exp(-12f * Time.deltaTime));
        var model = ModelNow;
        var color = ColorNow;
        if (_figure.Model != model || color != _color)
        {
            _color = color;
            _figure.Destroy();
            _figure = new Figure(_root.transform, _color, model);
        }
        _figure.Update(_speed, pitch, Plugin.SocialEnabled ? Social.ToolOf(_session) : QuadrillionCarrots.ToolType.Hands, b.Action);
        UpdateTag();
    }

    public bool TryPose(out Vector3 position, out Quaternion rotation)
    {
        position = default; rotation = Quaternion.identity;
        if (!Alive(_root) || !_root.activeSelf) return false;
        position = _root.transform.position;
        rotation = _root.transform.rotation;
        return true;
    }

    private Model ModelNow => Plugin.SocialEnabled ? Social.ModelOf(_session) : Model.Farmer;

    private static Vector3 P(in PlayerState s) => new(s.Px, s.Py, s.Pz);

    private static bool Alive(Object o) => o != null && !o.WasCollected && o.GetInstanceID() != 0 && o;

    private void Build()
    {
        _root = new GameObject($"CarrotCoop Ghost {_session:X8}");
        Object.DontDestroyOnLoad(_root);

        // Stands on the position, which is at the player's feet.
        _figure = new Figure(_root.transform, _color, ModelNow);

        Plugin.Logger.LogInfo("Ghost created.");
        _tag = null;
        _tagTried = false;
    }

    // ---- Name tag (best effort: the ghost works without it) ----
    private GameObject _tag;
    private bool _tagTried, _tagFailed;
    private double _nextTagRefresh;

    private void UpdateTag()
    {
        if (_tagFailed || !Hud.Enabled) return;
        try
        {
            string name = Name;
            if (!Alive(_tag))
            {
                if (_tagTried && Peer.Now < _nextTagRefresh) return;
                _tagTried = true;
                _nextTagRefresh = Peer.Now + 5; // retry later if the font isn't loaded yet
                _tag = NameTag.Attach(_root.transform, name);
                if (_tag == null) return;
                Plugin.Logger.LogInfo($"Name tag created ({name}).");
            }
            NameTag.Face(_tag);
            if (Peer.Now >= _nextTagRefresh)
            {
                _nextTagRefresh = Peer.Now + 2;
                NameTag.SetName(_tag, name);
            }
        }
        catch (System.Exception e)
        {
            _tagFailed = true;
            Plugin.Logger.LogWarning($"Name tag disabled: {e.Message}");
        }
    }

    internal static GameObject Part(PrimitiveType type, Transform parent, Vector3 localPos, Vector3 scale)
    {
        var go = GameObject.CreatePrimitive(type);
        // No collider: the ghost must not block the local player or the game's physics.
        var col = go.GetComponent<Collider>();
        if (col != null) Object.Destroy(col);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = localPos;
        go.transform.localScale = scale;
        return go;
    }

    // The game uses URP, so the built-in default material that CreatePrimitive assigns renders
    // magenta ("missing shader"). Use a URP shader if the build includes one, otherwise copy a
    // material from something already in the scene.
    private static Material _baseMaterial;
    private static bool _searched;

    private static Material BaseMaterial()
    {
        if (_searched) return _baseMaterial;
        _searched = true;

        // Step-by-step logging: a native crash here gives no exception, so the last line in the
        // log (InstantFlushing is on) tells us which call it was.
        var log = Plugin.Logger;
        if (Plugin.GhostMaterialMode == "Off") { log.LogInfo("Ghost material: Off in config, leaving default."); return null; }

        foreach (var name in new[] { "Universal Render Pipeline/Lit", "Universal Render Pipeline/Simple Lit",
                                     "Universal Render Pipeline/Unlit" })
        {
            log.LogInfo($"mat: Shader.Find('{name}')");
            var sh = Shader.Find(name);
            if (sh == null) continue;
            log.LogInfo("mat: found, new Material");
            _baseMaterial = new Material(sh);
            log.LogInfo($"Ghost material: shader '{name}'.");
            return _baseMaterial;
        }

        if (Plugin.GhostMaterialMode == "ShaderOnly") { log.LogWarning("No URP shader found; ghost stays magenta."); return null; }

        try
        {
            Material fallback = null;
            log.LogInfo("mat: searching scene renderers");
            var found = Object.FindObjectsByType(Il2CppInterop.Runtime.Il2CppType.Of<MeshRenderer>(), FindObjectsSortMode.None);
            log.LogInfo($"mat: {found.Length} renderers");
            foreach (var o in found)
            {
                var r = o.TryCast<MeshRenderer>();
                if (r == null) continue;
                var m = r.sharedMaterial;
                if (m == null || m.shader == null) continue;
                var sn = m.shader.name;
                if (sn.Contains("Universal Render Pipeline/Lit") || sn.Contains("Simple Lit"))
                {
                    fallback = m;
                    break;
                }
                if (fallback == null && !sn.StartsWith("Hidden/")) fallback = m;
            }
            if (fallback != null)
            {
                _baseMaterial = new Material(fallback);
                _baseMaterial.SetTexture("_BaseMap", null);
                _baseMaterial.SetTexture("_MainTex", null);
                Plugin.Logger.LogInfo($"Ghost material: copied from scene material '{fallback.name}' (shader '{fallback.shader.name}').");
            }
        }
        catch (System.Exception e) { Plugin.Logger.LogWarning($"Could not search scene materials: {e.Message}"); }

        if (_baseMaterial == null) Plugin.Logger.LogWarning("No usable material found; ghost will stay magenta.");
        return _baseMaterial;
    }

    // One material per colour, shared by every part of every body (they used to get one each, never freed).
    private static readonly Dictionary<Color, Material> ByColor = new();

    internal static void Tint(GameObject go, Color c)
    {
        try
        {
            var r = go.GetComponent<Renderer>();
            var baseMat = BaseMaterial();
            Material mat;
            if (baseMat == null) mat = r.material;
            else if (!ByColor.TryGetValue(c, out mat) || mat == null || mat.WasCollected || !mat)
            {
                mat = new Material(baseMat);
                Object.DontDestroyOnLoad(mat);
                ByColor[c] = mat;
            }
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", c);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", c);
            r.sharedMaterial = mat;
        }
        catch (System.Exception e) { Plugin.Logger.LogWarning($"Could not tint ghost: {e.Message}"); }
    }
}
