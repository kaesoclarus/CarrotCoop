# Nexus Mods page (copy into the upload form)

**Name:** CarrotCoop - Co-op Multiplayer
**Version:** 0.9.0
**Category:** Gameplay (or Multiplayer, if the game page has one)
**Summary (short description, ~250 chars):**
Play Quadrillion Carrots together: up to 4 players over Steam. Friends join from your Steam friends list. Shared
harvest, team wallet, upgrades and unlocks. One-click installer, no port forwarding.

**Requirements:** none to install yourself (BepInEx 6 is included and set up by the installer). Every player needs
their own copy of the game.

**Permissions (suggested):** source is MIT on GitHub; allow others to use/modify with credit. Bundled BepInEx and
tools keep their own licences (see THIRD-PARTY-NOTICES.md).

**File to upload:** `dist/CarrotCoop.zip` (main file). Mark it as the main file, version 0.9.0.

---

## Description (BBCode)

```
[size=5][b]CarrotCoop - play Quadrillion Carrots together[/b][/size]

Up to [b]4 players[/b] (host can allow up to 8) in the same world, over Steam. No port forwarding, no settings to edit.

[size=4][b]Early version[/b][/size]
This is version 0.9: tested on the demo with simulated players, real multiplayer sessions are just starting. Expect rough edges and please report bugs (with the logs, see below). Unofficial fan project, not affiliated with the game's developers.

[size=4][b]What's shared[/b][/size]
[list]
[*][b]Players:[/b] everyone sees the others as coloured figures with their Steam name. Middle-click drops a "look here" marker.
[*][b]Planted carrots:[/b] a carrot anyone picks is gone for everyone.
[*][b]Team wallet:[/b] coins, keys and mandragoras are shared. Two purchases at the same moment can't push it below zero.
[*][b]Upgrades and unlocks:[/b] buying something gives it to everyone (paid once). Gates, zones, fields, teleports, tools, robots, sell points, chests, hatches, key pillars, carrot vision.
[*][b]Used-up things:[/b] pulled props, defeated explosive carrots, caught mandragoras.
[*][b]Robots:[/b] only the host's game runs them (so they don't earn several times over); others see them follow along.
[*][b]Joining late:[/b] a joiner gets the host's whole progress.
[/list]
Not shared yet: carrot boxes, and where creatures run around. Loose carrots stay per player on purpose.

[size=4][b]Your save is safe[/b][/size]
When you join someone, your own save is set aside and put back the next time you start the game. CarrotCoop also keeps the last 5 backups of your save.

[size=4][b]Install[/b][/size]
[list=1]
[*]Close the game.
[*]Right-click the downloaded zip > [b]Extract All[/b].
[*]Double-click [b]Install CarrotCoop[/b]. (If Windows warns, choose More info > Run anyway.)
[/list]
The first install takes a few minutes (it prepares BepInEx from your own copy of the game). Updating later takes seconds.

[size=4][b]Play[/b][/size]
[list]
[*][b]Host:[/b] start the game and load your world.
[*][b]Friends:[/b] in the Steam friends list, right-click the host > [b]Join Game[/b]. Or start the game, load any world, and press [b]F7[/b] when the message says a friend is hosting.
[*][b]F8:[/b] status panel (who's connected, ping, team wallet). [b]Middle mouse:[/b] ping marker.
[/list]

[size=4][b]Problems?[/b][/size]
Double-click [b]Collect logs[/b]: it puts a zip on your desktop. Attach it to a bug report.

[size=4][b]Uninstall[/b][/size]
Double-click [b]Uninstall CarrotCoop[/b]. It restores your own save first if you last joined someone.

[size=4][b]Source[/b][/size]
MIT-licensed on GitHub: https://github.com/kaesoclarus/CarrotCoop
```
