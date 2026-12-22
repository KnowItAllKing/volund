# Driven creatures, loose bodies and standing routes game gates

Every row runs on a host in single player.

| Scenario | Assertions |
| --- | --- |
| `bodies.wider-clearance` | Drop an item and build a floor beside it, between the narrow and the wide clearance. Inspect the item twice. On the first inspection's path, one wide `Clearance` reports `Structure`. On the second inspection's path, a narrow `Clearance` first reports `None`, then a wide `Clearance` on the same path reports `Structure`: a clearance wider than the corridor already gathered gathers again. No Volund warning or error. |
| `bodies.standing-seam` | Stand the player on a terrain tile and measure its standing route: it reports grounded on the support's own tile. Move the player to a terrain tile that shares no edge with the support's tile, dry and with nothing standing on it: the same route does not report grounded. No Volund warning or error. |
| `bodies.drive-pose` | A `Boar` runs after a follow target; before the drive its animator's `forward_speed` is above 0.5, or the row fails. A lease claims it and answers zero velocity for a second, then lifts it at 1 m/s for a second. At the end of each, `forward_speed` and `sideway_speed` on the animator are within 0.05 of 0, and their values in the creature's ZDO, which the other clients get, are 0. A speed in the ZDO may keep a value of up to 0.05 when the animator was already within 0.01 of 0 at the start, because the game's setter then sends nothing. At the end of the lift `IsOnGround()` is false. The `Boar`'s animator has no `onGround`, and the row logs that. A second part does the same with a `FallenWarrior`, which has the player's animator: `onGround` is true just after the catch, equals `IsOnGround()` after the second of zero velocity and is false when lifted. If the `FallenWarrior` does not run within 8 s, the row holds it where it stands, and the names of its checks say that the running part was the `Boar`'s. A creature whose animator lacks a parameter its part needs fails the row with the missing names. No Volund warning or error. |
| `bodies.deck-release` | A raft rests on flat ground, and a creature with its AI off stands on the deck until the game has stored its spot there (`GetStandingOnShip()` is the raft and `m_lastAttachBody` its rigidbody), or the row fails. A lease moves the creature about 2 m along the deck, sets it down and is released. At the release it stands on the raft, at least 1.5 m from the stored spot in the ship's own space. After 25 of the game's walking steps it is within 0.3 m of where it was released. No Volund warning or error. |

Not run here:

| Case | Assertions |
| --- | --- |
| Departure and bystander | One player departs while a second client's player stands in the path. `IBodyPath.Clearance` with the departure exempts only the departing player (`departure.Player`); the bystander blocks the path. Needs a second client, so there is no scenario yet and no in-game coverage. The decision's helper is tested off-game; its use inside `Clearance` is not (see "Not proven off-game" in [release-gates.md](release-gates.md)). |
