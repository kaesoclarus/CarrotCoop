# CarrotCoop

An unofficial co-op mod for **Quadrillion Carrots** (version 0.11; made and tested on the demo, Unity 6000.5; the
full game is checked on its release day) for **up to 8 players**. It's a fan project: not made or supported by the game's developers. Every player needs
their own copy of the game.

## What's shared

| Thing | How |
|---|---|
| Players | Each other player shows up in their own colour as the body they picked (farmer, rabbit, snowman with a carrot nose, or giant carrot), walking, running, crouching and jumping, holding the tool they've selected, with their Steam name above. You see them use it as they do: pulling with both hands, stabbing with the fork, sweeping the rake, holding the vacuum, kicking back when something is fired |
| Map | Teammates, pings and waypoints are on the game's map |
| Planted carrots | A carrot anyone picks disappears for everyone |
| Coins, keys, mandragoras, carrot souls | One team wallet. Everyone's earning and spending adds up |
| Upgrades | Buying an upgrade gives it to everyone (it's paid for once) |
| World unlocks | Purchases, gates, zones, fields, teleports, tools, robots, sell points, chests, great gates, elevator hatches, key pillars, carrot vision, every mandragora placed in a teleport stone or teleport (so nobody pays for the same stone twice), coin piles, shooting targets, safes (everyone gets the host's code and clues), befriended cats, propeller boxes and loose keys |
| Used-up things | Pulled props are gone for everyone |
| Creatures | Mandragoras and explosive carrots are the same ones in the same places for everyone, and you see them flee from or chase the player who woke them. Killed, caught or exploded: gone for everyone; whoever did it gets the loot |
| Robots | Only the host's game runs robots; everyone else sees them follow the host's (wheels and digging animated), so they don't earn several times over. Anyone can look at a robot (name, price, prompt) and buy, pet, wake, carry it or put a propeller on it, as in single player; the host's robot reacts for everyone. There's one beacon for the team: wherever anyone places theirs, the robots go |
| Carrot boxes | Everyone sees the same boxes and can carry, throw and sell them. Each box is sold once, and the coins go to the team wallet. A box another player carries floats in front of them |
| Field progress | Every carrot anyone sells counts for its field, so fields, key pillars, zones and bonuses complete for everyone |
| World | Collectables, energy balls, elevators, doors, fountains (and the bonus they give, for the whole team), and a finished tutorial |
| Carrying robots | Any player can pick a robot up and put it down; the host's game runs it |
| Text chat | A chat window in the bottom-right corner, always on screen while playing together. **Enter**: type a message, Enter sends, Escape cancels. While typing, the game's controls pause and the mouse is free: drag the window's top-left corner to resize it, scroll to read back. Messages also show over the sender's figure |
| Log sharing (testing) | While you play in someone's world, your BepInEx log goes to the host's `BepInEx\CarrotCoop-logs`, so bugs can be tracked down without sending files. Switch off with `ShareLogWithHost = false` |
| Quick chat | **F6**: a short list of phrases with gestures (arrow keys, Enter). The text shows over your figure |
| Player list | **F9**: who's here and their ping, where they are, friends you can join. The host can invite friends (Steam's invite window, or a list if the Steam overlay is off), remove someone (Delete twice) and change the number of places (Left/Right). A joiner can choose to keep the co-op world as their save after leaving |
| Tutorial | Progress on tutorial objectives counts for everyone as you go |
| Physics | Walk into a carrot box to push it, whoever's game runs it. Another player's explosion throws you about if you're close, as alone |
| Smoothness | Other players are shown just far enough behind to stay smooth on their connection |
| Waypoint | **Shift + ping** sets one that stays, also on the map. It goes away when you walk up to it, when you Shift + ping near it, or when you leave |
| Ping marker | Middle-click to mark where you're looking: a small diamond on everyone's screen with your name and the distance, shooter-style |
| Joining | A joiner starts right beside the host and gets the host's wallet, upgrades, unlocks, harvested carrots, carrot boxes and tutorial progress. Their own save's progress stays out of the host's world: upgrades go back to the host's levels and carrots they carried are set aside (all of it comes back with their save next launch) |

| Pulling | A carrot someone is pulling rises out of the ground in everyone's game as it happens; two players pulling the same carrot add up |
| Joining from the menu | While a friend is hosting, the main menu says so: **F7** loads your save and joins them. Steam's "Join Game" works from the menu too |
| Achievements | A Steam achievement anyone gets while playing together goes to everyone (each through their own game and Steam account); rake hits count for everyone's progress. A late joiner gets the ones earned so far that session |
| Updates | When the game starts, the updater (BepInEx\patchers\CarrotCoop) checks GitHub for a newer CarrotCoop and installs it before the mod loads; a message says so in game. Offline it just starts as it is |
| Replant lever | Anyone can pull it; the host's game works out which carrots are missing (counting what every player carries, so nobody's carrots are planted twice) and the same carrots grow back for everyone |
| Statistics | **F10**: carrots pulled and collected, coins, targets, coin piles, longest box throw, time together and favourite tool, per player and for the team, this save or all time (press again). Starting a new game clears this save's numbers; all time keeps going. The host keeps everyone's numbers (BepInEx\config\CarrotCoop-stats-save.txt and CarrotCoop-stats.txt), and the game's own end screen counts the whole team |
| Host leaving | When the host quits (or is gone for 45 seconds), everyone else goes back to the main menu |
| Loose carrots | Dug-up carrots fly in everyone's game as they're dug or hit, and lie on the ground in every game once they land; whoever collects one (player, robot or drone) takes it for everyone. If two players grab the same carrot at once, the later one gives it back |

**Not shared:** carrots knocked out of someone's inventory (they have no ID) and partial carrot damage stay per
player. Your collector drones are your own and work in your game.

## Install

You need Windows and the game installed through Steam. Nothing else to download.

1. Close the game.
2. Right-click `CarrotCoop.zip` → **Extract All**.
3. In the extracted folder, double-click **Install CarrotCoop**. (If Windows warns about it, choose *More info* →
   *Run anyway*.) It finds the game through Steam (the full game if you have both it and the demo), or asks you for
   the game folder. The first install takes a few minutes: it generates the files BepInEx needs from your own copy
   of the game.
4. Done. Start the game from Steam as usual.

If the installer warns that the **Unity version differs** (a game update moved to a newer Unity), start the game once
from Steam and let it reach the main menu (BepInEx downloads what it needs for that Unity version, which takes a
minute), close it, then run **Install CarrotCoop** again.

**Demo and full game:** install into each one you play; they're separate folders. Everyone in a game needs the same
edition. Progress doesn't carry over between them: the full game starts a fresh save.

**Updating:** got a newer CarrotCoop zip? Do the same again. It only takes a few seconds (unless the game itself has
updated, then it redoes the setup).

**When the game gets a patch:** just start the game. CarrotCoop notices and sets itself up for the new version before
the game opens (about a minute, once per patch; the BepInEx window shows the progress).

**Uninstalling:** double-click **Uninstall CarrotCoop**. If you last joined someone's game, it puts your own save back
first. Your saves aren't touched otherwise.

## Play together

No settings to edit. Everyone needs to be Steam friends with the host, have CarrotCoop installed, and run the same
edition of the game (all the demo, or all the full game). One player hosts; up to 3 friends join them.

1. **The host** starts the game and loads into the world they want to share. A message says friends can join.
2. **The friend joins**, any of these ways:
   - **Invited:** the host presses **F9** and picks **Invite friends** (Steam's invite window opens; with the Steam
     overlay off, a list of online friends appears instead). The friend accepts in Steam.
   - **From Steam:** in the Steam friends list, right-click the host and choose **Join Game**. If the game isn't
     running, Steam starts it; load into a world and it connects.
   - **In game:** start the game and load into a world. When a friend is hosting, a green line says
     *"Sam is hosting CarrotCoop. Press F7 to join them"*. Press **F7**.
3. Everyone's screen says who joined, and the joiner's game says when it has synced. More friends join the same
   way until the game is full (8 players by default).

Every other player appears as a little farmer in their own colour, with their Steam name above.

**Pausing:** while someone is connected, opening the pause menu doesn't stop the world, so nobody freezes the others.
Your character stands still behind the menu, so stop somewhere safe. Alt-tabbing keeps the game running too. Alone in
your world, the menu pauses as usual.

**Your own save stays yours.** Joining copies the host's progress into your game while you play, but the moment
you join, CarrotCoop sets your own save aside and puts it back the next time you start the game (you'll see a
message). The host's save is the one that keeps the co-op progress.

**Or keep the co-op world:** while joined, the player list (**F9**) has a line *"Next launch: back to your own
world"*. Select it and press Enter to switch it to *"keep this world as your save"*: next launch, the co-op world becomes your save
and your old one is kept beside it as `your-old-World-<date>.bin`. Useful when you always play in the same shared
world, or the host can't be online. CarrotCoop also keeps the last 5 copies of your
save from each launch, in `%USERPROFILE%\AppData\LocalLow\OWN IT SOLUTIONS\<game>\CarrotCoop`.

The host only accepts Steam friends (set `AllowStrangers = true` to allow anyone). Everyone connects to the host,
and the host passes things on between the others, so the host should have the steadiest connection. If someone
leaves, their slot frees up after 30 seconds.

**The team wallet** lives in the host's game. It never goes below zero: if two players buy something with the same
coins at the same moment, the shortfall becomes team debt that's paid back from the next earnings (you'll see a
message when that happens).

### Fixed roles or no Steam (optional)

Settings are in `<game folder>\BepInEx\config\local.carrotcoop.cfg` (created the first time the game runs).

- **Fixed roles over Steam:** host `Mode = Host`; joiner `Mode = Join` and `HostAddress = <host's Steam name or
  SteamID64>`.
- **Direct connection without Steam:** both set `Transport = Udp`; host `Mode = Host`; joiner `Mode = Join` and
  `HostAddress = <host's IP>`, both with the same `Port` (default 27555).
  - Same home network: use the host's local IP (`ipconfig` → "IPv4 Address"); allow the game through Windows
    Firewall on private networks when asked.
  - Over the internet: the host forwards **UDP port 27555** on their router, and the joiner uses the host's public
    IP (or use a VPN like Tailscale or ZeroTier instead of port forwarding).

## Settings

| Section | Setting | Default | Meaning |
|---|---|---|---|
| Network | Mode | Auto | `Auto` (host, and join friends from Steam or with the join key), `Host`, `Join`, `Echo` (single-PC test: your own ghost appears 3 m to your side), `Off` |
| Network | JoinKey | F7 | Auto: the key that joins the friend shown in the prompt |
| Network | StatusKey | F8 | Shows/hides the status panel |
| Network | PingKey | MiddleMouse | Drops a ping marker: `MiddleMouse`, `MouseBack`, `MouseForward`, or a key like `F6` |
| Network | MaxPlayers | 8 | Most players in one game, host included (2-8). Only the host's setting counts |
| Network | PlayerName | | Your name as others see it. Empty = your Steam name |
| Network | ChatKey | F6 | Opens quick chat |
| Network | TextChatKey | Enter | Opens the text chat (Enter sends, Escape cancels) |
| Network | ChatWidth / ChatHeight | 520 / 240 | Size of the chat window (also set by dragging its corner while typing) |
| Network | ShareLogWithHost | true | While in someone else's world, send your BepInEx log to the host (testing aid; it holds your Steam name and ID) |
| Network | KeepPlayerLogs | true | When hosting, save your players' logs in `BepInEx\CarrotCoop-logs` (newest 60 kept) |
| Network | PlayersKey | F9 | Opens the player list |
| Network | PlayerModel | Farmer | Your body as others see it: `Farmer`, `Rabbit`, `Snowman`, `Carrot`. Also changed in the player list (F9) |
| Network | FirstPersonLegs | true | Look down to see your own body's legs (your player model) |
| Saves | SaveSlots | true | Several worlds: on the main menu, F11 lists the slots and 1-9 picks one; Continue / New Game then plays that slot |
| Saves | SlotCount | 5 | How many save slots (2-9) |
| Saves | SaveSlotsKey | F11 | Opens the save slot list on the main menu |
| Network | PlayerColor | Auto | Your colour as others see it: `Auto` (picked from your name, the same every time) or `Orange`, `Blue`, `Purple`, `Yellow`, `Pink`, `Green`, `White`, `Red`. Also changed in the player list (F9) |
| Network | MenuJoin | true | Show friends who are hosting on the main menu, and join them from there |
| Network | MapMarkers | true | Show teammates, pings and waypoints on the map |
| Network | StatsKey | F10 | Shows statistics: this save, then all time, then hides them |
| Network | StartAtHost | true | When you join someone, start right beside them instead of where your own save left you |
| Network | LeaveWhenHostLeaves | true | When the host quits, or isn't heard from for HostSilentSeconds, go back to the main menu |
| Network | OwnWorldWhenHostLeaves | true | When the host leaves, load your own world right away (a new one if you had none) instead of waiting at the main menu |
| Network | HostSilentSeconds | 45 | How long without the host before giving up on them (10 or more) |
| Network | NoPause | true | While someone is connected, your pause menu doesn't stop the world, and alt-tabbing doesn't open it |
| Network | Transport | Steam | Host/Join: `Steam` or `Udp` (direct IP connection). Auto always uses Steam |
| Network | HostAddress | | Join only. Steam: host's Steam name or SteamID64. Udp: host's IP |
| Network | AllowStrangers | false | Hosting over Steam: also accept players who aren't your Steam friends |
| Network | Port | 27555 | Udp only: port the host listens on |
| Network | SendRate | 20 | Position updates per second |
| Ghost | Material | Auto | `Auto`, `ShaderOnly`, `Off` (if the ghost causes problems, `Off` makes it plain purple) |
| Sync | Harvest | true | Share picked carrots |
| Sync | Economy | true | Share wallet and upgrades |
| Sync | KeepGuestInventory | true | Joiner: keep the carrots (and ultimate charge) you carry in someone's world for next time you join them (BepInEx\config\CarrotCoop-guest-inventory.txt); dropped if they start a new game |
| Sync | Unlocks | true | Share world unlocks (needs Economy) |
| Sync | Robots | true | Only the host runs robots; others see copies following them |
| Sync | Fields | true | Share field progress (needs Economy) |
| Sync | World | true | Share collectables, energy balls, elevators, doors, fountains and a finished tutorial (needs Economy) |
| Sync | Creatures | true | Share mandragoras and explosive carrots (needs Economy) |
| Sync | Boxes | true | Share carrot boxes (needs Economy) |
| Sync | LooseCarrots | true | Share dug-up carrots lying on the ground (needs Harvest) |
| Sync | Statistics | true | Count everyone's statistics while playing together |
| Sync | ReplantLever | true | Share the replant lever: the host decides what grows back, for everyone (needs Harvest) |
| Sync | Achievements | true | Share Steam achievements and rake-hit progress |
| Sync | PullProgress | true | Show carrots others are pulling rising out of the ground (needs Harvest) |
| Sync | ProtectJoinerSave | true | Set your own save aside when you join someone, and restore it next launch |

## Troubleshooting

Press **F8** in game for the status panel: who's connected and their ping, the team wallet, and what each kind of sync
has done so far. Messages appear in the top-left corner of the screen. Everything is also in the log,
`<game folder>\BepInEx\LogOutput.log` (lines from the mod contain `CarrotCoop`).

- **No "Join Game" in Steam / no F7 prompt:** both players need the mod and the same edition of the game, and the
  host must be loaded into a world (not the main menu). The log should show `Steam ready` on both PCs. Steam can
  take a few seconds to show the host's status.
- **Joined but never connected:** check you're Steam friends (or the host has `AllowStrangers = true`). The
  host's log shows `Peer connected over Steam: <name>` when the joiner's packets arrive.
- **"different CarrotCoop version":** everyone needs the same `CarrotCoop.dll`.
- **"That game is full":** the host already has `MaxPlayers` players. 8 is the most; the host may have lowered `MaxPlayers` (F9, left/right arrows).
- **"The game was updated since the mod was set up":** restart the game; CarrotCoop redoes its setup for the new
  version as the game starts. If the message stays, run `Install.ps1` again (the BepInEx log says why the automatic
  setup failed).
- **"some features are off because the game changed":** the log's `Compatibility (...)` lines name exactly what's
  missing; only the affected features are off. Run `Install.ps1` again first; if it stays, the mod needs updating.
- **F7 does something else in the game:** set `JoinKey` to another key (for example `F9`).
- **Sending logs:** double-click **Collect logs** in the CarrotCoop folder. It
  saves a zip with the logs and settings on your desktop. No save files are included.
- **"Two purchases at once overspent the team's coins":** two players spent the same coins at the same moment. The
  wallet stays at zero and the difference is taken from the next earnings.
