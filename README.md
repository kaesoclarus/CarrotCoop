# CarrotCoop

An unofficial co-op mod for **Quadrillion Carrots**: play together with up to 4 friends over Steam (up to 8 if the
host raises the limit). One player hosts; friends join from their Steam friends list. No port forwarding, no
settings to edit.

> **Early version (0.9).** Tested on the demo with simulated players; real multiplayer sessions are just starting.
> Expect rough edges and please report what you find. A fan project, not made or supported by the game's developers.
> Every player needs their own copy of the game.

## What's shared

- **Players:** everyone sees the others as little farmers in their own colour, with their tool and Steam name, also on
  the map. Pings, waypoints, quick chat and a player list.
- **Field progress:** every carrot anyone sells counts, so fields complete for everyone.
- **World:** collectables, energy balls, elevators, doors, fountains.
- **Planted carrots:** a carrot anyone picks is gone for everyone.
- **One team wallet:** coins, keys and mandragoras. Purchases at the same moment can't push it below zero.
- **Upgrades and unlocks:** purchases, gates, zones, fields, teleports, tools, robots, sell points, chests, hatches, key
  pillars, carrot vision.
- **Used-up things:** pulled props.
- **Creatures:** the same mandragoras and explosive carrots for everyone, seen fleeing and chasing.
- **Robots:** only the host's game runs them; everyone else sees them follow along.
- **Joining late:** a joiner gets the host's whole progress. Your own save is set aside and put back next launch.
- **Carrot boxes:** everyone sees, carries, throws and sells the same boxes.

Loose carrots stay per player on purpose.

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

## Licence

CarrotCoop's code: MIT (see [LICENSE](LICENSE)). Bundled third-party software keeps its own licences; see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
