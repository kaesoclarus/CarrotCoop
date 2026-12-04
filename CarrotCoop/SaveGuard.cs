using System;
using System.IO;
using System.Linq;

namespace CarrotCoop;

/// <summary>
/// Keeps your own world save safe.
///
/// Joining someone copies the host's progress into your game, and the game autosaves that into your World.bin. So
/// the moment you become a joiner (before anything from the host arrives) your World.bin is copied aside, and the
/// next time the game starts it's put back before the game loads it. The co-op copy is kept too.
///
/// Also, every launch keeps a rotating backup of World.bin, in case anything ever goes wrong.
///
/// Files live in the game's save folder under "CarrotCoop" (e.g. %USERPROFILE%\AppData\LocalLow\OWN IT SOLUTIONS\
/// Quadrillion Carrots Demo\CarrotCoop).
/// </summary>
internal static class SaveGuard
{
    private const string WorldFile = "World.bin";
    private const int KeepBackups = 5;

    private static string _gameDir;   // ...\Game (where World.bin lives)
    private static string _ourDir;    // ...\CarrotCoop
    private static bool _protected;

    private static string Marker => Path.Combine(_ourDir, "joined-as-guest.txt");
    private static string SoloCopy => Path.Combine(_ourDir, "your-own-World.bin");
    private static string KeepMarker => Path.Combine(_ourDir, "keep-coop-world.txt");

    /// <summary>We joined someone this session (our own save is set aside).</summary>
    public static bool Joined => _protected && _ourDir != null && File.Exists(Marker);

    /// <summary>
    /// A joiner's choice: next launch, keep the co-op world as your save instead of putting your own back. Your own
    /// is kept in the CarrotCoop folder either way.
    /// </summary>
    public static bool KeepCoopWorld
    {
        get => _ourDir != null && File.Exists(KeepMarker);
        set
        {
            if (_ourDir == null || value == KeepCoopWorld) return;
            if (value) File.WriteAllText(KeepMarker, $"Chosen at {DateTime.Now:u}: keep the co-op world as your save next launch.\n");
            else File.Delete(KeepMarker);
            Plugin.Logger.LogInfo($"SaveGuard: next launch {(value ? "keeps the co-op world" : "puts your own world back")}.");
        }
    }

    /// <summary>Call once at startup (before the game loads its save). Returns a message for the player, or null.</summary>
    public static string Startup(string persistentDataPath)
    {
        // The game loads its save a few seconds into startup ("Loading default state..." in Player.log); this time
        // shows we ran before that.
        Plugin.Logger.LogInfo($"SaveGuard: running {UnityEngine.Time.realtimeSinceStartup:0.0} s after game start.");
        _gameDir = Path.Combine(persistentDataPath, "Game");
        _ourDir = Path.Combine(persistentDataPath, "CarrotCoop");
        Directory.CreateDirectory(_ourDir);
        var world = Path.Combine(_gameDir, WorldFile);

        string message = null;
        if (File.Exists(Marker) && File.Exists(SoloCopy) && File.Exists(KeepMarker) && File.Exists(world))
        {
            // Last session we joined someone and chose to keep that world: our old one goes to the side.
            var old = Path.Combine(_ourDir, $"your-old-World-{Stamp()}.bin");
            File.Move(SoloCopy, old, overwrite: true);
            File.Delete(Marker);
            File.Delete(KeepMarker);
            Prune("your-old-World-*.bin", 5);
            message = "CarrotCoop: kept the co-op world as your save. Your old one is in the CarrotCoop save folder.";
            Plugin.Logger.LogInfo($"SaveGuard: kept the co-op world; your old save is {old}.");
        }
        else if (File.Exists(Marker) && File.Exists(SoloCopy))
        {
            // Last session we joined someone: put our own world back.
            if (File.Exists(world))
                File.Copy(world, Path.Combine(_ourDir, $"last-coop-World-{Stamp()}.bin"), overwrite: true);
            Directory.CreateDirectory(_gameDir);
            File.Copy(SoloCopy, world, overwrite: true);
            File.Delete(Marker);
            Prune("last-coop-World-*.bin", 3);
            message = "CarrotCoop: restored your own save (you joined someone last time).";
            Plugin.Logger.LogInfo($"SaveGuard: restored {world} from {SoloCopy}.");
        }
        else if (File.Exists(Marker)) File.Delete(Marker);
        if (File.Exists(KeepMarker) && !File.Exists(Marker)) File.Delete(KeepMarker);

        // Rotating safety backup.
        if (File.Exists(world))
        {
            File.Copy(world, Path.Combine(_ourDir, $"backup-World-{Stamp()}.bin"), overwrite: true);
            Prune("backup-World-*.bin", KeepBackups);
        }
        return message;
    }

    /// <summary>Call every frame before network messages are processed. The first time we're a joiner, set our save aside.</summary>
    public static void BeforeJoining()
    {
        if (_protected || _ourDir == null) return;
        _protected = true;
        var world = Path.Combine(_gameDir, WorldFile);
        if (!File.Exists(world)) { Plugin.Logger.LogInfo("SaveGuard: no World.bin yet; nothing to protect."); return; }
        File.Copy(world, SoloCopy, overwrite: true);
        File.WriteAllText(Marker, $"Joined as a guest at {DateTime.Now:u}. Your own World.bin is in {SoloCopy} and is put back next launch.\n");
        Plugin.Logger.LogInfo($"SaveGuard: your own save was copied to {SoloCopy}; it's restored next time the game starts.");
    }

    internal enum Back { Off, Restored, Fresh, KeptCoop }

    /// <summary>
    /// The host left: put our own world back now instead of at the next launch (call from the main menu, after the
    /// co-op world has been saved on the way out). Fresh: we had no world of our own, so the co-op copy is set aside
    /// and the caller starts a new game. KeptCoop: the player chose to keep the co-op world (that happens at the next
    /// launch as before).
    /// </summary>
    public static Back RestoreNow()
    {
        if (_ourDir == null || !_protected) return Back.Off;
        var world = Path.Combine(_gameDir, WorldFile);
        if (File.Exists(KeepMarker)) return Back.KeptCoop;
        if (File.Exists(world)) File.Copy(world, Path.Combine(_ourDir, $"last-coop-World-{Stamp()}.bin"), overwrite: true);
        Prune("last-coop-World-*.bin", 3);
        Back result;
        if (File.Exists(Marker) && File.Exists(SoloCopy))
        {
            File.Copy(SoloCopy, world, overwrite: true);
            result = Back.Restored;
        }
        else
        {
            if (File.Exists(world)) File.Delete(world); // it was only ever the host's world
            result = Back.Fresh;
        }
        if (File.Exists(Marker)) File.Delete(Marker);
        _protected = false; // joining someone again sets it aside again
        Plugin.Logger.LogInfo($"SaveGuard: the host left; {(result == Back.Restored ? "your own world is back" : "you had no world of your own: starting a new one")}.");
        return result;
    }

    private static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss");

    private static void Prune(string pattern, int keep)
    {
        foreach (var f in new DirectoryInfo(_ourDir).GetFiles(pattern).OrderByDescending(f => f.Name).Skip(keep))
            f.Delete();
    }
}
