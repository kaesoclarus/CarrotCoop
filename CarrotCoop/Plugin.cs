using System;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using QuadrillionCarrots;
using UnityEngine;

namespace CarrotCoop;

[BepInPlugin(Guid, "CarrotCoop", Version)]
public class Plugin : BasePlugin
{
    public const string Guid = "local.carrotcoop";
    internal static ManualLogSource Logger;
    internal static Peer Net;
    internal static ReliableChannel Reliable;
    internal static bool EconomyEnabled;
    internal static bool UnlocksEnabled;
    internal static bool WorldExtrasEnabled;
    internal static float SendRate;
    internal static string GhostMaterialMode;
    internal static bool HarvestEnabled;
    internal static bool LooseEnabled;
    internal static bool PullsEnabled;
    internal static bool InvitesEnabled;
    internal static bool ProtectJoinerSave;
    internal static bool RobotsEnabled;
    internal static bool BoxesEnabled;
    internal static bool CreaturesEnabled;
    internal static bool FieldsEnabled;
    internal static bool WorldPartsEnabled;
    internal static bool TutorialEnabled;
    internal static bool RobotCarryEnabled;
    internal static bool MapEnabled;
    internal static bool SocialEnabled;
    internal static bool ReplantEnabled;
    internal static bool NoPauseEnabled;
    internal static bool PingsEnabled;
    internal static bool GrenadesEnabled;
    internal static bool SalesEnabled;

    public override void Load()
    {
        Logger = Log;

        var mode = Config.Bind("Network", "Mode", NetMode.Auto,
            "Auto = host your own world; friends join you from their Steam friends list, and when a friend is " +
            "hosting you can press the join key to join them (no other settings needed). " +
            "Host / Join = fixed role (Join connects to HostAddress). " +
            "Echo = single-PC test: your own position comes back as a ghost 3 m to your side. Off = do nothing.").Value;
        var pingKey = Config.Bind("Network", "PingKey", "MiddleMouse",
            "What drops a marker where you're looking, for everyone to see: MiddleMouse, MouseBack, MouseForward, " +
            "or a keyboard key name (e.g. F6).").Value;
        var statusKey = Config.Bind("Network", "StatusKey", "F8",
            "Key that shows/hides the CarrotCoop status panel (players, ping, team wallet, sync counts).").Value;
        var joinKey = Config.Bind("Network", "JoinKey", "F7",
            "Auto mode: key that joins the Steam friend shown in the on-screen prompt (a Unity Input System key name).").Value;
        var transport = Config.Bind("Network", "Transport", Transport.Steam,
            "Steam = connect through Steam (no IP or port forwarding; HostAddress is the host's Steam name or " +
            "SteamID64). Udp = direct connection (HostAddress is an IP; the host may need to forward Port). " +
            "Echo mode always uses Udp.").Value;
        var port = Config.Bind("Network", "Port", 27555, "UDP port the host listens on (Udp transport only).").Value;
        var host = Config.Bind("Network", "HostAddress", "",
            "Join mode only. Steam transport: the host's Steam name as shown in your friends list, or their " +
            "SteamID64. Udp transport: the host's IP address.").Value;
        var allowStrangers = Config.Bind("Network", "AllowStrangers", false,
            "Steam host only: also let players who aren't on your Steam friends list join.").Value;
        SendRate = Config.Bind("Network", "SendRate", 20f, "Position updates sent per second.").Value;
        var maxPlayersEntry = Config.Bind("Network", "MaxPlayers", 8,
            "Most players in one game, the host included (2-8). Only the host's setting matters.");
        // 8 is the default since 0.17.9; a config written before then holds the old default (4). Raise that once.
        try
        {
            var raised = System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "CarrotCoop-maxplayers8.txt");
            if (!System.IO.File.Exists(raised))
            {
                if (maxPlayersEntry.Value == 4) maxPlayersEntry.Value = 8;
                System.IO.File.WriteAllText(raised, "MaxPlayers default raised to 8 (only once; your own setting is kept from now on).");
            }
        }
        catch (Exception e) { Logger.LogWarning($"MaxPlayers: {e.Message}"); }
        var maxPlayers = Math.Clamp(maxPlayersEntry.Value, 2, 8);
        var playerName = Config.Bind("Network", "PlayerName", "",
            "Your name as the other players see it. Empty = your Steam name.").Value;
        GhostMaterialMode = Config.Bind("Ghost", "Material", "Auto",
            "Auto = try URP shaders, then copy a material from the scene. ShaderOnly = skip the scene search. " +
            "Off = leave the default (magenta) material.").Value;

        // Before anything else (and even when the mod is off): put the player's own save back if they joined
        // someone last time, and keep a rolling backup.
        ProtectJoinerSave = Config.Bind("Sync", "ProtectJoinerSave", true,
            "When you join someone, keep your own world save safe: it's set aside and restored the next time the " +
            "game starts, so the host's progress never ends up in your own save.").Value;
        try
        {
            var restored = SaveGuard.Startup(UnityEngine.Application.persistentDataPath);
            if (restored != null) Hud.Show(restored, seconds: 12);
        }
        catch (Exception e) { Logger.LogWarning($"Save backup/restore failed: {e.Message}"); }
        SaveSlots.Enabled = Config.Bind("Saves", "SaveSlots", true,
            "Several worlds: on the main menu, press SaveSlotsKey to pick which one Continue / New Game plays.").Value;
        SaveSlots.Count = Config.Bind("Saves", "SlotCount", 5, "How many save slots (2-9).").Value;
        SaveSlots.SetKey(Config.Bind("Saves", "SaveSlotsKey", "F11", "Opens the save slot list on the main menu.").Value);
        try { SaveSlots.Startup(UnityEngine.Application.persistentDataPath); }
        catch (Exception e) { SaveSlots.Enabled = false; Logger.LogWarning($"Save slots disabled: {e.Message}"); }

        if (mode == NetMode.Off) { Logger.LogInfo("CarrotCoop is off (set Mode in the config)."); return; }

        // Does the game still have everything we use? (Matters after game updates, e.g. demo -> full game.)
        var compat = Compat.Scan(typeof(Plugin).Assembly, IsGameAssembly);
        foreach (var (feature, problems) in compat.Problems)
            foreach (var p in problems.Take(10))
                Logger.LogError($"Compatibility ({feature}): {p}");
        if (compat.Problems.Count == 0)
            Logger.LogInfo($"Compatibility check passed ({compat.Checked} game references).");
        if (!compat.Ok(Compat.Core))
        {
            Logger.LogError("CarrotCoop can't run on this version of the game (see the Compatibility lines above). " +
                            "If the game updated, run Install.ps1 again; if that doesn't help, the mod needs updating.");
            return;
        }
        Hud.Enabled = compat.Ok(Compat.HudFeature);
        if (Hud.Enabled)
        {
            try { StatusPanel.SetKey(statusKey); }
            catch (Exception e) { Logger.LogWarning($"Status panel key: {e.Message}"); }
        }
        if (compat.Problems.Count > 0)
            Hud.Show("CarrotCoop: some features are off because the game changed (details in the log).", warn: true, seconds: 20);
        if (mode == NetMode.Auto && compat.Ok(Compat.Invites))
        {
            try { InvitesEnabled = Invites.SetJoinKey(joinKey); }
            catch (Exception e) { Logger.LogWarning($"Join prompt disabled: {e.Message}"); }
        }

        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var warning = Compat.CheckInteropStamp(Paths.GameRootPath, Path.Combine(Paths.BepInExRootPath, "interop"));
                if (warning != null) Hud.Show(warning, warn: true, seconds: 20);
            }
            catch (Exception e) { Logger.LogWarning($"Couldn't check the game version: {e.Message}"); }
        });

        try
        {
            Net = mode == NetMode.Auto || (transport == Transport.Steam && mode != NetMode.Echo)
                ? new SteamPeer(mode, host, allowStrangers)
                : new UdpPeer(mode, port, host);
        }
        catch (Exception e) { Logger.LogError($"Could not start networking: {e.Message}"); return; }

        Net.MaxPlayers = maxPlayers;
        Reliable = new ReliableChannel(Net)
        {
            OnGiveUp = (type, id) => Logger.LogWarning($"Message #{id} ({type}) was never acknowledged; giving up."),
        };

        Connection.Register(Net, Reliable, playerName);
        if (!compat.Ok(Compat.Ghost))
        {
            Ghosts.Enabled = false;
            Logger.LogWarning("Player ghosts disabled (game changed).");
        }

        // Il2CppInterop's ClassInjector doesn't work on Unity 6000.5 yet, so instead of an injected
        // MonoBehaviour we run every frame from the game's own PlayerCharacter.Update.
        var harmony = new Harmony(Guid);
        try { harmony.PatchAll(typeof(PlayerUpdatePatch)); }
        catch (Exception e) { Logger.LogError($"CarrotCoop can't hook the player update (game changed?): {e.Message}"); return; }

        // Joining from the main menu runs from the game's own update (no world, so no player update yet).
        MenuJoin.Enabled = InvitesEnabled && Config.Bind("Network", "MenuJoin", true,
                "On the main menu, show friends who are hosting and join them with the join key (loads your save first).").Value;
        HostLeave.OwnWorld = Config.Bind("Network", "OwnWorldWhenHostLeaves", true,
            "When the host leaves, load your own world right away (instead of waiting at the main menu until the next launch).").Value;
        if (MenuJoin.Enabled || SaveSlots.Enabled || HostLeave.OwnWorld) // these run on the main menu too
        {
            try { harmony.PatchAll(typeof(MenuJoinPatch)); }
            catch (Exception e) { Logger.LogWarning($"Joining from the main menu is off (couldn't hook the game): {e.Message}"); }
        }

        Stats.Enabled = Config.Bind("Sync", "Statistics", true,
            "Count everyone's statistics while playing together (shown with StatsKey; the host keeps them all-time).").Value;
        Stats.SetKey(Config.Bind("Network", "StatsKey", "F10",
            "Key that shows statistics: this session, then all time, then hides them.").Value);
        if (Stats.Enabled)
        {
            try { Stats.Register(Reliable, BepInEx.Paths.ConfigPath); }
            catch (Exception e) { Stats.Enabled = false; Logger.LogWarning($"Statistics are off: {e.Message}"); }
        }
        JoinSpot.Enabled = Config.Bind("Network", "StartAtHost", true,
            "When you join someone, start right beside them instead of where your own save left you.").Value;
        HostLeave.Enabled = Config.Bind("Network", "LeaveWhenHostLeaves", true,
            "When the host quits (or is gone for HostSilentSeconds), everyone else goes back to the main menu.").Value;
        HostLeave.SilentSeconds = Math.Max(10, Config.Bind("Network", "HostSilentSeconds", 45,
            "How long without hearing from the host before giving up on them (LeaveWhenHostLeaves).").Value);
        try { harmony.PatchAll(typeof(HostLeavePatches)); }
        catch (Exception e) { Logger.LogWarning($"Hosts can't tell the others they're leaving (couldn't hook the game): {e.Message}"); }
        try { harmony.PatchAll(typeof(HostQuitPatch)); }
        catch (Exception e) { Logger.LogWarning($"Closing the game won't tell the others (they'll notice after {HostLeave.SilentSeconds:0} s): {e.Message}"); }

        if (Config.Bind("Sync", "Harvest", true, "Sync planted carrots that either player removes.").Value)
        {
            if (!compat.Ok(Compat.Harvest)) Logger.LogWarning("Harvest sync disabled (game changed).");
            else
            {
                try
                {
                    harmony.PatchAll(typeof(HarvestPatches));
                    Reliable.On(MsgType.Harvest, HarvestSync.OnHarvestMessage);
                    Reliable.On(MsgType.HarvestLost, HarvestSync.OnLostMessage);
                    Reliable.On(MsgType.HarvestSnapshot, HarvestSync.OnSnapshotMessage);
                    Reliable.On(MsgType.Hello, HarvestSync.OnHello);
                    HarvestEnabled = true;
                }
                catch (Exception e) { Logger.LogError($"Harvest sync disabled, couldn't hook the game: {e.Message}"); }
                if (HarvestEnabled)
                {
                    // Only so the others can show our pulls flying into our figure; harvest sync works without it.
                    try { harmony.PatchAll(typeof(PullFxPatch)); }
                    catch (Exception e) { Logger.LogWarning($"Other players won't see carrots fly into you: {e.Message}"); }
                }
            }
        }
        if (HarvestEnabled && Config.Bind("Sync", "PullProgress", true,
                "Show carrots other players are pulling rising out of the ground as it happens (pulling together adds up).").Value)
        {
            try { Pulls.Register(Reliable); PullsEnabled = true; }
            catch (Exception e) { Logger.LogError($"Pull progress sharing disabled: {e.Message}"); }
        }
        if (HarvestEnabled && Config.Bind("Sync", "LooseCarrots", true,
                "Share dug-up carrots lying on the ground: everyone sees them, and whoever collects one takes it for everyone.").Value)
        {
            if (!compat.Ok(Compat.LooseFeature)) Logger.LogWarning("Loose carrots aren't shared (game changed).");
            else
            {
                try { LooseCarrots.Register(Reliable); LooseEnabled = true; }
                catch (Exception e) { Logger.LogError($"Loose carrot sharing disabled: {e.Message}"); }
                try { harmony.PatchAll(typeof(RobotCollectPatch)); }
                catch (Exception e) { Logger.LogWarning($"Robots collecting carrots won't show for other players: {e.Message}"); }
            }
        }
        if (Config.Bind("Sync", "Economy", true, "Share coins, keys, mandragoras and upgrade levels (team wallet).").Value)
        {
            if (!compat.Ok(Compat.Economy)) Logger.LogWarning("Economy sync disabled (game changed).");
            else
            {
                Economy.Register(Reliable);
                EconomyEnabled = true;
                try { harmony.PatchAll(typeof(UpgradeBuyPatch)); }
                catch (Exception e) { Logger.LogWarning($"Upgrade refunds off: {e.Message}"); }
                GuestInventory.Enabled = Config.Bind("Sync", "KeepGuestInventory", true,
                    "When you join someone, keep the carrots (and ultimate charge) you carry in their world for the next time you " +
                    "join them (BepInEx/config/CarrotCoop-guest-inventory.txt). Dropped if they start a new game.").Value;
                try { GuestInventory.Init(BepInEx.Paths.ConfigPath); } catch (Exception e) { Logger.LogWarning($"Guest inventory: {e.Message}"); }
            }
        }
        // Before Unlocks, which leaves creatures alone when this is on.
        if (EconomyEnabled && Config.Bind("Sync", "Creatures", true,
                "Share mandragoras and explosive carrots: same ones, same places, seen chasing and fleeing. Needs Economy on.").Value)
        {
            if (!compat.Ok(Compat.CreaturesFeature)) Logger.LogWarning("Creature sync disabled (game changed).");
            else
            {
                Creatures.Register(Net, Reliable); CreaturesEnabled = true;
                try { harmony.PatchAll(typeof(CreatureScreamPatch)); }
                catch (Exception e) { Logger.LogWarning($"Others won't hear a mandragora scream: {e.Message}"); }
                try { harmony.PatchAll(typeof(CreaturePatches)); }
                catch (Exception e) { Logger.LogWarning($"Grabbing a teammate's mandragora disabled: {e.Message}"); }
            }
        }
        if (EconomyEnabled && Config.Bind("Sync", "Unlocks", true,
                "Share world unlocks: purchases, gates, zones, fields, teleports, tools, robots, sell points, chests, " +
                "great gates, hatches, key pillars, carrot vision, coin piles, targets, safes, cats, propeller boxes, loose keys. Needs Economy on (it refunds double charges).").Value)
        {
            if (!compat.Ok(Compat.Unlocks)) Logger.LogWarning("Unlock sync disabled (game changed).");
            else
            {
                Unlocks.Register(Reliable);
                UnlocksEnabled = true;
                try { harmony.PatchAll(typeof(WorldExtrasPatches)); WorldExtras.Register(Reliable); WorldExtrasEnabled = true; }
                catch (Exception e) { Logger.LogWarning($"Safe code / loose key sync disabled: {e.Message}"); }
            }
        }
        if (Config.Bind("Sync", "Robots", true,
                "Only the host's game runs robots; other players see them follow the host's (otherwise every game's " +
                "copy of a robot would pluck and sell, multiplying the team's income).").Value)
        {
            if (compat.Ok(Compat.RobotsFeature))
            {
                RobotsEnabled = true;
                try { harmony.PatchAll(typeof(RobotPatches)); Robots.Register(Reliable); }
                catch (Exception e) { Logger.LogWarning($"Robots can't be used by other players here (game changed?): {e.Message}"); }
                try { harmony.PatchAll(typeof(RobotLookPatches)); } catch (Exception e) { Logger.LogWarning($"Robots: box pickup animation not shared: {e.Message}"); }
            }
            else Logger.LogWarning("Robot sync disabled (game changed).");
        }
        if (EconomyEnabled && Config.Bind("Sync", "Boxes", true,
                "Share carrot boxes: everyone sees, carries and sells the same boxes. Needs Economy on.").Value)
        {
            if (!compat.Ok(Compat.BoxesFeature)) Logger.LogWarning("Carrot box sync disabled (game changed).");
            else
            {
                // All three hooks or nothing: without them a box could be sold by two games.
                var boxHarmony = new Harmony(Guid + ".boxes");
                try
                {
                    boxHarmony.PatchAll(typeof(BoxPatches));
                    Boxes.Register(Net, Reliable);
                    BoxesEnabled = true;
                }
                catch (Exception e)
                {
                    try { boxHarmony.UnpatchSelf(); } catch { }
                    Logger.LogError($"Carrot box sync disabled, couldn't hook the game: {e.Message}");
                }
            }
        }
        if (RobotsEnabled && EconomyEnabled)
        {
            if (compat.Ok(Compat.RobotCarryFeature)) { RobotCarry.Register(Net, Reliable); RobotCarryEnabled = true; }
            else Logger.LogWarning("Carrying robots isn't shared (game changed).");
        }
        if (EconomyEnabled && Config.Bind("Sync", "Fields", true, "Share field progress (carrots sold per field, so fields complete for everyone). Needs Economy on.").Value)
        {
            if (compat.Ok(Compat.FieldsFeature)) { Fields.Register(Reliable); FieldsEnabled = true; }
            else Logger.LogWarning("Field progress sync disabled (game changed).");
        }
        if (EconomyEnabled && Config.Bind("Sync", "World", true, "Share collectables, energy balls, elevators, doors, fountains and their bonuses, and tutorial progress. Needs Economy on.").Value)
        {
            if (!compat.Ok(Compat.WorldPartsFeature)) Logger.LogWarning("World part sync disabled (game changed).");
            else { WorldParts.Register(Reliable); WorldPartsEnabled = true; }
            if (!compat.Ok(Compat.TutorialFeature)) Logger.LogWarning("Tutorial steps aren't shared (game changed).");
            else
            {
                try { harmony.PatchAll(typeof(TutorialPatches)); Tutorial.Register(Reliable); TutorialEnabled = true; }
                catch (Exception e) { Logger.LogWarning($"Tutorial steps aren't shared: {e.Message}"); }
            }
        }
        if (HarvestEnabled && Config.Bind("Sync", "ReplantLever", true, "The replant lever plants lost carrots once, for everyone, counting what every player carries. Needs Harvest on.").Value)
        {
            if (!compat.Ok(Compat.ReplantFeature)) Logger.LogWarning("The replant lever isn't shared (game changed).");
            else
            {
                try { harmony.PatchAll(typeof(ReplantPatches)); Replant.Register(Net, Reliable); ReplantEnabled = true; }
                catch (Exception e) { Logger.LogWarning($"The replant lever isn't shared: {e.Message}"); }
            }
        }
        if (Config.Bind("Sync", "Grenades", true, "Show other players' grenades flying and going off (a picture only: what a blast does to carrots is shared anyway).").Value)
        {
            if (!compat.Ok(Compat.GrenadesFeature)) Logger.LogWarning("Other players' grenades aren't shown (game changed).");
            else
            {
                try { harmony.PatchAll(typeof(GrenadeFxPatches)); GrenadeFx.Register(Reliable); GrenadesEnabled = true; }
                catch (Exception e) { Logger.LogWarning($"Other players' grenades aren't shown: {e.Message}"); }
            }
        }
        if (Config.Bind("Sync", "SaleAnimation", true, "Show carrots flying into a sell point when another player (or the host's robot) sells (a picture only).").Value)
        {
            if (!compat.Ok(Compat.SalesFeature)) Logger.LogWarning("Other players' sales aren't shown (game changed).");
            else
            {
                try { harmony.PatchAll(typeof(SaleFxPatch)); SaleFx.Register(Reliable); SalesEnabled = true; }
                catch (Exception e) { Logger.LogWarning($"Other players' sales aren't shown: {e.Message}"); }
            }
        }
        if (Config.Bind("Sync", "Achievements", true, "Share Steam achievements: when anyone gets one, everyone playing gets it too (and rake-hit progress adds up).").Value)
        {
            if (!compat.Ok(Compat.AchievementsFeature)) Logger.LogWarning("Achievements aren't shared (game changed).");
            else
            {
                try { harmony.PatchAll(typeof(AchievementPatches)); Achievements.Register(Net, Reliable); }
                catch (Exception e) { Logger.LogWarning($"Achievements aren't shared: {e.Message}"); }
            }
        }
        LogShare.Share = Config.Bind("Network", "ShareLogWithHost", true,
            "While you're in someone else's world, send your BepInEx log to the host's game, so they have it to help fix " +
            "bugs (saved in their BepInEx\\CarrotCoop-logs). It holds your Steam name and ID, and what BepInEx and the mods logged.").Value;
        LogShare.Keep = Config.Bind("Network", "KeepPlayerLogs", true,
            "When hosting, save the logs your players' games send (BepInEx\\CarrotCoop-logs, the newest 60 kept).").Value;
        try { LogShare.Register(Net, Reliable); }
        catch (Exception e) { Logger.LogWarning($"Log sharing disabled: {e.Message}"); }
        MapEnabled = Config.Bind("Network", "MapMarkers", true, "Show teammates, pings and waypoints on the map.").Value && compat.Ok(Compat.MapFeature);
        var chatKey = Config.Bind("Network", "ChatKey", "F6", "Opens quick chat.").Value;
        var playersKey = Config.Bind("Network", "PlayersKey", "F9", "Opens the player list.").Value;
        var textChatKey = Config.Bind("Network", "TextChatKey", "Enter",
            "Opens the text chat: type, then Enter sends and Escape cancels. The game's controls pause while you type.").Value;
        ChatWindow.Width = Config.Bind("Network", "ChatWidth", 520f,
            "Width of the chat window (bottom-right), in screen units at 1920x1080. Also set by dragging its corner while typing.");
        ChatWindow.Height = Config.Bind("Network", "ChatHeight", 240f,
            "Height of the chat window, in screen units at 1920x1080. Also set by dragging its corner while typing.");
        var playerModel = Config.Bind("Network", "PlayerModel", "Farmer",
            "Your body as the other players see it: Farmer, Rabbit, Snowman or Carrot. Can also be changed in the player list (F9).");
        FirstPersonLegs.Enabled = Config.Bind("Network", "FirstPersonLegs", true,
            "Show your own body's legs when you look down (your player model, as the others see it).").Value;
        var playerColor = Config.Bind("Network", "PlayerColor", "Auto",
            "Your colour as the other players see it: Auto (picked from your name, the same every time), or Orange, Blue, " +
            "Purple, Yellow, Pink, Green, White or Red. Can also be changed in the player list (F9).");
        if (compat.Ok(Compat.SocialFeature) && Hud.Enabled)
        {
            try { Social.SetKeys(chatKey, playersKey); Social.SetModelSetting(playerModel); Social.SetColorSetting(playerColor); Social.Register(Net, Reliable); SocialEnabled = true; }
            catch (Exception e) { Logger.LogWarning($"Quick chat and player list disabled: {e.Message}"); }
            if (SocialEnabled)
            {
                try { TextChat.SetKey(textChatKey); TextChat.Register(Reliable); }
                catch (Exception e) { Logger.LogWarning($"Text chat disabled: {e.Message}"); }
            }
        }
        if (Config.Bind("Network", "NoPause", true,
                "While someone is connected, your pause menu doesn't stop the world, and alt-tabbing doesn't open it.").Value)
        {
            if (!compat.Ok(Compat.NoPauseFeature)) Logger.LogWarning("Pausing stays as it is (game changed).");
            else
            {
                try { harmony.PatchAll(typeof(NoPausePatches)); NoPauseEnabled = true; }
                catch (Exception e) { Logger.LogError($"Pausing stays as it is, couldn't hook the game: {e.Message}"); }
            }
        }
        if (compat.Ok(Compat.PingsFeature) && Hud.Enabled && Ghosts.Enabled)
        {
            try { Pings.SetKey(pingKey); Pings.Register(Reliable); PingsEnabled = true; }
            catch (Exception e) { Logger.LogWarning($"Ping markers disabled: {e.Message}"); }
        }
        try
        {
            // Left by the updater (BepInEx\patchers\CarrotCoop) when it installed a new version at this launch.
            var updated = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "CarrotCoop-updated.txt");
            if (System.IO.File.Exists(updated))
            {
                var parts = System.IO.File.ReadAllText(updated).Split(' ');
                System.IO.File.Delete(updated);
                Hud.Show($"CarrotCoop was updated{(parts.Length == 2 ? $" from {parts[0]}" : "")} to {Version}.", seconds: 45);
            }
        }
        catch (Exception e) { Logger.LogWarning($"Couldn't read the update note: {e.Message}"); }
        Logger.LogInfo($"CarrotCoop {Version} ready: {Net.Status}; harvest sync {(HarvestEnabled ? "on" : "off")}, " +
                       $"economy sync {(EconomyEnabled ? "on" : "off")}, unlock sync {(UnlocksEnabled ? "on" : "off")}");
    }

    internal const string Version = "0.19.5";

    /// <summary>The game's code and Unity's (the interop assemblies), as opposed to .NET, BepInEx and Harmony.</summary>
    internal static bool IsGameAssembly(System.Reflection.Assembly a)
    {
        var n = a.GetName().Name ?? "";
        return n == "Assembly-CSharp" || n == "ECM2" || n.StartsWith("Unity") || n.StartsWith("TryMyGames") ||
               (n.StartsWith("Il2Cpp") && !n.StartsWith("Il2CppInterop"));
    }
}

// Two hooks: Update (per frame, smoothest) and OnAfterSimulationUpdate (per physics tick, known to
// fire on this Unity version). Whichever runs first in a frame does the work; the other skips.
[HarmonyPatch]
internal static class PlayerUpdatePatch
{
    private static double _nextSend;
    private static uint _seq;
    private static int _lastFrame = -1;
    internal static int LastFrame => _lastFrame;
    private static readonly System.Collections.Generic.HashSet<string> _announced = new();
    private static bool _failed;
    private static bool _harvestFailed;
    private static bool _economyFailed;
    private static bool _unlocksFailed;
    private static int _netErrors;
    private static bool _invitesFailed;
    private static bool _saveProtected;
    private static bool _robotsFailed;
    private static bool _statusFailed;
    private static bool _boxesFailed;
    private static bool _creaturesFailed;
    private static bool _fieldsFailed;
    private static bool _worldPartsFailed;
    private static bool _tutorialFailed;
    private static bool _robotCarryFailed;
    private static bool _mapFailed;
    private static bool _socialFailed;
    private static bool _noPauseFailed;
    private static bool _pingsFailed;
    private static bool _grenadesFailed;
    private static bool _salesFailed;
    private static bool _background;

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerCharacter), "Update")]
    private static void AfterUpdate(PlayerCharacter __instance) => Tick(__instance, "Update");

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerCharacter), "OnAfterSimulationUpdate")]
    private static void AfterSim(PlayerCharacter __instance) => Tick(__instance, "OnAfterSimulationUpdate");

    private static void Tick(PlayerCharacter __instance, string source)
    {
        if (_failed) return;
        try
        {
            if (_announced.Add(source))
                Plugin.Logger.LogInfo($"{source} hook fired on {__instance.gameObject.name}.");

            if (!_background)
            {
                // Otherwise Unity stops the whole game, network included, while its window isn't in front:
                // a host who alt-tabs would freeze everyone.
                _background = true;
                Plugin.Logger.LogInfo($"Run in background was {(Application.runInBackground ? "on" : "off")}; on now.");
                Application.runInBackground = true;
            }

            int frame = Time.frameCount;
            if (frame == _lastFrame) return;
            _lastFrame = frame;
            Perf.Begin();

            // Set our own save aside before anything from a host is applied.
            if (Plugin.ProtectJoinerSave && Plugin.Net.Mode == NetMode.Join && !_saveProtected)
            {
                _saveProtected = true;
                try { SaveGuard.BeforeJoining(); }
                catch (Exception e) { Plugin.Logger.LogError($"Couldn't set your save aside before joining: {e.Message}"); }
            }

            try { Plugin.Net.Tick(); }
            catch (Exception e) { if (_netErrors++ < 3) Plugin.Logger.LogError($"Network error: {e}"); }
            Perf.Mark("Net");

            double now = Peer.Now;
            if (now >= _nextSend)
            {
                _nextSend = now + 1.0 / Plugin.SendRate;
                var p = __instance.GetPosition();
                var v = __instance.GetVelocity();
                Plugin.Net.Send(new PlayerState
                {
                    Seq = ++_seq, SentTime = now, Session = Plugin.Reliable.Session,
                    Px = p.x, Py = p.y, Pz = p.z,
                    Vx = v.x, Vy = v.y, Vz = v.z,
                    Yaw = __instance._yaw, Pitch = __instance._pitch,
                    Action = (byte)((Plugin.SocialEnabled ? Social.MyAction : 0) | Figure.BodyFlags(__instance)),
                });
            }

            while (Plugin.Net.Incoming.TryDequeue(out var s)) Ghosts.Add(s);
            Ghosts.Update();
            Perf.Mark("Ghosts");
            FirstPersonLegs.Tick(__instance);
            Perf.Mark("FirstPersonLegs");

            try { Connection.Tick(); }
            catch (Exception e) { Plugin.Logger.LogError($"Connection monitor error: {e}"); }
            Perf.Mark("Connection");

            // Reliable messages are dispatched to the harvest/economy handlers from here.
            try { Plugin.Reliable.Tick(); }
            catch (Exception e) { Plugin.Logger.LogError($"Reliable channel error: {e}"); }
            Perf.Mark("Reliable");

            if (Plugin.HarvestEnabled && !_harvestFailed)
            {
                try { HarvestSync.Tick(); }
                catch (Exception e) { _harvestFailed = true; Plugin.Logger.LogError($"Harvest sync stopped: {e}"); Hud.Show("CarrotCoop: carrot sync stopped after an error (see log).", warn: true, seconds: 15); }
                Perf.Mark("HarvestSync");
            }

            try { Achievements.Tick(); } catch { }
            Perf.Mark("Achievements");

            try { JoinSpot.Tick(__instance); }
            catch (Exception e) { JoinSpot.Enabled = false; Plugin.Logger.LogError($"Join spot stopped: {e}"); }
            Perf.Mark("JoinSpot");

            try { HostLeave.Tick(); }
            catch (Exception e) { HostLeave.Enabled = false; Plugin.Logger.LogError($"Host-left check stopped: {e}"); }
            Perf.Mark("HostLeave");

            if (Plugin.ReplantEnabled)
            {
                try { Replant.Tick(); }
                catch (Exception e) { Plugin.ReplantEnabled = false; Plugin.Logger.LogError($"Replant lever sharing stopped: {e}"); }
                Perf.Mark("Replant");
            }

            if (Plugin.PullsEnabled)
            {
                try { Pulls.Tick(__instance); }
                catch (Exception e) { Plugin.PullsEnabled = false; Pulls.Stop(); Plugin.Logger.LogError($"Pull progress sharing stopped: {e}"); }
                Perf.Mark("Pulls");
            }

            if (Plugin.LooseEnabled)
            {
                try { LooseCarrots.Tick(); }
                catch (Exception e) { Plugin.LooseEnabled = false; LooseCarrots.Stop(); Plugin.Logger.LogError($"Loose carrot sharing stopped: {e}"); }
                Perf.Mark("LooseCarrots");
            }

            if (Plugin.EconomyEnabled && !_economyFailed)
            {
                try { Economy.Tick(__instance); }
                catch (Exception e) { _economyFailed = true; Plugin.Logger.LogError($"Economy sync stopped: {e}"); Hud.Show("CarrotCoop: wallet/upgrade sync stopped after an error (see log).", warn: true, seconds: 15); }
                Perf.Mark("Economy");
                try { GuestInventory.Tick(); } catch (Exception e) { Plugin.Logger.LogWarning($"Guest inventory: {e.Message}"); GuestInventory.Enabled = false; }
                Perf.Mark("GuestInventory");
            }

            if (Plugin.UnlocksEnabled && !_unlocksFailed)
            {
                try { Unlocks.Tick(__instance); }
                catch (Exception e) { _unlocksFailed = true; Plugin.Logger.LogError($"Unlock sync stopped: {e}"); Hud.Show("CarrotCoop: unlock sync stopped after an error (see log).", warn: true, seconds: 15); }
                Perf.Mark("Unlocks");
            }
            if (Plugin.WorldExtrasEnabled) WorldExtras.Tick();
            Perf.Mark("WorldExtras");

            // Before the robots, so one just picked up isn't pulled back.
            if (Plugin.RobotCarryEnabled && !_robotCarryFailed)
            {
                try { RobotCarry.Tick(__instance); }
                catch (Exception e) { _robotCarryFailed = true; Plugin.RobotCarryEnabled = false; Plugin.Logger.LogError($"Robot carrying stopped: {e}"); }
                Perf.Mark("RobotCarry");
            }

            if (Plugin.MapEnabled && !_mapFailed)
            {
                try { MapMarkers.Tick(__instance); }
                catch (Exception e) { _mapFailed = true; Plugin.MapEnabled = false; Plugin.Logger.LogError($"Map markers stopped: {e}"); }
                Perf.Mark("MapMarkers");
            }

            if (Plugin.SocialEnabled && !_socialFailed)
            {
                try { TextChat.Tick(Social.PanelOpen); } catch (Exception e) { Plugin.Logger.LogError($"Text chat: {e.Message}"); }
                try { Social.Tick(); }
                catch (Exception e) { _socialFailed = true; Plugin.Logger.LogError($"Quick chat and player list stopped: {e}"); }
                Perf.Mark("Social");
            }

            if (Plugin.RobotsEnabled && !_robotsFailed)
            {
                try { Robots.Tick(); }
                catch (Exception e) { _robotsFailed = true; Plugin.Logger.LogError($"Robot sync stopped: {e}"); Hud.Show("CarrotCoop: robot sync stopped after an error (see log).", warn: true, seconds: 15); }
                Perf.Mark("Robots");
            }

            if (Plugin.NoPauseEnabled && !_noPauseFailed)
            {
                try { NoPause.Tick(__instance); }
                catch (Exception e) { _noPauseFailed = true; Plugin.Logger.LogError($"Keeping the world running while paused stopped: {e}"); }
                Perf.Mark("NoPause");
            }

            if (Plugin.FieldsEnabled && !_fieldsFailed)
            {
                try { Fields.Tick(__instance); }
                catch (Exception e) { _fieldsFailed = true; Fields.Stop(); Plugin.Logger.LogError($"Field progress sync stopped: {e}"); Hud.Show("CarrotCoop: field progress sync stopped after an error (see log).", warn: true, seconds: 15); }
                Perf.Mark("Fields");
            }

            if (Plugin.WorldPartsEnabled && !_worldPartsFailed)
            {
                try { WorldParts.Tick(__instance); }
                catch (Exception e) { _worldPartsFailed = true; WorldParts.Stop(); Plugin.Logger.LogError($"World part sync stopped: {e}"); Hud.Show("CarrotCoop: world part sync stopped after an error (see log).", warn: true, seconds: 15); }
                Perf.Mark("WorldParts");
            }

            if (Plugin.TutorialEnabled && !_tutorialFailed)
            {
                try { Tutorial.Tick(); }
                catch (Exception e) { _tutorialFailed = true; Tutorial.Stop(); Plugin.Logger.LogError($"Tutorial sharing stopped: {e}"); }
                Perf.Mark("Tutorial");
            }

            if (Plugin.CreaturesEnabled && !_creaturesFailed)
            {
                try { Creatures.Tick(__instance); }
                catch (Exception e) { _creaturesFailed = true; Creatures.Stop(); Plugin.Logger.LogError($"Creature sync stopped: {e}"); Hud.Show("CarrotCoop: creature sync stopped after an error (see log).", warn: true, seconds: 15); }
                Perf.Mark("Creatures");
            }

            if (Plugin.BoxesEnabled && !_boxesFailed)
            {
                try { Boxes.Tick(__instance); }
                catch (Exception e) { _boxesFailed = true; Boxes.Stop(); Plugin.Logger.LogError($"Carrot box sync stopped: {e}"); Hud.Show("CarrotCoop: carrot box sync stopped after an error (see log).", warn: true, seconds: 15); }
                Perf.Mark("Boxes");
            }

            if (Plugin.InvitesEnabled && !_invitesFailed)
            {
                try { Invites.Tick(); }
                catch (Exception e) { _invitesFailed = true; Hud.SetPrompt(null); Plugin.Logger.LogError($"Join prompt stopped: {e}"); }
                Perf.Mark("Invites");
            }

            Hud.Tick();
            Perf.Mark("Hud");
            if (Plugin.PingsEnabled && !_pingsFailed)
            {
                try { Pings.Tick(); }
                catch (Exception e) { _pingsFailed = true; Plugin.Logger.LogError($"Ping markers stopped: {e}"); }
                Perf.Mark("Pings");
            }
            if (Plugin.GrenadesEnabled && !_grenadesFailed)
            {
                try { GrenadeFx.Tick(); }
                catch (Exception e) { _grenadesFailed = true; GrenadeFx.Clear(); Plugin.Logger.LogError($"Other players' grenades stopped: {e}"); }
                Perf.Mark("Grenades");
            }
            if (Plugin.SalesEnabled && !_salesFailed)
            {
                try { SaleFx.Tick(); }
                catch (Exception e) { _salesFailed = true; SaleFx.Clear(); Plugin.Logger.LogError($"Other players' sales stopped: {e}"); }
                Perf.Mark("Sales");
            }

            if (Hud.Enabled && Stats.Enabled)
            {
                try { Stats.Tick(); }
                catch (Exception e) { Stats.Enabled = false; Plugin.Logger.LogError($"Statistics stopped: {e}"); }
                Perf.Mark("Stats");
            }

            if (Hud.Enabled && !_statusFailed)
            {
                try { StatusPanel.Tick(); }
                catch (Exception e) { _statusFailed = true; Plugin.Logger.LogError($"Status panel stopped: {e}"); }
                Perf.Mark("StatusPanel");
            }
            Perf.End();
        }
        catch (Exception e)
        {
            // Don't spam the log every frame; stop and report once.
            _failed = true;
            Plugin.Logger.LogError($"CarrotCoop stopped after an error: {e}");
        }
    }
}
