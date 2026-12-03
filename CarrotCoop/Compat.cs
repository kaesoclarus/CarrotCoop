using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;

namespace CarrotCoop;

/// <summary>
/// Startup check that the game still has everything the mod uses. Rather than keeping a hand-written list,
/// it reads the mod's own compiled code and resolves every game type, method and field it references. A game
/// update that renames or removes one shows up here by name, and only the feature that needs it is switched
/// off, instead of the mod crashing the first time that code runs.
/// </summary>
internal static class Compat
{
    internal const string Core = "Core", Harvest = "Harvest", Economy = "Economy", Unlocks = "Unlocks", Ghost = "Ghost",
                          HudFeature = "Hud", Invites = "Invites", RobotsFeature = "Robots", PingsFeature = "Pings",
                          BoxesFeature = "Boxes", NoPauseFeature = "NoPause", CreaturesFeature = "Creatures",
                          FieldsFeature = "Fields", WorldPartsFeature = "WorldParts", RobotCarryFeature = "RobotCarry",
                          MapFeature = "Map", SocialFeature = "Social", TutorialFeature = "Tutorial";

    /// <summary>Which feature a class of the mod belongs to.</summary>
    private static string FeatureOf(Type t)
    {
        while (t.DeclaringType != null) t = t.DeclaringType; // closures and lambdas belong to their outer class
        return t.Name switch
        {
            "HarvestSync" or "HarvestPatches" => Harvest,
            "Economy" => Economy,
            "Unlocks" => Unlocks,
            "Ghost" or "Figure" => Ghost,
            "Hud" or "HudView" or "NameTag" or "StatusPanel" => HudFeature,
            "Invites" => Invites,
            "Robots" => RobotsFeature,
            "Boxes" or "BoxPatches" => BoxesFeature,
            "Creatures" => CreaturesFeature,
            "Fields" => FieldsFeature,
            "WorldParts" => WorldPartsFeature,
            "Tutorial" or "TutorialPatches" => TutorialFeature,
            "RobotCarry" => RobotCarryFeature,
            "MapMarkers" => MapFeature,
            "Social" => SocialFeature,
            "NoPause" or "NoPausePatches" => NoPauseFeature,
            "Pings" => PingsFeature,
            _ => Core,
        };
    }

    public sealed class Result
    {
        public readonly Dictionary<string, List<string>> Problems = new();
        public int Checked;
        public bool Ok(string feature) => !Problems.ContainsKey(feature);
        internal void Add(string feature, string problem)
        {
            if (!Problems.TryGetValue(feature, out var l)) Problems[feature] = l = new List<string>();
            if (!l.Contains(problem)) l.Add(problem);
        }
    }

    /// <param name="isGameAssembly">Which referenced assemblies count as "the game" (the rest are not checked).</param>
    public static Result Scan(Assembly mod, Func<Assembly, bool> isGameAssembly)
    {
        var r = new Result();
        Type[] types;
        try { types = mod.GetTypes(); }
        catch (ReflectionTypeLoadException e)
        {
            foreach (var le in e.LoaderExceptions.Where(x => x != null)) r.Add(Core, le.Message);
            types = e.Types.Where(t => t != null).ToArray();
        }

        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                 BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var t in types)
        {
            string feature = FeatureOf(t);
            FieldInfo[] fields;
            try { fields = t.GetFields(All); }
            catch (Exception e) { r.Add(feature, $"{t.Name}: {e.Message}"); continue; }
            foreach (var f in fields)
            {
                try { _ = f.FieldType; }
                catch (Exception e) { r.Add(feature, $"{t.Name}.{f.Name}: {e.Message}"); }
            }

            MethodBase[] methods;
            try { methods = t.GetMethods(All).Cast<MethodBase>().Concat(t.GetConstructors(All)).ToArray(); }
            catch (Exception e) { r.Add(feature, $"{t.Name}: {e.Message}"); continue; }
            foreach (var m in methods) ScanMethod(m, feature, isGameAssembly, r);
        }
        return r;
    }

    private static void ScanMethod(MethodBase m, string feature, Func<Assembly, bool> isGame, Result r)
    {
        byte[] il;
        try
        {
            foreach (var p in m.GetParameters()) _ = p.ParameterType;
            il = m.GetMethodBody()?.GetILAsByteArray();
        }
        catch (Exception e) { r.Add(feature, $"{m.DeclaringType?.Name}.{m.Name}: {e.Message}"); return; }
        if (il == null) return;

        var typeArgs = m.DeclaringType != null && m.DeclaringType.IsGenericType ? m.DeclaringType.GetGenericArguments() : null;
        var methodArgs = m.IsGenericMethod ? m.GetGenericArguments() : null;
        int i = 0;
        while (i < il.Length)
        {
            OpCode op;
            if (il[i] == 0xFE) { op = TwoByte[il[i + 1]]; i += 2; }
            else { op = OneByte[il[i]]; i += 1; }

            switch (op.OperandType)
            {
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                    int token = BitConverter.ToInt32(il, i);
                    i += 4;
                    try
                    {
                        var member = m.Module.ResolveMember(token, typeArgs, methodArgs);
                        var asm = (member as Type ?? member.DeclaringType)?.Assembly;
                        if (asm != null && isGame(asm)) r.Checked++;
                    }
                    catch (Exception e) { r.Add(feature, $"{m.DeclaringType?.Name}.{m.Name}: {e.GetType().Name}: {e.Message}"); }
                    break;
                case OperandType.InlineSwitch:
                    int n = BitConverter.ToInt32(il, i);
                    i += 4 + 4 * n;
                    break;
                default:
                    i += OperandSize(op.OperandType);
                    break;
            }
        }
    }

    private static int OperandSize(OperandType t) => t switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        _ => 4,
    };

    private static readonly OpCode[] OneByte = new OpCode[256], TwoByte = new OpCode[256];
    static Compat()
    {
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (f.GetValue(null) is not OpCode op) continue;
            ushort v = (ushort)op.Value;
            if (v < 0x100) OneByte[v] = op;
            else if ((v & 0xFF00) == 0xFE00) TwoByte[v & 0xFF] = op;
        }
    }

    // ---- Interop freshness ----------------------------------------------------------------------------

    internal const string StampFile = "carrotcoop-gameassembly.sha256";

    /// <summary>
    /// Compares GameAssembly.dll with the hash Setup-Interop.ps1 recorded when it generated the interop files.
    /// Returns a warning if the game was updated since (the interop files then describe the old game).
    /// </summary>
    public static string CheckInteropStamp(string gameDir, string interopDir)
    {
        var stamp = Path.Combine(interopDir, StampFile);
        if (!File.Exists(stamp)) return null;
        string expected = File.ReadAllText(stamp).Trim();
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(Path.Combine(gameDir, "GameAssembly.dll"));
        string actual = Convert.ToHexString(sha.ComputeHash(fs));
        return string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase) ? null
            : "The game was updated since the mod was set up. Run Install.ps1 again (it regenerates the interop " +
              "files for the new version); until then the mod may misbehave or crash.";
    }
}
