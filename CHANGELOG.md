# Changelog

## Unreleased

- Mods can send bounded messages to the server or another peer and ask the server whether a connection is an admin. The independent `admin-list-guard` service makes dedicated servers and hosts ignore admin lists sent by peers, even if the channel is unavailable. Clients continue to accept the server’s snapshots. Valheim registers the list receiver on both roles, and on the server that receiver could overwrite the live list in memory.
- A received message carries its sender's connection handle for later replies. The server reserves a relay share for each ready client and leaves room in its socket queue for world sync.
- `Volund.Testing.NetKit` runs the same channel protocol off-game with a server, clients, a clock and seeded link faults.
- The offline checker supports `--role server`. Both baselines now record `no-body` for methods without managed IL. Packaging checks both builds and includes their assembly identities in the release notes.
- Coverage requires a method record in both baselines. Use `--client-baseline` or `--server-baseline` to check alternate files. A managed body appearing or disappearing exits 3, as does an unreviewed or stale client/server pair.
- Offline reports identify their role. Server baseline updates refuse the reviewed client module or a listed difference that has vanished.
- Compare a live report with the reviewed module version IDs using `scripts/volund-check.sh compare-live --report <file>`.
- The live summary starts with `Volund self-check | role …`, naming client, host or dedicated server. Dedicated servers mark local-player animator checks as not applicable.
- The startup self-check no longer loads an assembly by name to look for optional location components. It checks the two types at plugin start if their assemblies are present. Otherwise, it checks at the first world probe or location inspection.
- The live report records module version IDs without reading game files. Full-assembly type rename hints are available in the offline checker.
- Probe results now reach `Api.StatusChanged` subscribers, including Volund’s player-hold handler, on the next Volund `Update`. In 0.6.0 subscribers heard during the probe. `Api.GetStatus` still reflects the result immediately.
- Registry descriptions no longer name a consumer's tests. This wording change does not affect behavior.
- `owner-requests` routes bounded requests to a loaded body owner and reports claim endings. Coverage checks ownership-taking calls and bindings. NetKit can hand off, unload and rebuild bodies, delay each machine’s ownership view independently, and run the ordered ownership sweep. The router gives callers fair access to each destination, waits for socket room within the original deadline, reports owner departure, and expires effect listeners.
- Mods can read world time and schedule inputs, observe clock jumps and limit sleep skips on the server. `Schedule.Slot` gives the same 64-bit result for the same inputs. `NetKit` supports clock corrections and clients on opposite sides of a schedule boundary.
- Owner answers expose the responding connection. `Ended` reports an effect ending and `ListenerEnded` reports the router closing its listener. NetKit models area-limited record delivery and newer body data restoring a former owner.

- `body-holds` reserves a creature or loose item on its owner before charging the requester. Live offers restore a rebuilt incarnation or a new owner using the original deadline. A revocation fence keeps connected owners from writing simultaneously. Observers receive a 72-byte note. Renewals share the owner's frame budget. At the defaults each owner admits 25 holds and can sustain 100 after handoffs. Overflow must persist for 2.5 seconds before a paid hold ends. Registration checks that the confirmation period covers a lost renewal. The guide covers start-phase refunds, receipt recovery and host restarts.
- The victim owner records exact hit contributions, accepted status appliers and zero-damage displacement in memory. Living creatures replicate a summary of up to 122 bytes. Entries expire after 60 quiet world seconds. A former owner can retain the last bytes it wrote until it receives newer data. A Volund server excludes it from saves. A vanilla server can retain and save an earlier copy. Inherited contributions carry the `SummaryOnly` flag. Mods can supply player credit on an owned hit and read the owner's report synchronously at death and the frozen copy on a ragdoll or tombstone.
- `Health.Floor` limits damage to selected owned creatures. `HealthKit` exposes the same credit ledger and floor selection for off-game tests.
- Victim owners send bounded kill reports to the server. The server shares 64 report admissions per second across reporting connections and raises `Kills.Reported` with the reporting connection once per kill ID in 30 minutes. Each connected contributor receives `Kills.Credited` and remembers the last 2,048 IDs. An oversized legacy lethal marker stays on the victim and corpse.
- `Health.RequestHit` submits to the loaded owner through credit gates registered with `Health.AcceptCredit`. Owners refuse requests by default. The server can read contributions and kill reports by object key in unloaded zones.
- Tagged hits can return the new `HealthSubmission.CreditTooLarge` value. `DamageCause` gains `Skill`, `CreditPlayerId` and a constructor overload. Volund observes fresh effects in a postfix on `SEMan.AddStatusEffect(StatusEffect, bool, int, float, short)`. Floor selection uses `Character.Awake`. Live summary replication uses `ZDO.Deserialize` and restores its session-only key on `ZDOExtraData.Init`.

## 0.6.0 (Valheim 1.0.32)

First public release, verified offline against Valheim 1.0.32.

- **Player motion and wind:** Cooperating mods can lease local player motion, contribute wind, hold momentum across physics steps, and measure footing on steep surfaces.
- **Bodies, items, and health:** Body services check fixed contacts and arbitrate control over locally owned creatures and loose drops. Item and health APIs support inventory changes, healing, and damage interception.
- **Tooling and examples:** Includes portable movement contracts, a separate off-game testing kit (`Volund.Testing`), buildable example mods, and an offline dependency checker.
