# Release gates: the services together

Each service has its own in-game gate document: [peer channel](peer-channel-gates.md), [owner requests](owner-requests-gates.md), [world clock](world-clock-gates.md), [damage credit and health floors](health-credit-gate.md), [server records](server-records-gates.md), [body holds](body-holds-gates.md) and [driven creatures, loose bodies and standing routes](bodies-gates.md). The boot checks are in [releasing.md](releasing.md). This document adds the scenarios that only make sense with every service installed at once and the rows of services without a gate document of their own, and lists the smallest set of scenarios that must pass before a release is tagged.

Rules for every run:
- Valheim 1.0.32, both builds: a dedicated server and one client (`DS+1`), or single player or a listen host (`SP`).
- Use a throwaway world made for the run.
- A test-only plugin may read Volund's internal state by reflection, force a fault, and act as a server-side requester. It never ships.
- Collect `BepInEx/LogOutput.log` and `BepInEx/volund-selfcheck.json` from every machine after each run.

## Scenarios

1. **`server.all.idle-cost`** (`DS+1`)
   - On the server and on the client, register one channel, one owner-request handler, one hold scope, one record scope and one listener on each of `Kills.Reported` and `Kills.Credited`. Use none of them. Stand still in an ordinary area for 600 frames.
   - Measure managed allocation per frame with Unity's profiler (GC Alloc), once with Volund installed and once without it. The difference is at most 64 bytes per frame on average on each role. Off-game the same setup measures zero for every network service (`IdleCostTests`).
   - Record the frame time with and without Volund, and the time spent in Volund's patches on `ZDO.Serialize` and `ZDO.Deserialize` per object sent or received.
   - Key lookups: the test plugin fills a `Dictionary<ObjectKey, int>` with 100,000 keys (4 creators, 25,000 sequential IDs each) and probes it 800,000 times, half with keys that are present. Record the fill and probe times and the allocation during the probes. The probes allocate at most 256 bytes in all, and fill plus probes take under 2 seconds. Off-game this takes well under a second (`KeyEqualityTests`).

2. **`server.all.busy`** (`DS+1`, with a server-side requester)
   - Ten creatures fight the client's player, three of them under holds requested from the server. Owner requests run at 8 per second to the client's creatures. A 16 KB server record is granted twice a second for 30 seconds. A consumer channel sends 50 frames a second from the client to the server.
   - Each second, record from the server's self-check report and the test plugin: object-sync bytes sent to the client per round, the client's socket queue, `RateLimited` results per service, `peerRateDrops`, `peerRelayDrops`.
   - The library's replicated bytes per round stay within the guide's estimate (81 per held body, at most 131 per struck creature, 19 per player).
   - No hold ends with `Owner renewal capacity reached`, and none ends because its owner heard nothing for `ConfirmSeconds`.
   - Drive on each held creature is continuous: renewals every `ResendSeconds` keep its lease from lapsing (`ConfirmSeconds` ≥ 2 × `ResendSeconds` + 1 covers a lost renewal and the probe's age). Over the workload, the longest real-time gap between two drive steps is at most the longest frame interval in the same span plus one fixed step, with 10 ms for timer resolution. A lapsed lease would show as a gap of a round trip or more.
   - Every kill raises exactly one `Kills.Reported` on the server, and each contributor gets one `Kills.Credited`.
   - Every owner request gets exactly one final answer, none of them `NoAnswer`.
   - After the grants stop, the client's `RequestOwn` returns the last revision, whole, within 10 seconds.
   - `peerRateDrops` stays zero.

3. **`server.all.peer-fault`** (`DS+1`)
   - With a hold running, an owner request outstanding and a record scope registered, the test plugin forces a fault in `peer-channel` on the server and, in a second run, on the client.
   - Within that frame, `Api.GetStatus("peer-channel").State` is `Disabled`. `owner-requests`, `server-records` and `body-holds` are `Disabled`, each with one failure whose `Outcome` is `dependency` and whose `EntryId` is `peer-channel`. `damage-credit` is `Degraded` with the same kind of failure. `world-clock`, `admin-list-guard` and `health` stay `Available`.
   - Subscribers to `Api.StatusChanged` hear each of those five changes on the next Volund `Update`, not inside the frame that faulted.
   - The log has exactly one line starting `Volund: peer-channel disabled after a fault in`, and one line for each of the four dependents naming `peer-channel`, and no exception.
   - The outstanding owner request answers once with `Unavailable`. The held body stops moving under the hold within `ConfirmSeconds` (2 seconds at the defaults). New `ServerRecords.Register`, `BodyHolds.Register` and `OwnerRequests.Handle` calls throw `ServiceUnavailableException` naming the dependency.
   - In a third run the test plugin forces a fault in health floor selection instead. `health` becomes `Degraded` with failure `health.floor`, `Health.Floor` throws `InvalidOperationException`, and an ordinary hit, `Health.TryHeal` and a damage rule registered with `Health.Intercept` behave as without floors. The log has one line naming `health.floor`.

4. **`player.knockback`** (`SP`, host only)
   - The local player takes the same scripted hit (no damage, `m_pushForce` 40) with no handle, with a `PlayerKnockback` factor of 0 and with a factor of 2. After each hit the row reads the magnitude of the player's `m_pushForce`, as `surface.push-velocity` does. Factor 0 leaves 0, factor 2 leaves twice the control within 0.1%, and after the release the control's value returns.
   - The player's own recoil, the call `Attack.OnAttackTrigger` makes for a weapon's `m_recoilPushback` (`ApplyPushback(-forward, force)`, Attack.cs:646), pushes the player with no handle and leaves 0 at factor 0.
   - No Volund warning or error.

5. **`player.melee-reach`** (`SP`, host only)
   - The local player equips `SwordBronze` and holds a `MeleeReach` factor on it. A still boar stands with its near surface at 1.5 times the sword's native `m_attackRange` from the swing's origin, in the player's look direction.
   - The player swings at factors 1, 2 and 0.5. After each `Attack.Start` the row reads the swing's own `m_attackRange`: the factor times the native range, while the shared attack keeps the native range. Each swing's trigger fires; factor 2 hits the boar, factors 1 and 0.5 miss it.
   - A second `SwordBronze` of quality 2 is in the bag, with an `m_shared` object of its own; if both swords share one, the row fails as a fixture. With the handle on the first sword at factor 2, `MeleeReach.Factor` reads 2 for the second, and a swing with the second has twice its native range and hits the boar.
   - With the sword's handle still at factor 2, the player equips a melee weapon of another kind, holding no handle, and swings at a boar 1.5 times its native range away. The swing keeps the native range and misses.
   - No Volund warning or error.

6. **`player.drive-release`** (`SP`, host only)
   - A motion lease drives the local player at rest on the ground. In the control run nothing else happens; in the two others the player swings `SwordBronze`, and the row waits until the swing has stored at least 2 m/s of movement (`Character.m_rootMotion` times the game's factor of 55).
   - The lease is then released, or taken over by a second lease that walks. The row counts the game's own walking steps and reads the player's horizontal speed after exactly one. In both runs it is within 0.1 m/s of the control.
   - No Volund warning or error.

7. **`items.foreign-throw`** (`SP`, host only)
   - A chest that the host owns holds a `SwordBronze` and a stack of 5 `Wood` with the row's item record on it, whose split rule counts its calls. A Harmony prefix of the row's own on `Inventory.Changed` counts its runs for that chest's inventory and throws once when told to, before the chest's own listener has run.
   - The row runs twice with the same checks, first without the throw. It commits a record on the sword. The patch runs once, and throws 0 times in the control and once in the second run. The commit answers `Ok` and `items` stays `Available`. A second inventory loaded from the chest's saved bytes (`ZDOVars.s_items`) holds the new record, which the bytes did not hold before the commit.
   - The next commit consumes one wood. While the split rule refuses, it answers `Refused` and takes nothing; when the rule allows, it answers `Ok`, and the saved bytes hold the new record and one wood less. The rule was asked both times.
   - The control logs no Volund warning or error. The throw logs exactly one warning, naming `Inventory.Changed` and the exception and saying that the service stays on, and no error. A repeat in one game names the count and the last exception instead. Within a minute of that place's last line it is counted first, and the row waits up to 65 s for its line.

8. **`items.batch-room`** (`SP`, host only)
   - A chest that the host owns holds one `SwordBronze`, which does not stack, and enough other tools to leave five free cells. The row runs twice with the same checks, first without a record on the sword.
   - `Inventory.CanAddItem` answers true for five more swords and false for six. The game's `AddItem` then places the five: the chest holds six swords and has no free cell, and the first sword still has its record.
   - The same with a stackable item, again first without a record: a stack of `Wood`, a plain stack four short of full, and two free cells. The stack is full without a record, and holds five with one. The chest answers true for two full stacks and four units and false for one more. `AddItem` splits the batch into three parts: every unit is in the chest, no cell is free, the first stack is unchanged and nothing lies on the ground.
   - No Volund warning or error.

9. **`items.ground-merge`** (`SP`, host only)
   - Two equal `Coal` drops of one unit lie side by side, and the row calls the game's private `ItemDrop.AutoStackItems` on one of them, because the game does so only with more than 200 drops loaded, which a row cannot arrange. The row's merge rule counts its calls.
   - Another `Coal` drop within 6 m fails the row as a fixture, because the game would merge it too.
   - Control: two drops without a record become one of two units, and the rule is not asked, although it would refuse.
   - Two drops with equal records: a rule that refuses leaves both, each with one unit and its record; a rule that accepts makes them one of two units with the record. The rule is asked once each time.
   - No Volund warning or error.

10. **`items.stand-split`** (`SP`, host only)
    - An item stand (`itemstandh`) and an armor stand (`ArmorStand`) each get an item from the local player's bag through their own `UseItem`, the armor stand through its slot's switch. The item, a `SwordBronze` or an `ArmorBronzeChest`, carries the row's record. The row sets its count to two itself, because neither item stacks in the game. The row's split rule counts its calls.
    - Refused: the rule is asked once, for one unit. The game's repeating `UpdateAttach` has stopped, nothing is queued, the stand is empty and the bag keeps both units.
    - Accepted: the rule is asked once. The stand holds one unit with the record, and the bag the other with the record.
    - The stand is emptied and the last unit goes on it without the rule being asked, although it would refuse.
    - No Volund warning or error.

11. **`items.patched-search`** (`SP`, host only)
    - A chest holds a stack of 5 `Wood` with a record first and a stack of 5 without one second. The row adds one plain `Wood`, first as a control, then with a Harmony postfix of its own on `Inventory.FindFreeStackItem` that only counts its runs.
    - Both times the plain stack grows to 6, the recorded stack is unchanged and no new cell is taken. The postfix ran only in the second run.
    - No Volund warning or error.

12. **`items.stale-chest`** (`SP`, host only)
    - Two chests that the host owns each hold the same sword with the row's record. Only their other item, which has no record, differs.
    - Control: only `s_inUse` is written into the first chest's network record, so its data revision moves. A commit on the chest's item answers `Ok`.
    - The second chest's stored bytes are written into the first chest's record, as an update from another machine would do. In the same frame a commit with a snapshot from before the write answers `Stale`, and so does one with a new capture. After each, the stored bytes are still the second chest's.
    - Within 3 s the game has read those bytes into the chest's live list. A new capture then commits with `Ok`, and the stored bytes hold every item and the new record.
    - The same with the first chest's own bytes while it is in use (`Container.SetInUse(true)`): a new capture is still refused after 2.5 s. Once the chest is let go, the game reads the bytes and a new capture commits as above.
    - No Volund warning or error.

13. **`items.record-events`** (`SP`, host only)
    - An `ArmorBronzeChest` in the local player's bag carries the records of two test sources, and both listen to item events. The row fails as a fixture when the player already has one.
    - A commit removes the first record: only the first source hears `Left`, once, with the old payload and the item's cell. A commit adds it again: only the first source hears `Entered`.
    - The item is put on, and each source hears `Equipped` once. An `EquipmentEdit` removes the first record: only the first source hears `Left` and then `Unequipped`. A second one adds it again: only the first source hears `Entered` and then `Equipped`.
    - Afterwards the item is gone and the player wears what they wore before.
    - No Volund warning or error.

14. **`items.equip-completion-outage`** (`SP`, host only)
    - Needs the game argument `--volund-test-outages`. Without it the row is registered explicit-only.
    - The row gives the local player a piece of armour that takes time to put on, and puts it on through the game's equip queue (`UseItem`). A test prefix on `Humanoid.EquipItem` asks `Items.TakeEquipCompletion` with the queued action each time the player equips that item.
    - A test outage switches `equip-completion` off. The service then reads as not usable, the item is still equipped within its equip time plus 5 s, and the one call that completes it gets `false`.
    - The outage ends and the service is usable again. The item is taken off through the queue and put on again the same way: the one call that completes it now gets `true`.

## The smallest set before release

A row added after 0.7.0 must pass on the library of the release that adds it. For 0.7.0, every runnable row that the set had then must pass on the sixth drop's library (`c6be7b3`) or carry forward its fifth-drop single-player pass with a recorded reason. A pass stands when the row uses host identity or otherwise cannot reach the dedicated-server player-ID fix. Rows the tooling cannot run leave the set and are listed below. The [candidate checks](releasing.md) must also pass.

| Service | Scenarios |
|---|---|
| Boot ([releasing.md](releasing.md)) | `boot.server`, `boot.client`, `boot.compare-live` (at the release candidate), `boot.host` |
| Peer channel | `channel.local`, `server.channel.hello`, `server.channel.loopback`, `server.channel.admin`, `server.channel.closed-socket` |
| World clock | `clock.sleep-limit`, `server.clock.sleep-limit`, `server.clock.validity`, `server.clock.headless` |
| Damage credit and floors | `credit.direct`, `credit.status.poison`, `credit.corpse`, `health.floor.paths`, `server.health.floor`, `server.credit.request-own`, `server.credit.credited`, `health.split.full`, `health.split.part`, `health.split.poison`, `health.foreign-throw`, `health.stale-heal`, `health.hit-twice`, `health.lethal-write`, `text.ill-formed` |
| Items | `items.foreign-throw`, `items.batch-room`, `items.ground-merge`, `items.stand-split`, `items.patched-search`, `items.stale-chest`, `items.record-events` |
| Owner requests | `owner-request.local`, `server.owner-request.unloaded` |
| Server records | `records.local`, `records.local.unregistered`, `latch.local`, `server.records.request`, `server.records.tamper`, `server.records.restart`, `server.records.own-read`, `server.latch.once`, `server.worldkeys.protect`, `server.records.oracle`, `server.records.connection-grant`, `server.records.save-cost` |
| Body holds | `holds.local.rebuild`, `holds.local.expiry`, `holds.local.save-load`, `holds.local.pause`, `server.holds.rebuild-alive`, `server.holds.from-server`, `server.holds.owner-relog`, `server.holds.restart`, `server.holds.note-wire`, `server.holds.world-load-sweep`, `server.holds.relog-slots`, `server.holds.payer-death` |
| Driven creatures, loose bodies and standing routes | `bodies.wider-clearance`, `bodies.standing-seam`, `bodies.drive-pose`, `bodies.deck-release`, `bodies.capture-past-body`, `bodies.shifted-clearance`, `bodies.gate-outlives-lease` |
| Player holds | `player.knockback`, `player.melee-reach` |
| Motion | `player.drive-release` |

### Not proven in a game for 0.7.0

- `server.records.crash`. The bench now reopens the same throwaway world after `quit_unsaved reopen`, and the row runs in one launch: `game-test-server.sh volund.server.records.crash --throwaway-world` (on any other world it skips). The kit's tests prove record consistency after a server crash. For 0.7.1 the row passed a game run on its branch (2026-12-04), and it runs again in the 0.7.1 release gates on the merged tip.
- `server.clock.vanilla`. Runs in one launch against the server flavour without Volund (`peer` in `bench.toml`): `game-test-server.sh volund.server.clock.vanilla --flavour peer`. That server still carries the bench's harness. For 0.7.1 the row passed game runs on its branch (2026-12-04 and 2026-12-05), and it runs again in the 0.7.1 release gates on the merged tip.
- `credit.vanilla-server`. Runs in one launch against the same server, its restart included: `game-test-server.sh volund.credit.vanilla-server --flavour peer`. For 0.7.1 the row passed game runs on its branch (2026-12-04, and 2026-12-05 with its fixture and omission checks), and it runs again in the 0.7.1 release gates on the merged tip.
- `server.channel.vanilla-peer`. Needs a client without Volund on a Volund server. The bench's test client always runs the scenario plugin, which needs Volund, and a run has one client, so the row stays explicit-only. The protocol mismatch half is its own explicit row, `server.channel.protocol-mismatch`, and needs a second protocol build. Not run in 0.7.1. No in-game coverage.
- `credit.receive-parity`. Needs a second client and a mixed installation with credit off. No in-game coverage. Runs when a second account is available.
- `server.credit.report`. Needs a second client as spectator and control over lookup, forwarding and restart timing. No in-game coverage. Runs when a second account is available.
- `pair.health.split`. Needs a second client that owns the creature A hits. The row is explicit-only. No in-game coverage. Runs when a second account is available.
- `credit.outage-unchanged`. Called `credit.vanilla-unchanged` in the 0.7.0 gate text; renamed because it compares credit on and off inside one Volund build, not against a game without Volund. The row is written for 0.7.1 (single player and one client on dedicated, `lib` flavour). Its first runs failed in both modes on keys two separate creatures cannot hold equal. The corrected row passed in both modes on its branch (2026-12-05), and it runs again in the 0.7.1 release gates on the merged tip. Every key's value is compared exactly except these. `s_spawnTime`: within each victim's own spawn window (two creatures spawn at two times). `s_seed`: exact once its value is checked to be the victim's own ZDO ID hash, which `Humanoid.Awake` writes (Humanoid.cs:159-163); two creatures have two IDs. Sampled keys, written by the game every fixed step, late update or 0.2 s and never in a hit's own call (Character.cs:842, 2027-2108, 3987-3994; ZSyncTransform.cs:186-189, 241-245; CharacterAnimEvent.cs:466-483): `s_bodyVelocity`, `s_velHash`, `s_bodyVelHash`, `s_tiltrot` and the local player's `s_lookTarget`. They are checked in separate parts. Key presence: a sampled key is visited when either pass holds it before or after the hit, so a key the hit removes in both passes is still visited, and the complete key set after each hit must match between the passes. Same frame: on a hit read in its own frame, the hit's own call must not write or remove the key in either pass. Poison ticks get no same-frame check, because nothing is read in the tick's own frame before it. Values, where both passes hold the key after the hit: velocity under 0.01 m/s in each pass, and the player's look targets within 0.05 m. Tilt has two value bounds. The arc residual requires both tilts to lie on one arc from upright, within 0.01 degree. The two tilts may also be at most one fixed step of the visual's turn apart, which is `dt * m_groundTiltSpeed` (Character.cs:183, 2062), 1 degree at the defaults. The ground normal itself is not read. Made alike: each pass hits only after every creature's first `s_lookTarget` write (CharacterAnimEvent.cs:116, 475-483), so a creature's look target and the key set are exact; a hit in a creature's first 0.2 s, before that write, is not covered. Creature AI is off in both passes. The row compares what `MonsterAI.OnDamaged` sets on a hit (MonsterAI.cs:184-200): the alert through its key, and the target by role, with the weapon hit's victim checked to target the player. It does not read the target's last-known position or what BaseAI's update then does (finding enemies, moving, attacking, fleeing). The kill raises the local player's EnemyKills by exactly one in each pass, and the whole statistic delta matches. The sampled keys leave unproven a credit-caused change to a body's motion, tilt or the player's look that shows only in later steps and stays under those bounds, and, on poison ticks, whether the tick's own call writes them. It compares credit on with credit off inside one build. It does not compare against a game with no Volund at all, so it cannot see a change Volund's patches make that an outage leaves in place. The flagged remote player's part is not covered; it runs when a second account is available.
- `server.all.idle-cost`. Needs a Volund-free baseline and a Unity profiler capture. `IdleCostTests` and `KeyEqualityTests` cover the logic off-game. Follows.
- `credit.sync-cost`. Needs a switch to turn credit off in the same build and capture of individual sends. No in-game coverage. Due in 0.8.
- `server.all.busy`. Needs public per-service rate-limit counters and a server-side workload fixture. No in-game coverage. Due in 0.8.
- `server.all.peer-fault`. Needs a way to force faults on a dedicated server. A consumer mod exercises fallback after client outages. The dedicated fault and its dependency effects still need a run. Due in 0.8.
- `server.owner-request.from-server`. Needs a fixture that fills the world-sync queue. `server.owner-request.unloaded` and `server.owner-request.rebuild` cover the path without pressure. Follows.
- `server.records.exclusion`. Needs a modpack setup that can run the restart check. A consumer mod's pack runs exercise records beside six third-party mods without asserting the order. Follows.
- `server.records.forged-vehicle`. Needs an edited save because the game never saves the non-persistent vehicle. The kit's tests cover the forged object. Follows.
- `server.records.fail-closed`. Needs a listen host with a remote client and a way to force startup and replication faults. The kit's tests cover the filter failures. Follows.
- `clock.ready`. Needs a listen host to check readiness after a saved reload or failed load. The kit's tests cover the logic. `server.clock.validity`, `clock.sleep-limit` and `server.clock.headless` cover ordinary loads in a game. Follows.
- `holds.local.pause-locomotion`. Needs a public service stop and fixtures for setup timeout, world exit, reload and ownership change. A consumer mod's creature-pause row covers the pause while the hold is live. The endings still need a run. The row stays explicit-only until its endings have fixtures.
- `holds.local.unload-ending`. Explicit-only: it destroys the Volund plugin object on a listen host while a hold is live. No in-game coverage.
- A client refusing a link that carries its own number, and not counting itself the server. Producing the case needs a server that announces the client's own number. `PeerSelfConnectionTests` and `PeerAdmissionWiringTests` cover it off-game. No in-game coverage.
- A live connection whose session number changes. Producing the case needs a modified crossplay client. `PeerNumberChangeTests` and `PeerTableTests` run the shared code: `Left`, no link for a second, then `Joined`, with the sender's limits kept. No in-game coverage.
- One of Volund's own hooks throwing inside a hit, a heal or an inventory notice. Nothing in the library can force it, so no row shows it. `HealthGateTests` reads the built `Volund.dll` and fails when a hook that runs there has no gate of its own, and `GameCallTests` and `HealthFaultTests` run the shared code: a fault of a gated step turns the service off, the hit goes on, and every payer is answered once. No in-game coverage.
- A paid heal just after a real change of owner. It needs two machines. `health.stale-heal` makes the same state by hand on one: it writes the wound into the creature's record, so the game still remembers the old health. No in-game coverage of the change of owner itself.
- A credit summary dated ahead of the receiver's clock. It needs a second machine that sends one, so there is no row. `CreditSummaryTests` and `CreditArrivalTests` run the shared code: the summary counts from its arrival on a machine that only received it and on one that took the creature over, and ends 60 world seconds later. `ReceivedCreditWiringTests` reads the built `Volund.dll` and shows that both readers in the game use the arrival. No in-game coverage.
- `health` turning off between a rule at `BeforeStatusDamage` and the end of the same hit. `TestOutages.Inject`, called from another mod's hook there, could force it, but no row does. `GameCallTests` runs the shared code: the payer is told the parts were applied whenever the game goes on to the effects. No in-game coverage.
- `IBodyPath.Clearance` with a departure and a bystander. The departure exempts only its own player (`departure.Player`); any other player in the way blocks the path. Needs a second client: one player departing and another standing in the path. No in-game coverage. Runs when a second account is available.

What stays unproven until two real clients exist: a relay between clients keeping the true sender, and membership events; credit on another client's creature, the handoff of a ledger summary and status credit across owners; a request to a body another client owns, an owner whose view lags and two machines that both believe they own; the hold fence across a real ownership change (no two machines driving one body), observer notes and forged releases; account isolation, binding and the latch race; client clocks agreeing at a schedule boundary; a floor after an ownership transfer. The off-game kit proves the rules of each, but not the game's real ownership timing.

### Not proven off-game

These decisions sit in game-side code that the unit tests do not compile. Their tests cover a helper, not the helper's use in the game code.
- The queries of `IBodyPath` and `IBodyCorridor` that answer from a gathered corridor. `CorridorGatherTests` runs the decisions of `CorridorGather`: `MustGather` (reuse the corridor, widen it or gather for the column alone) and the coverage tests. It also reads the built `Volund.dll` and shows that `Clearance`, `DrySupport`, `TryLandingFloor` and `LiquidLevel` ask before they read the list, not that they then find what stands there. `bodies.wider-clearance` and `bodies.shifted-clearance` (single player) show that in a game for all but `LiquidLevel`, which has no row.
- A standing route across two terrain tiles. `StandingRouteSeamTests` shows that `Measure` calls the seam test on the two-tile branch, not that it uses the result. The behaviour is proven in game by `bodies.standing-seam` (single player), which fails when the seam's result is ignored.
- `IBodyPath.Clearance` with a departure and a bystander. `DepartureExemptionTests` tests `DepartureExemption.Exempts` only. Its use inside `Clearance` is proven neither off-game nor in a game on this machine: restoring the earlier unguarded calls there would pass every test and every row that runs here. The in-game row needs a second client (see the entry under "Not proven in a game" above).
