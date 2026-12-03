using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace CarrotCoop.CompatCheck;

/// <summary>
/// Dev tool (not shipped). Checks a built CarrotCoop.dll against a game's interop folder, without starting the game:
/// every game type, method and field the mod uses must still exist there with the same signature. Meant for game
/// updates and the demo-to-full-game switch: run Setup-Interop.ps1 for the new game first, then point this at its
/// BepInEx\interop folder.
///
/// For what's missing it says which mod feature uses it (the same features the in-game check switches off) and
/// suggests what it may have become: the same name with a new signature, a similar name in the same class, or the
/// same class in another namespace or assembly.
///
///   CompatCheck [path\to\CarrotCoop.dll] path\to\BepInEx\interop
///
/// Exit code 0 when everything resolves, 1 when something is missing, 2 on bad arguments.
/// </summary>
internal static class Program
{
    // Game members the mod finds by name at runtime (strings, so the IL scan can't see them).
    private static readonly (string Type, string Member)[] ByName =
    {
        ("QuadrillionCarrots.CarrotManagerBurst/Chunk", "NativeFieldInfoPtr_PersistentId"),   // Harvest.cs FieldOffset
        ("QuadrillionCarrots.CarrotManagerBurst/Chunk", "NativeFieldInfoPtr_QueryPositions"),
        ("QuadrillionCarrots.CarrotManagerBurst/Chunk", "NativeFieldInfoPtr_FieldId"),
        ("QuadrillionCarrots.CarrotManagerBurst/Chunk", "NativeFieldInfoPtr_Rotation"),
        ("QuadrillionCarrots.CarrotManagerBurst/Chunk", "NativeFieldInfoPtr_Scale"),
        ("QuadrillionCarrots.CarrotManagerBurst/Chunk", "NativeFieldInfoPtr_Health"),
        ("QuadrillionCarrots.CarrotManagerBurst/Chunk", "NativeFieldInfoPtr_MaxHealth"),
    };

    private sealed class Problem
    {
        public string Feature, What, Missing;
        public readonly SortedSet<string> UsedIn = new();
        public readonly SortedSet<string> Features = new();
        public List<string> Suggestions = new();
    }

    private static readonly Dictionary<string, Problem> Problems = new();
    private static readonly HashSet<string> Checked = new();
    private static HashSet<string> _gameAssemblies;
    private static List<TypeDefinition> _allGameTypes;
    private static DefaultAssemblyResolver _resolver;

    private static int Main(string[] args)
    {
        string modPath, interop;
        if (args.Length == 1) { interop = args[0]; modPath = Path.Combine(interop, "..", "plugins", "CarrotCoop", "CarrotCoop.dll"); }
        else if (args.Length == 2) { modPath = args[0]; interop = args[1]; }
        else
        {
            Console.Error.WriteLine("Usage: CompatCheck [path\\to\\CarrotCoop.dll] path\\to\\BepInEx\\interop");
            return 2;
        }
        modPath = Path.GetFullPath(modPath);
        interop = Path.GetFullPath(interop);
        if (!File.Exists(modPath)) { Console.Error.WriteLine($"Not found: {modPath}"); return 2; }
        if (!File.Exists(Path.Combine(interop, "Assembly-CSharp.dll"))) { Console.Error.WriteLine($"No Assembly-CSharp.dll in {interop}"); return 2; }

        _resolver = new DefaultAssemblyResolver();
        foreach (var d in _resolver.GetSearchDirectories()) _resolver.RemoveSearchDirectory(d);
        _resolver.AddSearchDirectory(interop);
        var core = Path.Combine(interop, "..", "core");
        if (Directory.Exists(core)) _resolver.AddSearchDirectory(Path.GetFullPath(core));
        _resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location)); // System.*
        _resolver.AddSearchDirectory(Path.GetDirectoryName(modPath));

        _gameAssemblies = Directory.GetFiles(interop, "*.dll")
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var module = ModuleDefinition.ReadModule(modPath, new ReaderParameters { AssemblyResolver = _resolver });
        var version = module.GetType("CarrotCoop.Plugin")?.Fields.FirstOrDefault(f => f.Name == "Version")?.Constant;
        Console.WriteLine($"Mod:     {modPath} ({version ?? module.Assembly.Name.Version})");
        Console.WriteLine($"Interop: {interop}");
        var stamp = Path.Combine(interop, "carrotcoop-gameassembly.sha256");
        if (File.Exists(stamp)) Console.WriteLine($"Game:    GameAssembly.dll {File.ReadAllText(stamp).Trim()[..12]}...");
        Console.WriteLine();

        foreach (var t in module.GetTypes()) ScanType(t);
        foreach (var (type, member) in ByName) CheckByName(type, member);

        if (Problems.Count == 0)
        {
            Console.WriteLine($"OK: all {Checked.Count} game types and members the mod uses are there.");
            return 0;
        }

        Console.WriteLine($"{Problems.Count} of {Checked.Count} game types and members the mod uses are missing or changed:");
        foreach (var g in Problems.Values.GroupBy(p => p.Feature).OrderBy(g => g.Key == "Core" ? "" : g.Key))
        {
            Console.WriteLine();
            Console.WriteLine(g.Key == "Core"
                ? "[Core] (the mod won't start until these are fixed)"
                : $"[{g.Key}] (this feature is switched off in game until fixed)");
            foreach (var p in g.OrderBy(p => p.Missing))
            {
                Console.WriteLine($"  missing {p.What}: {p.Missing}");
                Console.WriteLine($"    used in {string.Join(", ", p.UsedIn.Take(6))}{(p.UsedIn.Count > 6 ? $" (+{p.UsedIn.Count - 6} more)" : "")}");
                var others = p.Features.Where(f => f != p.Feature).ToList();
                if (others.Count > 0) Console.WriteLine($"    also breaks: {string.Join(", ", others)}");
                foreach (var s in p.Suggestions) Console.WriteLine($"    maybe:  {s}");
            }
        }
        return 1;
    }

    // ---- Walking the mod ---------------------------------------------------------------------------------------

    private static string FeatureOf(TypeDefinition t)
    {
        while (t.DeclaringType != null) t = t.DeclaringType;
        return Compat.FeatureOfClass(t.Name);
    }

    private static void ScanType(TypeDefinition t)
    {
        string feature = FeatureOf(t), where = Outer(t).Name;
        CheckType(t.BaseType, feature, where);
        foreach (var i in t.Interfaces) CheckType(i.InterfaceType, feature, where);
        foreach (var f in t.Fields) CheckType(f.FieldType, feature, $"{where}.{Clean(f.Name)}");
        foreach (var p in t.Properties) CheckType(p.PropertyType, feature, $"{where}.{Clean(p.Name)}");
        CheckHarmony(t.CustomAttributes, null, null, feature, where);

        foreach (var m in t.Methods)
        {
            string at = $"{where}.{Clean(m.Name)}";
            CheckType(m.ReturnType, feature, at);
            foreach (var p in m.Parameters) CheckType(p.ParameterType, feature, at);
            CheckHarmony(m.CustomAttributes, t.CustomAttributes, m, feature, at);
            if (!m.HasBody) continue;
            foreach (var v in m.Body.Variables) CheckType(v.VariableType, feature, at);
            foreach (var ins in m.Body.Instructions)
            {
                switch (ins.Operand)
                {
                    case TypeReference tr: CheckType(tr, feature, at); break;
                    case MethodReference mr: CheckMethod(mr, feature, at); break;
                    case FieldReference fr: CheckField(fr, feature, at); break;
                }
            }
        }
    }

    /// <summary>Compiler-made names: "&lt;Register&gt;b__19_16" (a lambda in Register) reads as "Register".</summary>
    private static string Clean(string name)
    {
        if (!name.StartsWith("<")) return name;
        int end = name.IndexOf('>');
        return end > 1 ? name[1..end] : "(lambda)";
    }

    private static TypeDefinition Outer(TypeDefinition t)
    {
        while (t.DeclaringType != null && t.Name.StartsWith("<")) t = t.DeclaringType; // lambdas: name the real class
        return t;
    }

    // ---- Checks ------------------------------------------------------------------------------------------------

    private static bool IsGame(TypeReference t)
    {
        var scope = t.Scope switch
        {
            AssemblyNameReference a => a.Name,
            ModuleDefinition m => m.Assembly.Name.Name,
            _ => null,
        };
        return scope != null && _gameAssemblies.Contains(scope);
    }

    private static void CheckType(TypeReference t, string feature, string at)
    {
        switch (t)
        {
            case null: return;
            case GenericParameter: return;
            case GenericInstanceType g:
                CheckType(g.ElementType, feature, at);
                foreach (var a in g.GenericArguments) CheckType(a, feature, at);
                return;
            case TypeSpecification s: CheckType(s.ElementType, feature, at); return;
        }
        if (!IsGame(t)) return;
        string key = "T:" + t.FullName;
        Checked.Add(key);
        if (Problems.TryGetValue(key, out var known)) { known.UsedIn.Add(at); known.Features.Add(feature); return; }
        if (Resolve(t) != null) return;
        var p = Add(key, feature, "type", $"{t.FullName}  [{t.Scope.Name}]", at);
        p.Suggestions = SuggestType(t);
    }

    private static void CheckMethod(MethodReference m, string feature, string at)
    {
        if (m is GenericInstanceMethod gm)
        {
            foreach (var a in gm.GenericArguments) CheckType(a, feature, at);
            m = gm.ElementMethod;
        }
        CheckType(m.DeclaringType, feature, at);
        if (m is MethodDefinition || !IsGame(m.DeclaringType.GetElementType())) return;
        CheckType(m.ReturnType, feature, at);
        foreach (var p in m.Parameters) CheckType(p.ParameterType, feature, at);

        string key = "M:" + m.FullName;
        Checked.Add(key);
        if (Problems.TryGetValue(key, out var known)) { known.UsedIn.Add(at); known.Features.Add(feature); return; }
        var owner = Resolve(m.DeclaringType);
        if (owner == null) return; // reported as a missing type
        MethodDefinition found = null;
        try { found = m.Resolve(); } catch (AssemblyResolutionException) { }
        if (found != null) return;
        var pr = Add(key, feature, m.Name.StartsWith("get_") || m.Name.StartsWith("set_") ? "property" : "method",
                     $"{Short(m.DeclaringType)}.{Describe(m)}", at);
        pr.Suggestions = SuggestMethod(owner, m);
    }

    private static void CheckField(FieldReference f, string feature, string at)
    {
        CheckType(f.DeclaringType, feature, at);
        if (f is FieldDefinition || !IsGame(f.DeclaringType.GetElementType())) return;
        CheckType(f.FieldType, feature, at);
        string key = "F:" + f.FullName;
        Checked.Add(key);
        if (Problems.TryGetValue(key, out var known)) { known.UsedIn.Add(at); known.Features.Add(feature); return; }
        var owner = Resolve(f.DeclaringType);
        if (owner == null) return;
        FieldDefinition found = null;
        try { found = f.Resolve(); } catch (AssemblyResolutionException) { }
        if (found != null) return;
        var pr = Add(key, feature, "field", $"{Short(f.DeclaringType)}.{f.Name} ({Short(f.FieldType)})", at);
        pr.Suggestions = SuggestMember(owner, f.Name, owner.Fields.Select(x => (x.Name, $"field {x.Name} ({Short(x.FieldType)})"))
            .Concat(owner.Properties.Select(x => (x.Name, $"property {x.Name} ({Short(x.PropertyType)})"))));
    }

    /// <summary>[HarmonyPatch(typeof(X), "Method")]: the method is named by a string (or nameof), not referenced.</summary>
    private static void CheckHarmony(IEnumerable<CustomAttribute> attrs, IEnumerable<CustomAttribute> classAttrs, MethodDefinition patch,
                                     string feature, string at)
    {
        TypeReference target = null;
        string method = null;
        foreach (var a in (classAttrs ?? Enumerable.Empty<CustomAttribute>()).Concat(attrs))
        {
            if (a.AttributeType.Name != "HarmonyPatch") continue;
            foreach (var arg in a.ConstructorArguments)
            {
                if (arg.Value is TypeReference tr) target = tr;
                else if (arg.Value is string s) method = s;
            }
        }
        if (classAttrs == null || target == null || method == null || !IsGame(target)) return;
        string key = $"H:{target.FullName}::{method}";
        Checked.Add(key);
        if (Problems.TryGetValue(key, out var known)) { known.UsedIn.Add(at); known.Features.Add(feature); return; }
        var owner = Resolve(target);
        if (owner == null) { CheckType(target, feature, at); return; }
        for (var t = owner; t != null; t = t.BaseType == null ? null : Resolve(t.BaseType))
            if (t.Methods.Any(m => m.Name == method)) return;
        var p = Add(key, feature, "patched method", $"{Short(target)}.{method}", at);
        // Harmony hands the patch the original's arguments by name: a method with all of those names is the best bet.
        var wanted = patch.Parameters.Select(x => x.Name).Where(n => !n.StartsWith("__")).ToList();
        string n = Norm(method);
        p.Suggestions = owner.Methods.Where(m => !m.IsSpecialName && !m.IsConstructor)
            .Select(m => (m, Score: Similarity(n, Norm(m.Name)) +
                                    (wanted.Count > 0 && wanted.All(w => m.Parameters.Any(q => q.Name == w)) ? 0.3 : 0)))
            .Where(c => c.Score >= 0.5)
            .OrderByDescending(c => c.Score)
            .Select(c => "method " + Describe(c.m)).Distinct().Take(4).ToList();
    }

    private static void CheckByName(string typeName, string member)
    {
        string key = $"N:{typeName}::{member}";
        Checked.Add(key);
        var asm = _resolver.Resolve(new AssemblyNameReference("Assembly-CSharp", null));
        var t = asm.MainModule.GetType(typeName);
        if (t == null)
        {
            key = "N:" + typeName;
            Checked.Add(key);
            if (Problems.ContainsKey(key)) return;
            var p = Add(key, "Harvest", "type (looked up by name)", typeName, "Harvest.FieldOffset");
            p.Suggestions = SuggestTypeName(typeName.Split('.', '/').Last(), typeName.Replace('/', '.'));
            return;
        }
        if (t.Fields.Any(f => f.Name == member)) return;
        var pr = Add(key, "Harvest", "field (looked up by name)", $"{t.Name}.{member}", "Harvest.FieldOffset");
        pr.Suggestions = SuggestMember(t, member, t.Fields.Select(f => (f.Name, "field " + f.Name)));
    }

    private static Problem Add(string key, string feature, string what, string missing, string at)
    {
        var p = new Problem { Feature = feature, What = what, Missing = missing };
        p.UsedIn.Add(at);
        p.Features.Add(feature);
        Problems[key] = p;
        return p;
    }

    private static TypeDefinition Resolve(TypeReference t)
    {
        try { return t.Resolve(); }
        catch (AssemblyResolutionException) { return null; }
    }

    // ---- Suggestions -------------------------------------------------------------------------------------------

    private static List<string> SuggestMethod(TypeDefinition owner, MethodReference m)
    {
        var all = Hierarchy(owner).SelectMany(t => t.Methods).ToList();
        var sameName = all.Where(x => x.Name == m.Name).Select(x => "signature changed: " + Describe(x)).ToList();
        if (sameName.Count > 0) return sameName.Take(4).ToList();

        // Il2CppInterop turns game fields into properties: a get_X that's gone may be a renamed field. Compare like
        // with like (getters with getters), and rank a matching signature above a merely similar name.
        string kind = Accessor(m.Name), bare = kind == "" ? m.Name : m.Name[4..];
        string sig = Signature(m);
        return all.Where(x => !x.IsConstructor && Accessor(x.Name) == kind)
            .Select(x => (x, Score: Similarity(Norm(bare), Norm(kind == "" ? x.Name : x.Name[4..])) + (Signature(x) == sig ? 0.3 : 0)))
            .Where(c => c.Score >= 0.5)
            .OrderByDescending(c => c.Score)
            .Select(c => (Signature(c.x) == sig ? "same signature: " : "") + Describe(c.x))
            .Distinct().Take(4).ToList();
    }

    private static string Accessor(string name) => name.StartsWith("get_") ? "get_" : name.StartsWith("set_") ? "set_" : "";

    private static string Signature(MethodReference m)
        => $"{m.ReturnType.FullName}({string.Join(",", m.Parameters.Select(p => p.ParameterType.FullName))})";

    /// <summary>Case and leading underscores don't count: _collectedCarrots and CollectedCarrots are the same name.</summary>
    private static string Norm(string name)
    {
        const string ptr = "NativeFieldInfoPtr_"; // Il2CppInterop's prefix: compare what follows it
        if (name.StartsWith(ptr)) name = name[ptr.Length..];
        return name.TrimStart('_').ToLowerInvariant();
    }

    private static List<string> SuggestMember(TypeDefinition owner, string name, IEnumerable<(string Name, string Text)> candidates)
        => SuggestByName(name, candidates);

    private static List<string> SuggestByName(string name, IEnumerable<(string Name, string Text)> candidates)
    {
        string n = Norm(name);
        return candidates
            .Select(c => (c.Text, Score: Similarity(n, Norm(c.Name))))
            .Where(c => c.Score >= 0.5)
            .OrderByDescending(c => c.Score)
            .Select(c => c.Text).Distinct().Take(4).ToList();
    }

    private static List<string> SuggestType(TypeReference t) => SuggestTypeName(t.Name, t.FullName);

    private static List<string> SuggestTypeName(string name, string fullName)
    {
        _allGameTypes ??= _gameAssemblies
            .Select(a => { try { return _resolver.Resolve(new AssemblyNameReference(a, null)); } catch { return null; } })
            .Where(a => a != null)
            .SelectMany(a => a.MainModule.GetTypes())
            .Where(x => !x.Name.StartsWith("<"))
            .ToList();
        var moved = _allGameTypes.Where(x => x.Name == name && x.FullName != fullName)
            .Select(x => $"moved: {x.FullName}  [{x.Module.Assembly.Name.Name}]").ToList();
        if (moved.Count > 0) return moved.Take(4).ToList();
        string n = name.ToLowerInvariant();
        return _allGameTypes
            .Select(x => (x, Score: Similarity(n, x.Name.ToLowerInvariant())))
            .Where(c => c.Score >= 0.6)
            .OrderByDescending(c => c.Score)
            .Select(c => $"{c.x.FullName}  [{c.x.Module.Assembly.Name.Name}]").Distinct().Take(4).ToList();
    }

    private static IEnumerable<TypeDefinition> Hierarchy(TypeDefinition t)
    {
        for (int depth = 0; t != null && depth < 20; depth++)
        {
            yield return t;
            t = t.BaseType == null ? null : Resolve(t.BaseType);
        }
    }

    /// <summary>0..1: 1 for equal names; one containing the other or a small edit distance scores high.</summary>
    private static double Similarity(string a, string b)
    {
        if (a == b) return 1;
        if (a.Length >= 4 && b.Length >= 4 && (a.Contains(b) || b.Contains(a)))
            return 0.7 + 0.2 * Math.Min(a.Length, b.Length) / Math.Max(a.Length, b.Length);
        int d = Levenshtein(a, b);
        return 1.0 - (double)d / Math.Max(a.Length, b.Length);
    }

    private static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    // ---- Formatting --------------------------------------------------------------------------------------------

    private static string Short(TypeReference t) => t switch
    {
        GenericInstanceType g => $"{Strip(g.ElementType.Name)}<{string.Join(", ", g.GenericArguments.Select(Short))}>",
        ArrayType a => Short(a.ElementType) + "[]",
        ByReferenceType r => "ref " + Short(r.ElementType),
        _ => t.Namespace is "System" ? Keyword(t.Name) : t.Name,
    };

    private static string Strip(string generic) => generic.Contains('`') ? generic[..generic.IndexOf('`')] : generic;

    private static string Keyword(string name) => name switch
    {
        "Void" => "void", "Boolean" => "bool", "Int32" => "int", "Int64" => "long", "Single" => "float",
        "Double" => "double", "String" => "string", "Byte" => "byte", "UInt32" => "uint", "Object" => "object",
        _ => name,
    };

    private static string Describe(MethodReference m)
        => $"{m.Name}({string.Join(", ", m.Parameters.Select(p => Short(p.ParameterType)))}) : {Short(m.ReturnType)}";
}
