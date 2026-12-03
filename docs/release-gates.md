# Release gates: the services together

Each service has its own in-game gate document: [peer channel](peer-channel-gates.md), [owner requests](owner-requests-gates.md), [world clock](world-clock-gates.md), [damage credit and health floors](health-credit-gate.md), [server records](server-records-gates.md) and [body holds](body-holds-gates.md). The boot checks are in [releasing.md](releasing.md). This document adds the scenarios that only make sense with every service installed at once, and lists the smallest set of scenarios that must pass before a release is tagged.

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

## The smallest set before release

A release is not tagged until every scenario in this table passes on both builds where its side allows. Scenarios marked `2C` need a second client account and are not in this set.

| Service | Scenarios |
|---|---|
| Boot ([releasing.md](releasing.md)) | `boot.server`, `boot.client`, `boot.compare-live`, `boot.host` |
| Peer channel | `channel.local`, `server.channel.hello`, `server.channel.loopback`, `server.channel.admin`, `server.channel.vanilla-peer` |
| World clock | `clock.ready`, `clock.sleep-limit`, `server.clock.sleep-limit`, `server.clock.validity`, `server.clock.headless`, `server.clock.vanilla` |
| Damage credit and floors | `credit.vanilla-unchanged`, `credit.direct`, `credit.status.poison`, `credit.corpse`, `credit.sync-cost`, `credit.receive-parity`, `credit.vanilla-server`, `health.floor.paths`, `server.health.floor`, `server.credit.report`, `server.credit.request-own` |
| Owner requests | `owner-request.local`, `server.owner-request.from-server`, `server.owner-request.unloaded` |
| Server records | `records.local`, `latch.local`, `server.records.exclusion`, `server.records.request`, `server.records.tamper`, `server.records.forged-vehicle`, `server.records.restart`, `server.records.crash`, `server.records.own-read`, `server.latch.once`, `server.worldkeys.protect`, `server.records.oracle`, `server.records.save-cost`, `server.records.fail-closed` |
| Body holds | `holds.local.rebuild`, `holds.local.expiry`, `holds.local.save-load`, `server.holds.rebuild-alive`, `server.holds.from-server`, `server.holds.owner-relog`, `server.holds.restart`, `server.holds.note-wire`, `server.holds.world-load-sweep` |
| All services | `server.all.idle-cost`, `server.all.busy`, `server.all.peer-fault` |

What stays unproven until two real clients exist: a relay between clients keeping the true sender, and membership events; credit on another client's creature, the handoff of a ledger summary and status credit across owners; a request to a body another client owns, an owner whose view lags and two machines that both believe they own; the hold fence across a real ownership change (no two machines driving one body), observer notes and forged releases; account isolation, binding and the latch race; client clocks agreeing at a schedule boundary; a floor after an ownership transfer. The off-game kit proves the rules of each, but not the game's real ownership timing.
