# Body holds: in-game gates

These scenarios prove what the off-game kit cannot. The kit proves the hold rules against simulated bodies, ownership and object data. Only the game shows real creature claims, zone unloads and rebuilds, sleep skips, saves and server restarts, and the observer note in real object data with its `ZDO.Serialize`, `ZDO.Deserialize` and world-load hooks (`src/Volund/Game/HoldNetwork.cs` and `HoldNetwork.Notes.cs`).

Rules for every run:
- Use a throwaway world made for the run. Record the Valheim version of every machine.
- A test plugin registers one `BodyHoldRules` subclass with `BodyHolds.Register(new Source("volund.test", "hold"), rules)` on the server and on each client. It keeps the default timing: `ResendSeconds` 0.5, `ConfirmSeconds` 2, `PrepareSeconds` 1, `MaxSeconds` 60, `MaxPerPayer` 4.
  - `ServerAdmit` returns null.
  - `OwnerPrepare` returns `HoldPrepare.Ready(ownerData)`, where the owner data records a contact point in the body's local frame.
  - `OwnerRestore` rebuilds the contact point from `OwnerData` and returns true when it is within 0.1 m of the recorded one.
  - `Step` returns a small fixed velocity.
- The test plugin logs every callback with real time, world time (`ZNet.instance.GetTimeSeconds()`), the machine, the hold ID and the body's `ZDOID`. A "write" is one `Step` call on the owner. A "debit" is a `tryPay` call that returns true. A "refund" is one call of the refund callback.
- Unless a scenario specifies a dropped item, use an ordinary creature that is not dead, flying, swimming, attacking or asleep. Get its key with `Peers.KeyOf(character)`. "Ready" means `CreatureBodies.HandoffReady(character, out _)` returns true.
- "The note" is the byte-array field `"volund.body.hold-note.v1".GetStableHashCode()` on the creature's `ZDO`. "No note" means `zdo.GetByteArray(thatHash, null)` returns null.
- A test-only fixture plugin may act as a requester on the dedicated server, measure `ZDO.Serialize` output, change an object's owner on the server, or send forged frames from a client. It never ships.
- After each run, collect `BepInEx/LogOutput.log` and `BepInEx/volund-selfcheck.json` from every machine. Assert that the logs contain no Volund exception and no `Volund: body-holds disabled after a fault` line, and that `Api.GetStatus(ServiceNames.BodyHolds).IsUsable` is true at the start.

## Single player or a listen host

1. **`holds.local.rebuild`**
   - Run once with a 4 s hold and once with a 15 s hold. While the hold is live, leave the creature's zone so the creature unloads, and come back before the deadline.
   - The rebuilt creature's first write comes within 0.5 s plus one frame of it being ready.
   - `OwnerRestore` runs once on the rebuilt creature, with the original `HoldId`, `Start`, `Deadline`, `Payload` and `OwnerData`.
   - There is one debit, one `Committed` and no refund. The hold ID never changes.
   - The last write is within one fixed step of the original deadline, by the host's world clock.
   - After the deadline, `outcome` runs once more with `Ended` and `Reason == "Deadline reached"`. Its `Deadline` equals the one in `Committed`.

2. **`holds.local.expiry`**
   - Before the hold, serialize the creature's `ZDO` into a new `ZPackage` and record its size.
   - The last write is within one fixed step of the deadline.
   - One frame after the deadline, the creature has no note, `scope.Read(key, list)` returns 0, and the serialized size equals the size recorded before the hold.

3. **`holds.local.save-load`**
   - Save while a hold is live, log out to the menu and load the same world.
   - The loaded creature has no note and `scope.Read(key, list)` returns 0.
   - The requester's `outcome` reports `Ended` once. No refund runs.

4. **`holds.local.sleep`**
   - Start a 30 s hold near a bed at night, then sleep so the world time skips past the deadline.
   - No write happens after the first frame whose world time is at or past the deadline.
   - `outcome` reports `Ended` with `Reason == "Deadline reached"`. `scope.Read(key, list)` then returns 0.
   - There is no later `OwnerRestore` or write for that hold ID.

## One client on a dedicated server

5. **`server.holds.rebuild-alive`**
   - The client holds a creature it owns. Run once with a 4 s hold and once with a 15 s hold. While the hold is live, the client leaves the creature's zone and comes back before the deadline, still owning it.
   - The operation is the original one: the hold ID is unchanged, and there is no second `Committed` and no `Aborted`.
   - Writes resume on the rebuilt creature. The first comes within one resend interval plus 1 s plus one round trip plus one fixed step of the creature being ready (the guide's sizing for one rebuild), and writes continue each fixed step until the deadline. An earlier wording allowed 0.5 s plus one round trip: one resend interval and nothing for the owner's update and fixed step, so a renewal that lands just before the rebuilt creature exists could make the first write miss it.
   - `OwnerRestore` runs once, and the rebuilt contact point is within 0.1 m of the recorded one.
   - The last write is within one fixed step plus 1 ms of the deadline, by the client's world clock.
   - There is one debit and no refund.

6. **`server.holds.from-server`**
   - A test-only server plugin calls `scope.Request` on the dedicated server for a creature the client owns.
   - `ServerAdmit` sees `request.From.Peer` equal to the server's `Peers.Local` and `ReportedPlayerId` 0.
   - `tryPay` runs once on the server and returns true. The server's `outcome` reports `Committed`. No refund runs.
   - The client writes to the creature until the deadline. The server's `outcome` then reports `Ended` with `Reason == "Deadline reached"`.
   - With four of the server's requests live on four creatures, a fifth returns `Aborted` with `Reason == "Invalid request, occupied body or capacity reached"`, before any payment.

7. **`server.holds.relog-payer`**
   - The client requests a hold and leaves the server in the frame its `tryPay` returns true, then rejoins.
   - Within 0.25 s plus one round trip plus 17.8 s of `Peers.Ready` listing the server again, the payer receives exactly one decision for the original hold ID. The decision answers a query the payer repeats every 0.25 s, and that answer is not kept, so it can wait out the join's world sync. The bound assumes at most 1 MB of world sync to the rejoining client: the kit's model of the game puts the wait at up to 1.7 s for 1 MB with 20 ms of acknowledgement jitter, and up to 17.8 s with perfectly regular acknowledgements. The decision is one of:
     - `Committed`, followed by `Ended`, with one debit and no refund;
     - `Aborted`, with one debit and one refund.
   - `tryPay` never runs a second time.

8. **`server.holds.owner-relog`**
   - The client holds a creature it owns with a 15 s hold, then leaves the server and rejoins within 5 s.
   - No write happens on the client after the frame in which it left.
   - After the rejoin, while the deadline has not passed and the client owns the creature and it is ready, the first write comes within 0.5 s plus one round trip plus 17.8 s. The grant and renewals are not kept, so they can wait out the join's world sync; the bound assumes at most 1 MB of world sync to the rejoining client (the kit's model: up to 1.7 s with 20 ms of acknowledgement jitter, up to 17.8 s with perfectly regular acknowledgements). If the deadline comes first, the hold ends with `Reason == "Deadline reached"` and no write.
   - There is one debit and no refund. The payer's `outcome` reports `Ended` once.

9. **`server.holds.slow-payer`**
   - Add at least 0.3 s of round-trip delay to the client's link.
   - The server sends a second payment confirmation before the first answer arrives. The payer answers both.
   - `tryPay` runs exactly once.
   - The `Deadline` in `Committed`, in the observation and in `Ended` is the same value.

10. **`server.holds.restart`**
    - While a hold is live, stop the dedicated server through its normal stop, start it again and let the client rejoin.
    - No write happens on the client more than 2 s (`ConfirmSeconds`) after the server stops.
    - After the rejoin, the ticket ends exactly once: `Ended` if the client had already received `Committed`, otherwise `Aborted` with exactly one refund.
    - The reloaded creature has no note on the server or on the client, and `scope.Read(key, list)` returns 0.
    - A new hold on the same creature reports `Committed`.

11. **`server.holds.note-wire`**
    - A test-only server plugin serializes the held creature's `ZDO` into a new `ZPackage` and reads `Size()`: before the hold, every second while it is live, and one second after it ends. Keep the creature's other fields unchanged, with no damage and no taming progress.
    - While the hold is live, the size is 80 or 81 bytes more than before the hold.
    - One second after the end, the size equals the size before the hold.

12. **`server.holds.revoke-no-pullback`**
    - The client holds a creature that stands still. A test-only server plugin changes that creature's owner on the server's copy, for example to the server's own peer ID, while the client still sees itself as owner.
    - The client stops writing once it receives the revocation.
    - The server's copy keeps the new owner after the client acknowledges the revocation, and still keeps it after the hold's deadline has passed on the client.
    - Repeat with the change made just after the client rebuilds the creature, while the full terms are on their way to it. The server's copy keeps the new owner.

13. **`server.holds.world-load-sweep`**
    - Run on a dedicated server and on a listen host. Save while a hold is live, then restart the server or reload the world on the host.
    - After the load, no loaded `ZDO` has the note.
    - Neither log has a `Volund: body-holds disabled after a fault` line, and `body-holds` stays usable.

## Two clients

These need a second account and cannot run today. Synchronize the machines' clocks before each run, so that log times can be compared.

14. **`pair.holds.handoff-inside`**
    - A 4 s hold on a creature that client A owns. Within the hold, the creature's ownership moves to client B through the game's own sweep.
    - A's last write comes before B's first write.
    - B's first write comes within one revocation round trip plus 0.5 s of the server seeing B as owner. If A stays silent, it comes within 2.5 s.
    - `OwnerRestore` runs once on B. The deadline is unchanged, the last write is within one fixed step of it, and the payer has one debit and no refund.

15. **`pair.holds.release-then-new`**
    - A's hold on a creature is released. Another player requests a hold on the same creature in the same frame.
    - The new hold's first write comes only after the former owner acknowledges the revocation, or after its last confirmation runs out.
    - The first hold's note is gone from the owner's copy when the new hold starts.

16. **`pair.holds.observer`**
    - Client A owns a held creature. Client B has it loaded.
    - B's `scope.Read(key, list)` returns one `HoldObservation` whose `HoldId`, `PayerPlayerId`, `Start`, `Deadline` and `Revision` match the hold's terms.
    - After the hold ends, B's observation is gone after the next object update.
    - A test-only plugin on B writes a note to the creature while B does not own it. That note never reaches A or the server.

17. **`pair.holds.forged`**
    - A test-only plugin on B sends, for A's hold: a release, a revocation acknowledgement, a relayed clear and a relayed revocation.
    - None of them has any effect. A's hold keeps running to its deadline, with one debit and no early `Ended`.

18. **`pair.holds.moving-handoff`**
    - Hand a held creature that is moving to client B, as in `pair.holds.handoff-inside`.
    - Record whether the handoff sticks, or whether A's newer position data pulls ownership back.
    - No fixed step has writes from both A and B for that creature.
    - Repeat with more than 25 paid holds handed to one owner, some of whose transfers snap back. No hold ends with `Owner renewal capacity reached` because of a transfer that snapped back. A hold outside the first 25 on one owner, ordered by deadline, ends once with that reason only after 2.5 uninterrupted seconds outside them, and with no refund.

## Hold settings on a single player or listen host

19. **`holds.local.pause-locomotion`**
    - Pick a creature actively following a reachable target on level ground. Run with `PauseLocomotion` enabled and return zero velocity from `Step`. Keep the target in place and reachable.
    - Sample the creature's position every fixed step. It stands still from successful prepare through payment and for the entire hold.
    - Repeat for payment refusal and setup timeout after prepare, deadline expiry, explicit release, scope disposal, service stop, and disconnect or world exit. In each run the creature resumes native locomotion after the hold or reservation ends. If the creature unloads or the world closes, check after it next loads. If an active hold is restored on that load or after a handoff, check that the restored hold keeps the creature still and that it resumes on the current owner after that hold ends.

20. **`holds.local.loose-spin`**
    - Give a dropped item a nonzero angular velocity. Use `Peers.KeyOf(itemDrop)` and run with both `PauseLocomotion` and `SuppressSpinWhileDriven` enabled. Return a nonzero velocity into clear space from `Step`.
    - The hold reports `Committed` once. Check that the item moves in the commanded direction and its rigidbody has zero angular velocity after every applied command while driven.

21. **`holds.local.unload-ending`**
    - On a listen host, register the test scope on the host and subscribe to `scope.OperationEnded` there. Start a 30 s hold on a creature and wait for `Committed`.
    - Test action for this scenario only: while the hold is live, destroy the Volund plugin object without quitting the game, so that `VolundPlugin.OnDestroy` stops body holds. This shuts down every Volund service for every mod in the process; it is not a way to stop a service, and no mod may do it.
    - Exactly one `HoldEnding` arrives for that hold ID, on a frame after the unload and not inside a Volund callback. `PaymentConfirmed` and `DriveGrantSent` are both true.
    - Repeat with the plugin object destroyed from inside the hold's `Step` on the host. The ending still arrives once, on a later frame, not inside that `Step`.

## A service outage on a single player or listen host

22. **`holds.local.outage-restart`**
    - Run in a game started with `--volund-test-outages`. Register a scope for `volund.test/hold-outage` with `ConfirmSeconds` 3 and spawn a creature the host owns.
    - `TestOutages.Inject(source, "body-holds", reason)`, then `TestOutages.Deliver()`. During the outage `Api.IsUsable("body-holds")` is false, `BodyHolds.Register` throws `ServiceUnavailableException`, and a request on the scope from before answers `Aborted` at once, with no debit. Let a frame pass so a Volund update runs.
    - Dispose the handle. `body-holds` is usable at once, `BodyHolds.LongestConfirmSeconds` is still at least 3, and `BodyHolds.Register` with the same source succeeds at once. A request on the scope from before still answers `Aborted`.
    - A 2 s hold on the scope registered after the outage reports `Committed`, then `Ended` with `Reason == "Deadline reached"`, with one debit and no refund. That scope drives the creature; the scope from before never prepares, restores or drives.
    - Inject and dispose again in the same frame, before any Volund update. `BodyHolds.Register` then throws `ServiceUnavailableException`, never `NullReferenceException`. Two frames later it succeeds.
    - The log has no Volund exception and no `body-holds disabled after a fault` line.

## Disposing and registering again on one client on a dedicated server

23. **`server.holds.re-register`**
    - In the first session, the client holds a creature it owns with a 4 s hold and waits for `Committed`. It disposes its scope for `volund.test/hold` while the hold runs.
    - Right after the dispose, `BodyHolds.IsClosing(source)` is true, and `BodyHolds.Register` with the same source throws `ArgumentException` whose message contains "A body hold scope for volund.test/hold was disposed and is still closing; register again once BodyHolds.IsClosing(source) is false."
    - `IsClosing` turns false within 6 s of the dispose: the ticket's bound is the 4 s it had left at commit plus `ConfirmSeconds`, and with the server connected the release is ordinarily answered within a round trip. Log the measured time.
    - `BodyHolds.Register` with the same source then succeeds. The ticket reported `Committed`, then `Ended`, with one debit and no refund.

24. **`holds.local.bodies-outage-faulted`**
    - On a single player or host started with `--volund-test-outages`, claim a creature with `CreatureBodies.Claim`, activate the lease and let it drive two fixed steps.
    - Inject a test outage on the bodies service and deliver it. Within three fixed steps the lease ends, and its `ended` callback receives `MotionEnd.Faulted`, not `OwnershipLost`.

## Hold slots across a relog on one client on a dedicated server

25. **`server.holds.relog-slots`**
    - The server reads the client's player ID from its character. The client holds four creatures it owns with 60 s holds, all `Committed`. The four tickets' next queries are then held back (the internal `HoldTicket.Next`, set by the scenario), so no query moves an operation onto the new connection. The client leaves and rejoins.
    - After the rejoin the server identifies the client under a new peer ID. Any identity sample for which `Peers.TryIdentify` returns false fails the row. If no sample read player ID 0 before the character arrived, the row logs that it did not observe that window.
    - Once the server again reads the same player ID, the row waits for the fifth creature to be owned by this client on both machines, free on the server and with all four operations running there. The fifth request returns `Aborted` with `Reason == "Invalid request, occupied body or capacity reached"`, and its `tryPay` never runs.
    - That reason also covers invalid terms, an occupied target and the service and scope caps. The server's admission state is sampled just before the request and again at the refusal, read by the scenario's query handler from the server's own scope. Both samples must show all of the following:
      - the target holds no reservation;
      - the service holds fewer than 512 targets, and the scope fewer than `MaxLiveHolds` operations;
      - the four operations are running;
      - the payer's four slots are counted by the player-ID key alone: four by key, none by connection, no receipts.

      Only the player-ID match can refuse the request. No other client asks for holds in this run, so nothing reserves the target between the two samples.
    - Every probe and wait after the commits is bounded by the earliest of the four deadlines less 3 s and rechecked after each yield. When that limit is reached first, the row fails with "setup used the hold time".

26. **`server.holds.payer-death`**
    - The client holds four creatures it owns with 60 s holds, all `Committed`, and the server reads its character on its connection. Its own player is then killed, with an empty inventory, and the respawn screen is held.
    - The original character must be seen dead before it is removed. While it still exists, the server reads the old player ID with that character on the same connection. Any identity sample for which `Peers.TryIdentify` returns false fails the row.
    - Once the dead character is gone, the server must read player ID 0 with no character on the same connection. The row waits for the fifth creature to be owned by this client on both machines, free on the server and with all four operations running. A request for it returns `Aborted` for capacity, its `tryPay` never runs, and the ID still reads 0 on the same connection afterwards. Admission samples before the request and at the refusal show the four running, the target free, the service and scope below their caps, and the four slots counted by the connection alone: four by connection, none by key.
    - After the respawn the server reads the same player ID with the new character on the same connection. A request for the sixth creature, checked the same way, is again `Aborted`; now the four slots count by both key and connection.
    - Control: the payer releases one of the four. Its ticket must end `Ended` with `Reason == "Released"` before that hold's deadline, which rules out a deadline ending. The row then waits for its receipt to settle and the other three to still be running on the server, with the slot count down to three. The same request for the sixth creature is `Committed` and paid once, and the three are still running on the server afterwards.
    - The other three end at their deadlines: one debit, no refund, `Committed` then `Ended` with `Reason == "Deadline reached"`. The released one was paid once and not refunded.
    - Probes and waits are bounded and reported as in `server.holds.relog-slots`; for the control the bound is the earliest of the remaining three deadlines.
    - The ragdoll, any tombstone and the death pin are removed and skills restored.

## A paused game in single player

27. **`holds.local.pause`**
    - Request a 6 s hold on a creature. Once it is `Committed` and has written for a second, pause the game with `Game.Pause()` and wait until `Game.IsPaused()` is true and `Time.timeScale` is 0. The game pauses only while no other player is connected.
    - Keep it paused for 14 s of real time, longer than the hold's time left plus twice `ConfirmSeconds`. In that time there is no `Ended` and no write, and `ZNet.instance.GetTimeSeconds()` does not change.
    - Unpause. The hold writes again, and its last write is within one fixed step of the deadline.
    - `outcome` runs once more with `Ended` and `Reason == "Deadline reached"`, with the deadline from `Committed`. There is one debit and no refund.
    - Volund logs no warning and no error. The game is unpaused on every way out.

## Summary

| Scenario | Side | In the smallest set before release |
| --- | --- | --- |
| `holds.local.rebuild` | single player or host | yes |
| `holds.local.expiry` | single player or host | yes |
| `holds.local.save-load` | single player or host | yes |
| `holds.local.sleep` | single player or host | no |
| `holds.local.pause` | single player | yes |
| `server.holds.rebuild-alive` | one client on a dedicated server | yes |
| `server.holds.from-server` | one client on a dedicated server | yes |
| `server.holds.relog-payer` | one client on a dedicated server | no |
| `server.holds.relog-slots` | one client on a dedicated server | no |
| `server.holds.payer-death` | one client on a dedicated server | no |
| `server.holds.owner-relog` | one client on a dedicated server | yes |
| `server.holds.slow-payer` | one client on a dedicated server | no |
| `server.holds.restart` | one client on a dedicated server | yes |
| `server.holds.note-wire` | one client on a dedicated server | yes |
| `server.holds.revoke-no-pullback` | one client on a dedicated server | no |
| `server.holds.world-load-sweep` | one client on a dedicated server, and a listen host | yes |
| `pair.holds.handoff-inside` | two clients | no |
| `pair.holds.release-then-new` | two clients | no |
| `pair.holds.observer` | two clients | no |
| `pair.holds.forged` | two clients | no |
| `pair.holds.moving-handoff` | two clients | no |
| `holds.local.pause-locomotion` | single player or host | yes |
| `holds.local.loose-spin` | single player or host | yes |
| `holds.local.unload-ending` | single player or host | no |
| `holds.local.bodies-outage-faulted` | single player or host | no |
| `holds.local.outage-restart` | single player or host, test outages on | no |
| `server.holds.re-register` | one client on a dedicated server | no |
