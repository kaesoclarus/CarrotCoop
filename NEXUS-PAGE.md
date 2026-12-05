# Nexus Mods page (copy into the upload form)

The description below says the mod works with the full game. Before uploading, confirm it: run `.\Install.ps1` and
`.\Check-Compat.ps1` against the full game (should end with "OK"), play a short two-player session, and bump the
version below if that needed a new build.

**Name:** CarrotCoop - Co-op Multiplayer
**Version:** 0.18.3
**Category:** Gameplay (or Multiplayer, if the game page has one)
**Summary (short description, ~250 chars):**
Play Quadrillion Carrots together: up to 8 players over Steam. Invite friends or join from Steam. Shared harvest,
team wallet, upgrades, unlocks, carrot boxes, creatures and tutorial. One-click installer, no port forwarding.

**Requirements:** none to install yourself (BepInEx 6 is included and set up by the installer). Every player needs
their own copy of the game.

**Permissions (suggested):** source is MIT on GitHub; allow others to use/modify with credit. Bundled BepInEx and
tools keep their own licences (see THIRD-PARTY-NOTICES.md).

**File to upload:** `dist/CarrotCoop.zip` (main file). Mark it as the main file, version 0.16.0.

---

## Description (BBCode)

```
[size=5][b]CarrotCoop - play Quadrillion Carrots together[/b][/size]

Up to [b]8 players[/b] in the same world, over Steam. No port forwarding, no settings to edit.

[size=4][b]Early version[/b][/size]
This is version 0.16. It was made on the demo and tested there with simulated players and real two-PC sessions over Steam; works with the full game and the demo (everyone in a game needs the same one). Expect rough edges and please report bugs (with the logs, see below). Unofficial fan project, not affiliated with the game's developers.

[size=4][b]What's shared[/b][/size]
[list]
[*][b]Players:[/b] everyone sees the others in their own colour as a farmer, rabbit, snowman or giant carrot (each player picks in F9), with their tool and Steam name, also on the map. You see them use their tools as they do it. Movement stays smooth on a shaky connection.
[*][b]Joining from the main menu:[/b] when a friend is hosting, the main menu says so; press F7 to join.
[*][b]Talking without voice:[/b] middle-click drops a "look here" marker, Shift + middle-click a waypoint, Enter for text chat, F6 quick chat with gestures, F9 the player list.
[*][b]Planted carrots:[/b] a carrot anyone picks is gone for everyone, and one being pulled rises out of the ground for everyone as it happens.
[*][b]Team wallet:[/b] coins, keys and mandragoras are shared. Two purchases at the same moment can't push it below zero.
[*][b]Upgrades and unlocks:[/b] buying something gives it to everyone (paid once). Gates, zones, fields, teleports, tools, robots, sell points, chests, hatches, key pillars, carrot vision, mandragoras placed in teleports, coin piles, shooting targets, safes (one code for everyone), cats, propeller boxes, loose keys.
[*][b]Field progress:[/b] every carrot anyone sells counts, so fields, key pillars and zones complete for everyone.
[*][b]World:[/b] collectables, energy balls, elevators, doors, fountains, pulled props.
[*][b]Creatures:[/b] the same mandragoras and explosive carrots for everyone, seen fleeing and chasing. Explosions throw nearby players about.
[*][b]Carrot boxes:[/b] everyone sees, carries, throws, pushes and sells the same boxes, each sold once.
[*][b]Robots:[/b] only the host's game runs them (so they don't earn several times over); others see them follow along, and anyone can carry one.
[*][b]Tutorial:[/b] what anyone does towards an objective counts for everyone.
[*][b]Joining late:[/b] a joiner gets the host's whole progress.
[*][b]Loose carrots:[/b] what anyone digs up flies and lands for everyone to see, and whoever collects a carrot takes it for everyone.
[*][b]Steam achievements:[/b] when anyone gets one while playing together, everyone gets it.
[*][b]Automatic updates:[/b] CarrotCoop checks for a newer version when the game starts and installs it.
[/list]

[size=4][b]Your save is safe[/b][/size]
When you join someone, your own save is set aside and put back the next time you start the game. Or, in the player list (F9), choose to keep the co-op world as your save instead (your old one is kept beside it). CarrotCoop also keeps the last 5 backups of your save.

[size=4][b]Install[/b][/size]
[list=1]
[*]Close the game.
[*]Right-click the downloaded zip > [b]Extract All[/b].
[*]Double-click [b]Install CarrotCoop[/b]. (If Windows warns, choose More info > Run anyway.)
[/list]
The first install takes a few minutes (it prepares BepInEx from your own copy of the game). Updating later takes seconds. Have both the demo and the full game? The installer picks the full game.
When the game gets a patch, just start it: CarrotCoop sets itself up for the new version before the game opens (about a minute, once per patch).
If the installer says the Unity version differs (after a game update), start the game once, close it at the main menu, and run the installer again.

[size=4][b]Play[/b][/size]
[list]
[*][b]Host:[/b] start the game and load your world.
[*][b]Invite:[/b] the host presses [b]F9[/b] > Invite friends.
[*][b]Or join:[/b] in the Steam friends list, right-click the host > [b]Join Game[/b]. Or start the game, load any world, and press [b]F7[/b] when the message says a friend is hosting.
[*][b]F8:[/b] status panel (who's connected, ping, team wallet). [b]Enter:[/b] text chat. [b]F6:[/b] quick chat. [b]F9:[/b] player list. [b]Middle mouse:[/b] ping marker.
[/list]

[size=4][b]Problems?[/b][/size]
Double-click [b]Collect logs[/b]: it puts a zip on your desktop. Attach it to a bug report.

[size=4][b]Uninstall[/b][/size]
Double-click [b]Uninstall CarrotCoop[/b]. It restores your own save first if you last joined someone.

[size=4][b]Source[/b][/size]
MIT-licensed on GitHub: https://github.com/kaesoclarus/CarrotCoop
```
