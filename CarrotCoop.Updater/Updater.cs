using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Preloader.Core.Patching;
using Mono.Cecil;

namespace CarrotCoop.Updater;

/// <summary>
/// Keeps CarrotCoop up to date. Runs when the game starts, before any mod is loaded: asks GitHub for the newest
/// CarrotCoop release, and if it's newer than the installed one, downloads its small update package
/// (CarrotCoop-update.zip) and puts the new files in place, so this launch already runs the new version. Offline, or
/// GitHub slow or down: the game starts as it is after a few seconds at most.
/// The update only writes files under BepInEx\plugins\CarrotCoop and BepInEx\patchers\CarrotCoop.
/// Before that, after a game update, it rebuilds BepInEx\interop for the new version (InteropRefresh).
/// </summary>
[PatcherPluginInfo("kaesoclarus.carrotcoop.updater", "CarrotCoop Updater", "1.0.0")]
public class Updater : BasePatcher
{
    private const string Asset = "CarrotCoop-update.zip";
    private const long MaxDownload = 50L * 1024 * 1024;
    private static readonly string[] AllowedDirs = { "plugins/CarrotCoop/", "patchers/CarrotCoop/" };

    public Updater()
    {
        // Before BepInEx reads the interop folder (it creates patchers first): after a game update, rebuild it now so
        // this launch already loads the new files.
        try
        {
            var auto = Config.Bind("Updates", "AutoUpdate", true, "Check for a newer CarrotCoop when the game starts and install it.");
            var repo = Config.Bind("Updates", "Repository", "kaesoclarus/CarrotCoop", "GitHub repository the updates come from (owner/name).");
            InteropRefresh.Run(Log, repo.Value.Trim(), auto.Value);
        }
        catch (Exception e) { Log.LogWarning($"Couldn't check whether the game was updated: {e.Message}"); }
    }

    public override void Initialize()
    {
        try { Run(); }
        catch (Exception e) { Log.LogWarning($"Couldn't check for a CarrotCoop update: {e.Message}"); }
    }

    private void Run()
    {
        var auto = Config.Bind("Updates", "AutoUpdate", true, "Check for a newer CarrotCoop when the game starts and install it.");
        var testing = Config.Bind("Updates", "IncludeTesting", true, "Also install testing (pre-release) versions.");
        var repo = Config.Bind("Updates", "Repository", "kaesoclarus/CarrotCoop", "GitHub repository the updates come from (owner/name).");
        CleanUpOld();
        if (!auto.Value) { Log.LogInfo("Automatic updates are off (Updates/AutoUpdate)."); return; }

        string plugin = Path.Combine(Paths.BepInExRootPath, "plugins", "CarrotCoop", "CarrotCoop.dll");
        var installed = InstalledVersion(plugin);
        if (installed == null) { Log.LogInfo("CarrotCoop isn't installed here; nothing to update."); return; }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CarrotCoop-Updater/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        string json = http.GetStringAsync($"https://api.github.com/repos/{repo.Value.Trim()}/releases?per_page=15").GetAwaiter().GetResult();
        var (version, url) = Newest(json, testing.Value);
        if (version == null || version <= installed)
        {
            Log.LogInfo($"CarrotCoop {installed} is up to date.");
            return;
        }

        Log.LogMessage($"Updating CarrotCoop {installed} -> {version}...");
        using var dl = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        dl.DefaultRequestHeaders.UserAgent.ParseAdd("CarrotCoop-Updater/1.0");
        var bytes = dl.GetByteArrayAsync(url).GetAwaiter().GetResult();
        if (bytes.Length > MaxDownload) throw new InvalidDataException("the update is unexpectedly large");
        int written = Apply(bytes);
        File.WriteAllText(Path.Combine(Paths.BepInExRootPath, "CarrotCoop-updated.txt"), $"{installed} {version}");
        Log.LogMessage($"CarrotCoop updated to {version} ({written} file(s)).");
    }

    /// <summary>The version in the installed plugin's [BepInPlugin] attribute, read without loading it.</summary>
    private static Version InstalledVersion(string path)
    {
        if (!File.Exists(path)) return null;
        using var asm = AssemblyDefinition.ReadAssembly(path);
        foreach (var t in asm.MainModule.Types)
            foreach (var a in t.CustomAttributes)
                if (a.AttributeType.Name == "BepInPlugin" && a.ConstructorArguments.Count >= 3 &&
                    Version.TryParse(a.ConstructorArguments[2].Value as string, out var v))
                    return v;
        return null;
    }

    /// <summary>The newest release that has an update package: (version, download URL).</summary>
    private static (Version, string) Newest(string json, bool includeTesting)
    {
        Version best = null;
        string url = null;
        using var doc = JsonDocument.Parse(json);
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (r.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
            if (!includeTesting && r.TryGetProperty("prerelease", out var p) && p.GetBoolean()) continue;
            var tag = r.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var v)) continue;
            if (best != null && v <= best) continue;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
                if (a.GetProperty("name").GetString() == Asset)
                {
                    var u = a.GetProperty("browser_download_url").GetString();
                    if (u != null && u.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) { best = v; url = u; }
                }
        }
        return (best, url);
    }

    /// <summary>
    /// Put the package's files in place. A file that's in use (this updater itself) can't be overwritten on Windows but
    /// can be renamed: the old one becomes .old (removed next launch) and the new one takes its name.
    /// </summary>
    private int Apply(byte[] zip)
    {
        string root = Path.GetFullPath(Paths.BepInExRootPath);
        var files = new List<(string Path, byte[] Data)>();
        using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
        {
            foreach (var e in archive.Entries)
            {
                if (string.IsNullOrEmpty(e.Name)) continue; // a folder
                var name = e.FullName.Replace('\\', '/');
                if (name.Contains("..") || !AllowedDirs.Any(d => name.StartsWith(d, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"the update contains an unexpected file ({name})");
                var target = Path.GetFullPath(Path.Combine(root, name));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("bad path in the update");
                using var s = e.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                files.Add((target, ms.ToArray()));
            }
        }
        if (!files.Any(f => f.Path.EndsWith(Path.Combine("plugins", "CarrotCoop", "CarrotCoop.dll"), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("the update has no CarrotCoop.dll");

        foreach (var (path, data) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".new";
            File.WriteAllBytes(tmp, data);
            if (File.Exists(path))
            {
                var old = path + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(path, old);
            }
            File.Move(tmp, path);
        }
        return files.Count;
    }

    private static void CleanUpOld()
    {
        foreach (var dir in AllowedDirs)
        {
            var full = Path.Combine(Paths.BepInExRootPath, dir);
            if (!Directory.Exists(full)) continue;
            foreach (var f in Directory.GetFiles(full, "*.old").Concat(Directory.GetFiles(full, "*.new")))
                try { File.Delete(f); } catch { }
        }
    }
}
