# CarrotCoop

An unofficial co-op mod for **Quadrillion Carrots**: play together with up to 4 friends over Steam (up to 8 if the
host raises the limit). One player hosts; friends join from their Steam friends list. No port forwarding, no
settings to edit.

> **Early version (0.11).** Made on the demo and tested there with simulated players and real two-PC sessions over
> Steam. The full game (out 3 December 2026) gets checked on release day. Expect rough edges and please report what
> you find. A fan project, not made or supported by the game's developers. Every player needs their own copy of the
> game, and everyone in a game needs the same edition (all the full game, or all the demo).

## What's shared

- **Players:** everyone sees the others in their own colour as a farmer, rabbit, snowman or giant carrot (each player
  picks), walking, running, crouching and jumping with their tool and Steam name, also on the map, moving smoothly even on a shaky connection. You see them
  use their tools as they do it. Pings, waypoints, quick chat and a player list.
- **Joining from the main menu:** when a friend is hosting, the main menu says so; press F7 to join them.
- **Inviting:** the host invites Steam friends from the player list (F9); friends can also join from Steam.
- **Field progress:** every carrot anyone sells counts, so fields complete for everyone.
- **World:** collectables, energy balls, elevators, doors, fountains.
- **Tutorial:** what anyone does towards a tutorial objective counts for everyone.
- **Planted carrots:** a carrot anyone picks is gone for everyone, and one being pulled rises out of the ground for
  everyone as it happens.
- **One team wallet:** coins, keys and mandragoras. Purchases at the same moment can't push it below zero.
- **Upgrades and unlocks:** purchases, gates, zones, fields, teleports, tools, robots, sell points, chests, hatches, key
  pillars, carrot vision, mandragoras placed in teleports, safes (one code for everyone), cats, reversed gates.
- **Used-up things:** pulled props, coin piles, shooting targets, propeller boxes, loose keys.
- **Creatures:** the same mandragoras and explosive carrots for everyone, seen fleeing and chasing.
- **Robots:** only the host's game runs them; everyone else sees them follow along, and anyone can look at, buy,
  pet, wake, carry or fly one, and one beacon steers them for the whole team.
- **Replant lever:** anyone can pull it; the same carrots grow back for everyone, and nobody's carried carrots are
  counted as lost.
- **Statistics:** F10 shows what each player and the team did, in this save (a new game clears them) and all time.
- **Host leaving:** when the host quits, everyone else goes back to the main menu.
- **Joining late:** a joiner starts beside the host and gets the host's whole progress; nothing from the joiner's own
  save carries into the host's world. Your own save is set aside and put back next launch,
  unless you choose to keep the co-op world as your save.
- **Carrot boxes:** everyone sees, carries, throws, pushes and sells the same boxes.
- **Explosions:** another player's explosive carrot throws you about if you're close, as it would alone.

- **Loose carrots:** what anyone digs up lies on the ground for everyone, and you see them fly as they're dug or hit;
  whoever collects a carrot takes it for everyone (one digs with the pitchfork, another vacuums up behind). Carrots
  knocked out of someone's inventory stay theirs. If a game reloads its world, carrots already picked stay picked.
- **Steam achievements:** when anyone gets one while playing together, everyone gets it; rake-hit progress adds up.
- **Automatic updates:** when the game starts, CarrotCoop checks GitHub and installs a newer version by itself.

## Install

1. Download `CarrotCoop.zip` from [Releases](../../releases).
2. Right-click it → **Extract All**.
3. Double-click **Install CarrotCoop** (close the game first). That's it.

More: [CarrotCoop/README.md](CarrotCoop/README.md) (full guide, settings, troubleshooting) and
[CarrotCoop/TESTING.md](CarrotCoop/TESTING.md) (a checklist for a first session).

## How it works

BepInEx 6 loads the mod into the game (Unity 6000.5, IL2CPP). The installer generates BepInEx's interop files from
the player's own copy of the game, using the Cpp2IL nightly and `InteropGen` (in this repo), which works around
BepInEx's bundled generator not supporting this Unity version yet.

The host is the hub: each joiner connects only to the host, which passes things on. Positions go out 20 times a
second; game events go over a small reliable, ordered channel. The team wallet lives in the host's game, and every
joiner shows the host's balance plus its own changes that haven't arrived yet. Steam networking is used through the
game's own `steam_api64.dll`. State is read and applied by polling the game's own objects (and their save/restore
functions) rather than hooking deep game code.

## Building from source

Needs the .NET 8 SDK and the game with BepInEx + generated interop (run the installer once).

```powershell
dotnet build CarrotCoop -c Release -p:GameDir="<path to the game folder>"
dotnet run --project CarrotCoop.Tests -c Release -p:BepInExDir="<game folder>\BepInEx"
.\Package-Friend.ps1 -GameDir "<path to the game folder>"   # builds dist\CarrotCoop.zip
```

`CarrotBots` is a test tool: fake players that join your game over UDP (see `Bot-Test.ps1`), a scripted carrot box test
(`--boxtest`), and a fake host to try the joining side alone (`--fakehost`).

### After a game update

BepInEx's interop files (the mod's view of the game's code) describe one exact version of the game. BepInEx's own
regeneration is switched off (its bundled Cpp2IL can't read this Unity version), so CarrotCoop's updater patcher does it
instead (`CarrotCoop.Updater/InteropRefresh.cs`): when the game starts and `GameAssembly.dll` no longer matches the hash
in `BepInEx\interop\carrotcoop-gameassembly.sha256`, it runs the Cpp2IL nightly and InteropGen from
`BepInEx\CarrotCoop-tools` (copied there by the installer; older installs download `CarrotCoop-tools.zip` from the newest
release that has it) and swaps the new files in before BepInEx loads them, so that same launch works. It takes about a
minute. If it fails it leaves the old files, logs why, and doesn't retry for that game version until
`BepInEx\cache\carrotcoop-interop-failed.txt` is deleted. **Every release needs `CarrotCoop-tools.zip` attached** (from
`dist`, next to the other two zips).

The mod uses the game's own classes, so a game update can also rename or remove something it needs. In game, the mod
then switches off only the affected features and names what's missing in the log. To see it before launching:

```powershell
.\Install.ps1                 # regenerates the interop files for the new game version (or just start the game)
.\Check-Compat.ps1            # builds the mod and checks it against them (-GameDir to pick an install)
```

`Check-Compat.ps1` runs `CompatCheck` (a dev tool, not shipped), which checks every game type, method, field and Harmony
patch target the mod uses against the game's `BepInEx\interop` folder. For anything missing it names the mod feature
that needs it and suggests what it became: a changed signature, a renamed member with the same signature, or a class
that moved.

## Licence

CarrotCoop's code: MIT (see [LICENSE](LICENSE)). Bundled third-party software keeps its own licences; see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
