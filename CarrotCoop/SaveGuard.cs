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
        if (File.Exists(Marker) && File.Exists(SoloCopy))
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

    private static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss");

    private static void Prune(string pattern, int keep)
    {
        foreach (var f in new DirectoryInfo(_ourDir).GetFiles(pattern).OrderByDescending(f => f.Name).Skip(keep))
            f.Delete();
    }
}
