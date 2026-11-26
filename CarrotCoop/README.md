# CarrotCoop

An unofficial co-op mod for **Quadrillion Carrots** (tested on the demo, Unity 6000.5) for **up to 4 players**
(configurable up to 8). It's a fan project: not made or supported by the game's developers. Every player needs
their own copy of the game.

## What's shared

| Thing | How |
|---|---|
| Player position and facing | Each other player shows up as a coloured capsule (orange, blue, purple, yellow...) with a green "nose" and their Steam name above it |
| Planted carrots | A carrot anyone picks disappears for everyone |
| Coins, keys, mandragoras | One team wallet. Everyone's earning and spending adds up |
| Upgrades | Buying an upgrade gives it to everyone (it's paid for once) |
| World unlocks | Purchases, gates, zones, fields, teleports, tools, robots, sell points, chests, great gates, elevator hatches, key pillars, carrot vision |
| Used-up things | Pulled props, defeated explosive carrots and caught mandragoras are gone for everyone |
| Robots | Only the host's game runs robots; everyone else sees them follow the host's (wheels and digging animated), so they don't earn several times over |
| Ping marker | Middle-click to mark where you're looking: a small diamond on everyone's screen with your name and the distance, shooter-style |
| Joining | A joiner gets the host's wallet, upgrades, unlocks and harvested carrots |

**Not shared yet:** carrot boxes, and where mandragoras and explosive carrots run around (each game moves its own). Loose (dug-up) carrots
and partial carrot damage stay per player on purpose. Your collector drones are your own and work in your game.

## Install

You need Windows and the game installed through Steam. Nothing else to download.

1. Close the game.
2. Right-click `CarrotCoop.zip` → **Extract All**.
3. In the extracted folder, double-click **Install CarrotCoop**. (If Windows warns about it, choose *More info* →
   *Run anyway*.) It finds the game through Steam, or asks you for the game folder.
   The first install takes a few minutes: it generates the files BepInEx needs from your own copy of the game.
4. Done. Start the game from Steam as usual.

**Updating:** got a newer CarrotCoop zip? Do the same again. It only takes a few seconds (unless the game itself has
updated, then it redoes the setup).

**Uninstalling:** double-click **Uninstall CarrotCoop**. If you last joined someone's game, it puts your own save back
first. Your saves aren't touched otherwise.

## Play together

No settings to edit. Everyone needs to be Steam friends with the host, have CarrotCoop installed, and run the same
edition of the game (all the demo, or all the full game). One player hosts; up to 3 friends join them.

1. **The host** starts the game and loads into the world they want to share. A message says friends can join.
2. **The friend joins**, either way:
   - **From Steam:** in the Steam friends list, right-click the host and choose **Join Game**. If the game isn't
     running, Steam starts it; load into a world and it connects.
   - **In game:** start the game and load into a world. When a friend is hosting, a green line says
     *"Sam is hosting CarrotCoop. Press F7 to join them"*. Press **F7**.
3. Everyone's screen says who joined, and the joiner's game says when it has synced. More friends join the same
   way until the game is full (4 players by default).

Every other player appears as a coloured capsule with their Steam name above it.

**Your own save stays yours.** Joining copies the host's progress into your game while you play, but the moment
you join, CarrotCoop sets your own save aside and puts it back the next time you start the game (you'll see a
message). The host's save is the one that keeps the co-op progress. CarrotCoop also keeps the last 5 copies of your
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
| Network | MaxPlayers | 4 | Most players in one game, host included (2-8). Only the host's setting counts |
| Network | PlayerName | | Your name as others see it. Empty = your Steam name |
| Network | Transport | Steam | Host/Join: `Steam` or `Udp` (direct IP connection). Auto always uses Steam |
| Network | HostAddress | | Join only. Steam: host's Steam name or SteamID64. Udp: host's IP |
| Network | AllowStrangers | false | Hosting over Steam: also accept players who aren't your Steam friends |
| Network | Port | 27555 | Udp only: port the host listens on |
| Network | SendRate | 20 | Position updates per second |
| Ghost | Material | Auto | `Auto`, `ShaderOnly`, `Off` (if the ghost causes problems, `Off` makes it plain purple) |
| Sync | Harvest | true | Share picked carrots |
| Sync | Economy | true | Share wallet and upgrades |
| Sync | Unlocks | true | Share world unlocks (needs Economy) |
| Sync | Robots | true | Only the host runs robots; others see copies following them |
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
- **"That game is full":** the host already has `MaxPlayers` players. The host can raise `MaxPlayers` (up to 8).
- **"The game was updated since the mod was set up":** run `Install.ps1` again. It regenerates the files BepInEx needs
  from the new version of the game.
- **"some features are off because the game changed":** the log's `Compatibility (...)` lines name exactly what's
  missing; only the affected features are off. Run `Install.ps1` again first; if it stays, the mod needs updating.
- **F7 does something else in the game:** set `JoinKey` to another key (for example `F9`).
- **Sending logs:** double-click **Collect logs** in the CarrotCoop folder. It
  saves a zip with the logs and settings on your desktop. No save files are included.
- **"Two purchases at once overspent the team's coins":** two players spent the same coins at the same moment. The
  wallet stays at zero and the difference is taken from the next earnings.
