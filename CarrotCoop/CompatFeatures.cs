namespace CarrotCoop;

// The mod's features and which classes belong to each. Kept apart so the CompatCheck dev tool can share it.
internal static partial class Compat
{
    internal const string Core = "Core", Harvest = "Harvest", Economy = "Economy", Unlocks = "Unlocks", Ghost = "Ghost",
                          HudFeature = "Hud", Invites = "Invites", RobotsFeature = "Robots", PingsFeature = "Pings",
                          BoxesFeature = "Boxes", NoPauseFeature = "NoPause", CreaturesFeature = "Creatures",
                          FieldsFeature = "Fields", WorldPartsFeature = "WorldParts", RobotCarryFeature = "RobotCarry",
                          MapFeature = "Map", SocialFeature = "Social", TutorialFeature = "Tutorial",
                          LooseFeature = "LooseCarrots", AchievementsFeature = "Achievements", ReplantFeature = "Replant",
                          GrenadesFeature = "Grenades", SalesFeature = "Sales";

    /// <summary>Which feature a (top-level) class of the mod belongs to.</summary>
    internal static string FeatureOfClass(string name) => name switch
    {
        "HarvestSync" or "HarvestPatches" or "Pulls" or "PullFx" or "PullFxPatch" => Harvest,
        "Economy" or "GuestInventory" or "UpgradeGroups" or "UpgradeBuyPatch" => Economy,
        "Unlocks" or "WorldExtras" or "WorldExtrasPatches" => Unlocks,
        "Ghost" or "Figure" => Ghost,
        "Hud" or "HudView" or "NameTag" or "StatusPanel" => HudFeature,
        "Invites" or "MenuJoin" or "MenuJoinPatch" or "HostLeave" or "HostLeavePatches" or "HostQuitPatch" or "JoinSpot" or "Stats" => Invites,
        "Robots" or "RobotPatches" or "RobotLooks" or "RobotLookPatches" => RobotsFeature,
        "Boxes" or "BoxPatches" => BoxesFeature,
        "Creatures" or "CreaturePatches" or "CreatureScreamPatch" => CreaturesFeature,
        "Fields" => FieldsFeature,
        "WorldParts" => WorldPartsFeature,
        "Tutorial" or "TutorialPatches" => TutorialFeature,
        "RobotCarry" => RobotCarryFeature,
        "MapMarkers" => MapFeature,
        "Social" or "TextChat" => SocialFeature,
        "NoPause" or "NoPausePatches" => NoPauseFeature,
        "Pings" => PingsFeature,
        "LooseCarrots" or "RobotCollectPatch" => LooseFeature,
        "Achievements" or "AchievementPatches" => AchievementsFeature,
        "Replant" or "ReplantPatches" => ReplantFeature,
        "GrenadeFx" or "GrenadeFxPatches" => GrenadesFeature,
        "SaleFx" or "SaleFxPatch" => SalesFeature,
        _ => Core,
    };
}
