using System;
using System.IO;
using System.Linq;
using AsmResolver.DotNet;
using Il2CppInterop.Generator;
using Il2CppInterop.Generator.Runners;
using Microsoft.Extensions.Logging;

// Runs BepInEx's bundled Il2CppInterop generator on dummy DLLs produced by a newer Cpp2IL
// (BepInEx's own Cpp2IL can't read Unity 6000.5 metadata yet).
//
// Usage: InteropGen <dummyDllDir> <gameAssemblyPath> <unityLibsDir> <outputDir>

// Usage: InteropGen --fix-dupes <interopDir>
// Il2CppInterop can emit two types with the same full name (e.g. nested DebuggerProxy types in
// Unity 6.5's MathematicsModule), which .NET refuses to load. Rename all but the first.
if (args.Length == 2 && args[0] == "--fix-dupes")
{
    foreach (var path in Directory.EnumerateFiles(args[1], "*.dll"))
    {
        var module = ModuleDefinition.FromFile(path);
        var seen = new System.Collections.Generic.HashSet<string>();
        int renamed = 0;
        foreach (var type in module.GetAllTypes())
        {
            var key = type.FullName;
            if (seen.Add(key)) continue;
            var baseName = type.Name.Value;
            // Keep the generic arity suffix (`1) at the end so the type stays valid.
            var tick = baseName.IndexOf('`');
            var stem = tick >= 0 ? baseName[..tick] : baseName;
            var arity = tick >= 0 ? baseName[tick..] : "";
            var prefix = type.FullName[..^baseName.Length];
            int n = 2;
            string candidate;
            do candidate = $"{stem}_{n++}{arity}"; while (!seen.Add(prefix + candidate));
            Console.WriteLine($"{Path.GetFileName(path)}: {key} (declared in {type.DeclaringType?.FullName ?? "<top level>"}) -> {candidate}");
            type.Name = candidate;
            renamed++;
        }
        if (renamed > 0)
        {
            var tmp = path + ".fixed";
            module.Write(tmp);
            File.Copy(path, path + ".bak", overwrite: true);
            File.Move(tmp, path, overwrite: true);
        }
    }
    return 0;
}

// Usage: InteropGen --dump-type <dll> <fullTypeName>
// Prints a type's layout (attributes, class size, instance fields with explicit offsets).
if (args.Length == 3 && args[0] == "--dump-type")
{
    var module = ModuleDefinition.FromFile(args[1]);
    var type = module.GetAllTypes().FirstOrDefault(t => t.FullName == args[2]);
    if (type == null) { Console.WriteLine("not found"); return 2; }
    Console.WriteLine($"{type.FullName}  attrs={type.Attributes}  classSize={type.ClassLayout?.ClassSize} pack={type.ClassLayout?.PackingSize}  base={type.BaseType?.FullName}");
    foreach (var a in type.CustomAttributes) Console.WriteLine($"  [attr] {a.Constructor?.DeclaringType?.FullName}");
    foreach (var f in type.Fields)
        Console.WriteLine($"  {(f.IsStatic ? "static " : "")}{f.Signature?.FieldType.FullName} {f.Name}  offset={f.FieldOffset?.ToString() ?? "-"}  attrs={f.Attributes}" +
                          string.Concat(f.CustomAttributes.Select(a => $" [{a.Constructor?.DeclaringType?.Name}{(a.Signature?.FixedArguments.Count > 0 ? "(" + a.Signature.FixedArguments[0].Element + ")" : "")}]")));
    return 0;
}

if (args.Length != 4)
{
    Console.Error.WriteLine("Usage: InteropGen <dummyDllDir> <gameAssemblyPath> <unityLibsDir> <outputDir>");
    return 1;
}

var (dummyDir, gameAssembly, unityLibs, outputDir) = (args[0], args[1], args[2], args[3]);

TrySetLogger(new ConsoleLogger());

var source = Directory.EnumerateFiles(dummyDir, "*.dll")
    .Select(AssemblyDefinition.FromFile)
    .ToList();
Console.WriteLine($"Loaded {source.Count} dummy assemblies.");

Directory.CreateDirectory(outputDir);

var opts = new GeneratorOptions
{
    GameAssemblyPath = gameAssembly,
    Source = source,
    OutputDir = outputDir,
    UnityBaseLibsDir = Directory.Exists(unityLibs) ? unityLibs : null,
    Parallel = true,
};

Il2CppInteropGenerator.Create(opts).AddInteropAssemblyGenerator().Run();

Console.WriteLine($"Done. Wrote {Directory.GetFiles(outputDir, "*.dll").Length} interop assemblies to {outputDir}");
return 0;

// Il2CppInterop logs through a static ILogger in Il2CppInterop.Common; hook it up if present.
static void TrySetLogger(ILogger logger)
{
    var t = Type.GetType("Il2CppInterop.Common.Logger, Il2CppInterop.Common");
    var p = t?.GetProperty("Instance", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
    if (p?.CanWrite == true) p.SetValue(null, logger);
    else
    {
        var f = t?.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                 .FirstOrDefault(x => typeof(ILogger).IsAssignableFrom(x.FieldType));
        f?.SetValue(null, logger);
    }
}

class ConsoleLogger : ILogger
{
    public IDisposable BeginScope<TState>(TState state) => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        Console.WriteLine($"[{logLevel}] {formatter(state, exception)}");
        if (exception != null) Console.WriteLine(exception);
    }
}
