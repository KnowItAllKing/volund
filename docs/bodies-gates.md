# Loose bodies and standing routes game gates

Both rows run on a host in single player.

| Scenario | Assertions |
| --- | --- |
| `bodies.wider-clearance` | Drop an item and build a floor beside it, between the narrow and the wide clearance. Inspect the item twice. On the first inspection's path, one wide `Clearance` reports `Structure`. On the second inspection's path, a narrow `Clearance` first reports `None`, then a wide `Clearance` on the same path reports `Structure`: a clearance wider than the corridor already gathered gathers again. No Volund warning or error. |
| `bodies.standing-seam` | Stand the player on a terrain tile and measure its standing route: it reports grounded on the support's own tile. Move the player to a terrain tile that shares no edge with the support's tile, dry and with nothing standing on it: the same route does not report grounded. No Volund warning or error. |

Not run here:

| Case | Assertions |
| --- | --- |
| Departure and bystander | One player departs while a second client's player stands in the path. `IBodyPath.Clearance` with the departure exempts only the departing player (`departure.Player`); the bystander blocks the path. Needs a second client, so there is no scenario yet and no in-game coverage. The decision's helper is tested off-game; its use inside `Clearance` is not (see "Not proven off-game" in [release-gates.md](release-gates.md)). |
