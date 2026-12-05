using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using BepInEx;
using BepInEx.Logging;

namespace CarrotCoop.Updater;

/// <summary>
/// After a game update, rebuilds BepInEx's interop files (the mod's view of the game's code) for the new version, the
/// same way the installer does: the Cpp2IL nightly reads the game, InteropGen turns that into the interop DLLs.
/// BepInEx can't do this itself for this Unity version (its bundled Cpp2IL is too old), so it's switched off in
/// BepInEx.cfg and done here.
///
/// Runs from the updater's constructor: BepInEx creates patchers before it reads the interop folder, so the new files
/// are the ones this launch loads. Takes a few minutes, once per game update. The tools live in BepInEx\CarrotCoop-tools
/// (the installer puts them there; an install from before that downloads them from the release, CarrotCoop-tools.zip).
/// If it fails, the old files stay, the mod warns in game as before, and it isn't tried again for the same game version
/// (delete BepInEx\cache\carrotcoop-interop-failed.txt to retry).
/// </summary>
internal static class InteropRefresh
{
    internal const string StampFile = "carrotcoop-gameassembly.sha256";
    private const string ToolsAsset = "CarrotCoop-tools.zip";
    private const long MaxToolsDownload = 200L * 1024 * 1024;
    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(20);

    public static void Run(ManualLogSource log, string repo, bool mayDownload)
    {
        string bep = Paths.BepInExRootPath;
        string game = Paths.GameRootPath;
        string interop = Path.Combine(bep, "interop");
        string stamp = Path.Combine(interop, StampFile);
        if (!File.Exists(stamp)) return; // not set up by the CarrotCoop installer: leave it alone

        string cache = Path.Combine(bep, "cache");
        string hash = Sha256(Path.Combine(game, "GameAssembly.dll"));
        if (string.Equals(File.ReadAllText(stamp).Trim(), hash, StringComparison.OrdinalIgnoreCase))
        {
            CleanUp(interop, cache);
            if (!File.Exists(Path.Combine(interop, BepInExHashFile))) WriteBepInExHash(log, interop); // set up before this existed
            return;
        }

        Directory.CreateDirectory(cache);
        string failed = Path.Combine(cache, "carrotcoop-interop-failed.txt");
        if (File.Exists(failed) && File.ReadAllText(failed).Trim().StartsWith(hash, StringComparison.OrdinalIgnoreCase))
        {
            log.LogWarning("The game was updated, and rebuilding CarrotCoop's game files for it failed last time. " +
                           $"Run the CarrotCoop installer again, or delete {failed} to try again at the next launch.");
            return;
        }

        log.LogMessage("The game was updated: setting CarrotCoop up for the new version. This takes a few minutes, once; " +
                       "the game starts when it's done.");
        var sw = Stopwatch.StartNew();
        try
        {
            string tools = EnsureTools(bep, repo, mayDownload, log);
            Rebuild(log, game, bep, interop, tools);
            File.WriteAllText(stamp, hash);
            WriteBepInExHash(log, interop);
            try { File.Delete(failed); } catch { }
            log.LogMessage($"CarrotCoop is set up for the new game version ({sw.Elapsed.TotalMinutes:0.0} min).");
        }
        catch (Exception e)
        {
            log.LogError($"Couldn't set CarrotCoop up for the new game version: {e.Message}. The mod may not work until " +
                         "you run the CarrotCoop installer again.");
            try { File.WriteAllText(failed, hash + "\n" + e); } catch { }
        }
    }

    // ---- Tools ---------------------------------------------------------------------------------------------

    private static string EnsureTools(string bep, string repo, bool mayDownload, ManualLogSource log)
    {
        string dir = Path.Combine(bep, "CarrotCoop-tools");
        if (HasTools(dir)) return dir;
        if (!mayDownload) throw new InvalidOperationException($"the setup tools aren't in {dir} (and automatic updates are off)");

        log.LogMessage("Downloading the setup tools (once)...");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CarrotCoop-Updater/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        string json = http.GetStringAsync($"https://api.github.com/repos/{repo}/releases?per_page=15").GetAwaiter().GetResult();
        string url = null;
        Version best = null;
        using (var doc = JsonDocument.Parse(json))
            foreach (var r in doc.RootElement.EnumerateArray())
            {
                if (r.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
                if (!Version.TryParse((r.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V'), out var v)) continue;
                if (best != null && v <= best) continue;
                foreach (var a in r.GetProperty("assets").EnumerateArray())
                    if (a.GetProperty("name").GetString() == ToolsAsset)
                    {
                        var u = a.GetProperty("browser_download_url").GetString();
                        if (u != null && u.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) { best = v; url = u; }
                    }
            }
        if (url == null) throw new InvalidOperationException($"no release has {ToolsAsset}");

        using var dl = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        dl.DefaultRequestHeaders.UserAgent.ParseAdd("CarrotCoop-Updater/1.0");
        var bytes = dl.GetByteArrayAsync(url).GetAwaiter().GetResult();
        if (bytes.Length > MaxToolsDownload) throw new InvalidDataException("the tools download is unexpectedly large");
        InstallTools(bytes, dir);
        return dir;
    }

    /// <summary>Unpack CarrotCoop-tools.zip (Cpp2IL\..., InteropGen\...) into dir, replacing what's there.</summary>
    internal static void InstallTools(byte[] bytes, string dir)
    {
        string tmp = dir + ".new";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        using (var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
            foreach (var e in zip.Entries)
            {
                if (string.IsNullOrEmpty(e.Name)) continue;
                var name = e.FullName.Replace('\\', '/');
                if (name.Contains("..") || !(name.StartsWith("Cpp2IL/") || name.StartsWith("InteropGen/")))
                    throw new InvalidDataException($"the tools download contains an unexpected file ({name})");
                var target = Path.GetFullPath(Path.Combine(tmp, name));
                if (!target.StartsWith(Path.GetFullPath(tmp) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("bad path in the tools download");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                e.ExtractToFile(target, overwrite: true);
            }
        if (!HasTools(tmp)) throw new InvalidDataException("the tools download is incomplete");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.Move(tmp, dir);
    }

    private static bool HasTools(string dir) =>
        File.Exists(Path.Combine(dir, "Cpp2IL", "Cpp2IL.exe")) && File.Exists(Path.Combine(dir, "InteropGen", "InteropGen.exe"));

    // ---- Rebuild -------------------------------------------------------------------------------------------

    private static void Rebuild(ManualLogSource log, string game, string bep, string interop, string tools)
    {
        string work = Path.Combine(bep, "cache", "CarrotCoop-interop");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        string dummy = Path.Combine(work, "dummy"), stage = Path.Combine(work, "staging");
        Directory.CreateDirectory(dummy);
        Directory.CreateDirectory(stage);
        string logFile = Path.Combine(work, "setup.log");

        string exeName = Path.GetFileNameWithoutExtension(Paths.ExecutablePath);
        string cpp2il = Path.Combine(tools, "Cpp2IL", "Cpp2IL.exe");
        string gen = Path.Combine(tools, "InteropGen", "InteropGen.exe");
        string unityLibs = Path.Combine(bep, "unity-libs");
        if (!Directory.Exists(unityLibs)) throw new DirectoryNotFoundException($"{unityLibs} is missing");

        log.LogMessage("1/3 Reading the game's code (Cpp2IL)...");
        // attributeinjector adds the field offsets; without it every struct field reads as offset 0.
        Exec(cpp2il, Path.GetDirectoryName(cpp2il), logFile,
            "--game-path", game, "--exe-name", exeName, "--use-processor", "attributeinjector", "--output-as", "dummydll", "--output-to", dummy);
        log.LogMessage("2/3 Generating the interop files...");
        Exec(gen, Path.GetDirectoryName(gen), logFile, dummy, Path.Combine(game, "GameAssembly.dll"), unityLibs, stage);
        log.LogMessage("3/3 Fixing duplicate type names...");
        Exec(gen, Path.GetDirectoryName(gen), logFile, "--fix-dupes", stage);
        foreach (var f in Directory.GetFiles(stage, "*.bak")) File.Delete(f);

        var made = Directory.GetFiles(stage, "*.dll");
        if (made.Length < 20 || !File.Exists(Path.Combine(stage, "Assembly-CSharp.dll")))
            throw new InvalidDataException($"only {made.Length} interop files were made (see {logFile})");

        // Swap in. Nothing has loaded them yet at this point, but if a file is held anyway, rename it out of the way.
        string old = Path.Combine(work, "old");
        Directory.CreateDirectory(old);
        foreach (var f in Directory.GetFiles(interop, "*.dll"))
        {
            try { File.Move(f, Path.Combine(old, Path.GetFileName(f))); }
            catch (IOException) { File.Move(f, f + ".old"); }
        }
        foreach (var f in made) File.Copy(f, Path.Combine(interop, Path.GetFileName(f)), overwrite: true);
        Directory.Delete(dummy, true);
        Directory.Delete(stage, true);
        log.LogInfo($"Installed {made.Length} interop files; the previous ones are in {old}.");
    }

    /// <summary>The previous files, kept for one launch in case the swap went wrong.</summary>
    private static void CleanUp(string interop, string cache)
    {
        try
        {
            foreach (var f in Directory.GetFiles(interop, "*.old")) File.Delete(f);
            var work = Path.Combine(cache, "CarrotCoop-interop");
            if (Directory.Exists(work)) Directory.Delete(work, true);
        }
        catch { }
    }

    private static void Exec(string exe, string cwd, string logFile, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var writer = new StreamWriter(logFile, append: true) { AutoFlush = true };
        writer.WriteLine($"> {Path.GetFileName(exe)} {string.Join(" ", args)}");
        using var p = new Process { StartInfo = psi };
        object gate = new();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (gate) writer.WriteLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (gate) writer.WriteLine(e.Data); };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit((int)StepTimeout.TotalMilliseconds))
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException($"{Path.GetFileName(exe)} took too long (see {logFile})");
        }
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(exe)} failed with exit code {p.ExitCode} (see {logFile})");
    }

    // ---- BepInEx's own "up to date" check -------------------------------------------------------------------

    internal const string BepInExHashFile = "assembly-hash.txt";

    /// <summary>
    /// BepInEx compares a hash of the game with interop\assembly-hash.txt at every launch and, with its own generator
    /// switched off, warns "Interop assemblies are possibly out of date" when they differ. It only writes that file
    /// when it generates the files itself, so after we generate them, write it for it. Only quiets the warning:
    /// a failure here is logged and changes nothing else.
    /// </summary>
    private static void WriteBepInExHash(ManualLogSource log, string interop)
    {
        try
        {
            string h = BepInExHash();
            if (string.IsNullOrEmpty(h)) return;
            File.WriteAllText(Path.Combine(interop, BepInExHashFile), h);
        }
        catch (Exception e) { log.LogWarning($"Couldn't note the interop files as current for BepInEx ({e.Message}); harmless."); }
    }

    /// <summary>BepInEx's own Il2CppInteropManager.ComputeHash, else the same calculation done here.</summary>
    private static string BepInExHash()
    {
        try
        {
            var t = Type.GetType("BepInEx.Unity.IL2CPP.Il2CppInteropManager, BepInEx.Unity.IL2CPP");
            var m = t?.GetMethod("ComputeHash", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic |
                                                System.Reflection.BindingFlags.Public, null, Type.EmptyTypes, null);
            if (m != null && m.ReturnType == typeof(string) && m.Invoke(null, null) is string s && s.Length == 32) return s;
        }
        catch { }
        return ComputeBepInExHash(Paths.GameRootPath, Path.Combine(Paths.BepInExRootPath, "unity-libs"), Path.Combine(Paths.BepInExRootPath, "core"));
    }

    /// <summary>MD5 of GameAssembly.dll, then each unity-libs DLL's name and bytes, then the versions of the generator
    /// and Cpp2IL that BepInEx ships, as lowercase hex (as BepInEx 6 computes it).</summary>
    internal static string ComputeBepInExHash(string game, string unityLibs, string core)
    {
        using var md5 = MD5.Create();
        void Bytes(byte[] b) => md5.TransformBlock(b, 0, b.Length, b, 0);
        void Str(string s) => Bytes(System.Text.Encoding.UTF8.GetBytes(s));
        Bytes(File.ReadAllBytes(Path.Combine(game, "GameAssembly.dll")));
        if (Directory.Exists(unityLibs))
            foreach (var f in Directory.EnumerateFiles(unityLibs, "*.dll", SearchOption.TopDirectoryOnly))
            {
                Str(Path.GetFileName(f));
                Bytes(File.ReadAllBytes(f));
            }
        Str(System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(core, "Il2CppInterop.Generator.dll")).Version!.ToString());
        Str(System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(core, "Cpp2IL.Core.dll")).Version!.ToString());
        md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(md5.Hash!).ToLowerInvariant();
    }

    private static string Sha256(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }
}
