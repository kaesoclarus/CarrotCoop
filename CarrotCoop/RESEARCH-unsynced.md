# What isn't synced yet, and how it could be

Findings from the game's code (demo, interop dump, 2026-11-25). Nothing here has been tried in game yet.

The game's save (`WorldSave`) lists every kind of state the world remembers, and most objects have a
`Capture()` / `Restore(save)` pair the game itself uses for saving and loading. That's the safest hook for syncing:
read with `Capture()`, apply with `Restore()`, the same polling approach the unlock sync uses.

## 1. Robots (DONE in 0.8.2: host runs them, joiners' copies are puppets) and collector drones (no change needed)

Collector drones turned out to be fine: `DroneSwarm` is a player tool that spawns them in that player's own world
only, and what they pick is shared like any harvest.


`QuadrillionCarrots.AI.Robot` (states: PluckCarrots, CollectCarrots, PickupBox, DeliverBox, SellBox, PoweredOff,
GoHome...), `CollectorDrone` / `DroneManager`. Saved as `RobotSave` (type, carried carrots, position, zone) and
`DroneSave`.

**Problem:** every player's game runs its own copy of every robot. Robot plucks go through `CarrotBitSet.Add`, so
they're shared as harvests, and robot sales earn coins in each game, which all flow into the team wallet. With 4
players the team's robots earn ~4x.

**Plan:** only the host runs robots and collector drones. On joiners, put them in their powered-off state (there's a
`PoweredOffState`) or disable the component, and show the host's robots by streaming their positions (like
player ghosts, ~5 updates/s). Needs an in-game check of the cleanest way to switch them off.

## 2-4 (removal part): DONE in 0.8.4 as unlock kinds 14-16 (pullable-prop, explosive-carrot, mandragora)

Unverified: whether runtime-spawned mandragoras/explosive carrots get the same save ID in every game. The startup
log prints sample IDs ("Unlocks: sample id") to check.

## 2. Pullable props: easy

`PullableProp` (things you pull out of the ground for coins), managed by `PullablePropManager` (`_props`
dictionary, ids from the save). Save: `PullablePropSave { Health, Harvested }`.

**Plan:** poll each prop's `Capture()`; when one becomes harvested (or loses health), send it; others call
`Restore()`. The coin reward already flows through the wallet.

## 3. Explosive carrots: easy for removal

`ExplosiveCarrot`: `Capture()` / `Restore(ExplosiveCarrotSave { Removed, Position })`, `Die()`, `Explode()`.

**Plan:** share "removed" (killed or exploded): others call `Restore` with `Removed = true`. Each game still runs its
own chase/explosion behaviour, which is fine for a short-lived enemy.

## 3 + 4 (movement too): DONE in 0.10.0 (built and unit-tested; not yet tried in game)

Answer to the open question above: mandragoras get a random id in every game (`runtime/<guid>`), so matching removals by
save id or scene position never worked properly. Now the joiner's creatures are replaced by the host's, under the host's
ids (`WorldService.SpawnMandragora/SpawnExplosiveCarrot` take one). Whoever wakes or hits a creature runs it, since it
reacts to that game's player. The game only spawns them while loading a world.

## 4. Mandragora creatures: original notes

`AI.Mandragora` with states Sleep / Scream / Escape / Run / Death. Save: `MandragoraSave { Removed, AreaId, Position,
Health, Activity, ... }`.

**Plan:** share "removed" (caught) like explosive carrots. Matching their running around would need the host to run
them and joiners to show copies: a bigger job, later.

## 5. Carrot boxes: DONE in 0.10.0 (built and unit-tested; not yet tried in game)

Ended up slightly different from the plan below. The host decides who owns a box (`BoxTable`); a joiner asks before
picking one up, and whoever throws a box simulates it until it rests. What the game does, from the ISIL dump: boxes are
pooled; only `Inventory.CollectCarrot`, `CollectorDrone` and loading a save spawn them, and only selling despawns them
(`SellPoint.TrySellBox`, `SellPoint.Interact`, `Robot`), so a hook on `WorldService.DespawnCarrotBox` sees every sale.
A box a joiner carries is saved by the host as a free box where the joiner stands, so it's never lost.

Original notes:

`CarrotBox`: `Amount`, `CarrotsByField`, carried by a player or robot, physics, sold at sell points. Save:
`CarrotBoxSave { Amount, Position, Rotation, IsPlayerCarried, RobotId }`. Boxes are spawned at runtime with no
stable id.

**Plan:** the host owns boxes (spawn, position, who carries it); joiners see copies. Selling a box gives coins
through the wallet. Depends on 1 (robots carry boxes).

## 6. Loose (dug-up / dropped) carrots and partial damage: leave personal

Dropped carrots are physics bursts (`PhysicalCarrotBurst`: position, amount, scatter, impulse; saved as
`DroppedCarrotBurstSave`). Partial damage is `TimedCarrotDamage` on planted carrots.

**Recommendation:** don't sync. Each player's loose carrots are their own to pick up (their coins are shared anyway
when sold). Copying bursts to every game would let each player pick up the same carrots: duplicated income. Partial
damage only matters for a moment before the carrot is picked, and the pick itself is synced.

## Suggested order

1. Robots/drones only on the host (+ positions for joiners). Prevents multiplied income.
2. Pullable props, explosive carrots, mandragora removal (one small feature, same pattern as unlocks).
3. Carrot boxes. (done)
4. Mandragora movement (optional).
