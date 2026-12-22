# Server records: in-game gates

These scenarios prove what the off-game kit cannot: the game adapter (`src/Volund/Game/RecordService.cs` and `RecordReplication.cs`), the real save, load and backup, the real transport and real identities. Run them on the release candidate. Valheim 1.0.32, Unity 6000.0.85, both builds.

Rules for every run:
- Use a throwaway world made for the run. A restore action refuses any other world.
- A test-only server plugin may read private game state and call `ShutdownWithoutSave`. It never ships.
- "Vehicle" means an object with prefab hash `"volund_record_vehicle".GetStableHashCode()`. "Storage" means (16320, 0, 16320). "Private ID" means an ID the store indexed (`privateIds`).
- After each run, collect `BepInEx/LogOutput.log` from every machine and assert that it contains no Volund exception and no `"Missing prefab"` line for the vehicle hash unless the scenario says so.

The last section maps each part of the game adapter that only a game can exercise to the scenario that fails if that part is removed or broken.

## Single player or a listen host

1. **`records.local`**
   - Before the first write, `Api.GetStatus("server-records").IsUsable` is true.
   - `TryApply(RecordSubject.Character(localPlayerId), g, _ => new byte[] { 7 })` returns `Applied`. `TryRead` returns bytes `{ 7 }` at revision 1.
   - `RequestOwn` answers on a later frame than the call, with bytes `{ 7 }`, revision 1 and `WorldUid == ZNet.instance.GetWorldUID()`.
   - After `ZNet.instance.Save(true)`, logout to the menu and a reload of the same world, `TryRead` returns `{ 7 }` at revision 1.
   - In sector (255,255) the number of vehicles equals rows plus latches plus the store's one keeper. The run adds exactly one vehicle, the one for its own scope. Each is persistent, positioned exactly at Storage and owned by `ZDOMan.GetSessionID()` after the reload.
   - On a Steam host, the saved binding equals the host's Steam ID without the `Steam_` prefix: a second grant through the subject overload returns `Applied`, and a `Rebind` to `"Steam_" + id` followed by a grant returns `Refused`.

2. **`records.local.no-save`**
   - Grant revision 2 after the last save, place an ordinary piece, and quit to the menu without saving.
   - After a reload, `TryRead` returns revision 1, and the piece is absent.

3. **`records.local.host-connection`**
   - The host player sends a 16-byte event ID on a channel. The server handler calls `TryApply(message.Connection, id, ...)`. It returns `Applied` and the host character's record has revision 1.
   - `TryApply(default(PeerConnection), ...)` returns `Refused` and its callback does not run.
   - `TryApply(RecordSubject.Character(localPlayerId), sameId, ...)` returns `AlreadyApplied`.

4. **`latch.local`**
   - `TryLatch("k", id)` returns `Latched`. A second call with another holder returns `AlreadyLatched` with holder `id`.
   - After a save and reload, `TryLatch("k", other)` returns `AlreadyLatched` with holder `id`.

## One client on the vanilla dedicated server

5. **`server.records.exclusion`**
   - Setup: one record, one latch, and an ordinary control object in a zone next to the client's start.
   - The client reports its reference position at Storage, then at (1000000, 0, 1000000), then at Storage again, waiting 6 s at each. The position must come from the client's real report, not from an override on the server.
   - After each wait: the client's `ZDOMan` holds 0 vehicles and 0 objects with a `volund.records.scope` field. On the server, that peer's `m_zdos`, `m_forceSend` and `m_invalidSector` hold no private ID. The control object replicates.
   - Run once with exactly one record and no latch (`Live` with one private ID).
   - A test-only server plugin adds a connection from an ordinary object near the client to a private ID. The client receives the ordinary object, and its connection target is `ZDOID.None`.
   - With the supported mod set installed, check that Volund's `CreateSyncList` postfix runs after every other postfix that adds candidates.
   - Repeat everything after a server restart.

6. **`server.records.request`**
   - The test plugin hands the client every private ID. The client sends `RequestZDO` for each to the server.
   - Within 6 s the client receives no `ZDOData` entry for any of them.

7. **`server.records.tamper`**
   - The client sends `DestroyZDO` for record A, a higher-revision `ZDOData` with another position, owner and payload for record B, and an invalid-sector list naming record C.
   - At once: `TryRead` for A, B and C returns the original bytes and revisions.
   - After a save: A, B and C each exist exactly once, in the sector list for Storage, at Storage, owned by the server, with only the four record fields and the payload from memory. None is in sector 0's list.
   - After a restart: `TryRead` returns the same bytes and revisions.
   - Before the save, record D, which nobody touched, keeps its `DataRevision`. After the save it still has it, and its chunk is not in the dirty list unless another object in that chunk changed.

8. **`server.records.forged-vehicle`**
   - The client creates, through `ZDOData`, a vehicle at Storage with the record fields, its own player ID, its own account and a chosen payload at revision 500. It then sends an invalid-sector list naming that object, so the server lists it in sector 0.
   - The server saves and restarts.
   - `Api.GetStatus("server-records").IsUsable` is true. `TryRead` for that character does not return the forged bytes. The log has no `"set aside"` line, because the save removed the forgery.
   - Repeat with a forged latch for a key the server later latches: `TryLatch` returns `Latched` for the server's holder.
   - Repeat with a forged copy of an existing subject, a forged copy with undecodable bytes, a vehicle at (100, 0, 100), and an ordinary prefab positioned at Storage. After the save and restart, each forgery is gone and the real record has its original bytes and revision.
   - Check that the sector-0 chunk file and the portal chunk hold no entry for any removed object after the save.
   - Start from a save made with Volund's records disabled that holds a vehicle with valid record fields at (16300, 0, 16300), inside the zone but not at Storage. It is not read after the load, the log names it `misplaced or not persistent`, and the next save removes it. (A vehicle that is not persistent cannot be built this way: the game never saves an object that is not persistent, `ZDOMan.AddObjectsPerChunk`, `ZDOMan.cs:1624`. That case is proven off-game only.)
   - Start from a save made with Volund's records disabled that holds, for one scope: an older copy (revision 2) of a record whose current revision is 3, two identical copies of a second record, two differing copies of a third record at the same revision, and an undecodable vehicle. Records in other scopes load.
     - The first record reads revision 3, the second reads its saved bytes, the third has no record.
     - The log has one `copies of` line per subject: `kept revision 3`, `kept one of 2 identical copies at revision N`, and `2 differing copies share revision N, so none is used`.
     - The log has one `"set aside 5 saved objects"` line, then five `set-aside object` lines whose base64 decodes to each object's saved bytes.
     - Repeat with the objects saved in the reverse order. The same records load, the same `copies of` lines appear, and the set-aside lines carry the same payloads, possibly in a different order and numbering within a subject.
     - After the next save the five set-aside objects are gone, and a restart logs none of these lines.

9. **`server.records.restart`**
   - Grant, save, stop the server through the scripts, start it, and let the client rejoin.
   - `RequestOwn` returns the saved bytes and revision. `WorldUid` matches the world. `Session` equals the server's new session ID.

10. **`server.records.crash`**
    - After a save, grant again and place an ordinary piece. End the server with the test-only `ShutdownWithoutSave`.
    - After a restart, the previous revision is current and the piece is absent.

11. **`server.records.backup`**
    - Use C0's restore action on the throwaway world.
    - After the restore and a restart, the older value returns and a record created after the backup is absent.

12. **`server.records.own-read`**
    - `RequestOwn` returns the character's bytes.
    - `RequestWorld` returns bytes for a scope registered with `WorldRecordPublic = true`, and null for a scope without it.
    - Rebind the server's record to a different account ID, then repeat six own reads from the original connection within ten seconds. Each returns null, and the server logs exactly one `"refused character access"` warning.

13. **`server.records.forged-subject`**
    - On Steam, the client writes another player ID on its own character, where the server reads it. That ID already has a record bound to another account.
    - `RequestOwn` returns null. `TryApply(connection, ...)` returns `Refused` and its callback does not run. The bound record keeps its revision and bytes.

14. **`server.latch.once`**
    - The server registers the scope with `ClientLatchKeys = { "k", "k2", "k3", "k5", "k6", "k6r", "k7", <64 ASCII "a"> }` and `ClientLatchPrefixes = { "race.", "hold." }`, a second scope with `ClientLatchPrefixes = { "hold." }`, and a third scope with `ClientLatchKeys = { "cap1", "cap2" }`.
    - `RequestLatch("k", 0)` returns `Latched`, then `AlreadyLatched` with the client's own player ID.
    - `RequestLatch("k2", 2)` returns `Claimed` with `RemainingSeconds` of 2 s at most, measured when the answer was made. `CommitLatch("k2")` returns `Latched`.
    - `RequestLatch("k3", 0.5f)` returns `Claimed`. `CommitLatch("k3")` sent 1 s later returns `Refused`.
    - `RequestLatch("race.1", 0)` returns `Latched`. `"Race.1"`, `"other"` and a 65-byte key return `Refused`. The listed 64-byte key works.
    - `RequestLatch("k5", 1e30f)` returns `Claimed` with `RemainingSeconds` of at most 60. The server's `TryLatch("k5", 1)` returns `Busy` at 59 s and `Latched` at 61 s.
    - The server's reservation. A client claims `k6` for 5 s, the server's `TryLatch("k6", 1)` returns `Busy`, and the client releases. 10 s later the same client's `RequestLatch("k6", 30)` returns `Busy` with holder 0, and the server's `TryLatch("k6", 1)` returns `Latched`. A release shortens the reservation to the release plus 60 s: on `k6r` a client claims for 5 s, the server's `TryLatch` returns `Busy`, and the client releases at once; 60.5 s after the release answer, and less than 64.5 s after the claim was sent (so before the claim's own end plus 60 s), a client's `RequestLatch("k6r", 30)` returns `Claimed`. Were the reservation not shortened, that request would get `Busy` with holder 0. On `k7` (listed like `k6`): a client claims for 5 s, the server's `TryLatch` returns `Busy`, the server never asks again, and 66 s after the claim the same client's `RequestLatch("k7", 30)` returns `Claimed` and its `CommitLatch` returns `Latched`.
    - Sixteen concurrent claims on `hold.` keys, eight in each scope, return `Claimed`. The seventeenth returns `Refused`. After the client disconnects and rejoins, sixteen claims succeed again.
    - The server fills the third scope with 4095 latches. The client's `RequestLatch("cap1", 0)` then returns `Latched`, and `RequestLatch("cap2", 0)` returns `Refused`.
    - After a restart, `TryLatch("k", 9)` and `TryLatch("k2", 9)` return `AlreadyLatched` with the original holders.

15. **`server.worldkeys.protect`**
    - The server protects `volundtest.`.
    - The client's `SetGlobalKey("VolundTest.a 1")` is absent on the server and in the client's key list after 2 s.
    - The client's `SetGlobalKey("plain.a")` is present on both.
    - The server's own `SetGlobalKey("volundtest.b")` is present on both, including when it runs inside a routed call handler the client triggered.
    - The client's `RemoveGlobalKey("volundtest.b")` leaves it present. The server's removal removes it.
    - The game's own modifier. As a control, before any protection, the client sets `35`, the server sees `TeleportAll` on, and the server removes the key. Then the server protects `teleportall`. The client's `35`, ` teleportall` and `noportals,eventrate` leave `TeleportAll` off on the server, and none of the three is in the server's list of keys. The server sets `teleportall` itself, and the client's removes of `teleportall` and `35` leave it on. The row removes all four keys on every way out.
    - Repeat the server-side changes on a listen host with the host player making them.

16. **`server.records.oracle`**
    - The client sends three routed calls targeted at itself: one with `m_targetZDO` set to a private ID, one to an ordinary object's ID, one to an unused ID. It sends three `DestroyZDO` lists the same way, naming 1000 candidate IDs that include every private ID.
    - Every call comes back, with parameters byte for byte as sent.
    - A server-originated `DestroyZDO` notice that would name a private ID reaches no client with that ID. Destroy a record object through the test plugin to produce one.

17. **`server.records.save-cost`**
    - Fill one scope to 4096 records of 16 KB with 1024 grants each, and 4096 latches, in a world of a representative object count (at least one million objects).
    - Measure the main-thread time of Volund's save-start handler and the size of the record chunk file for: the first save, a save with nothing changed, a save after one grant, and a save after one tamper from scenario 7.
    - Assert that the unchanged save writes no vehicle, that the one-grant save writes exactly one, and that the tampered vehicle is repaired.
    - Off-game on .NET 10 the comparison takes 22 ms for the unchanged save and 82 ms when every record changed, and the sweep about 27 ns per live object. Record the in-game numbers against the owner's budget.

18. **`server.records.fail-closed`**
    - Current coverage: the scenario runs on a dedicated server and exercises the sync, destroy and route faults of the second bullet. It then fails on purpose. The startup flag, the data and link faults, and the listen-host bullets below cannot yet be run.
    - Start with a test flag that makes one filter hook fail to install. `Api.GetStatus("server-records")` is disabled. `ServerRecords.Register` throws `ServiceUnavailableException`. The vehicle prefab is not registered. After a save of an untouched fixture world, the vehicle count and payloads are unchanged and no new vehicle exists.
    - Separately, make each installed filter throw once (the sync postfix, the destroy prefix, the route prefix, the data prefix and the link postfix). Each time: the affected send, notice, call, data or link omits every private ID; the next peer send runs; other services stay available; the fault is logged once; status is disabled; the next save still repairs a tampered record.
    - On a listen host after such a fault, return to the menu and load another world that holds records. A client near Storage receives no vehicle, and the prefab is registered.
    - **The faulted state, then a healthy restart.** On a listen host, fault a filter, return to the menu and load a second world that holds record A (revision 3) and record B. A client destroys B's object by ID, and creates through `ZDOData` a forged object at Storage with the record fields for a character C that has no record, revision 5, and a forged copy of A at revision 9. Save (`ZNet.instance.Save(true)`), quit, and start the same world in a healthy process.
      - During the faulted session: `TryRead` is unavailable, no client ever holds a genuine vehicle, and A's genuine object keeps its payload after the client's `ZDOData` for it.
      - After the healthy restart, as the guide documents: B has no record; C reads the forged bytes at revision 5; A reads the forged copy at revision 9, with one `copies of` line saying `kept revision 9`.
      - From the restart on: a new forged object created by the client is gone after the next save and is not read after another restart.
    - **A host switching worlds.** Without any fault, load world one, return to the menu and load world two. A grant in world two followed by a save is present after a reload of world two, and world one's records are unchanged after a reload of world one. The save handler repairs only the world that is loaded.

19. **`server.records.log-flood`**
    - Prepare a save made with Volund's records disabled that holds 20,000 objects at Storage with the vehicle prefab and no fields, 20 vehicles with 60,000-byte undecodable payloads, and three pairs of latch objects, each pair for its own key with two different holders.
    - Load it with Volund. Every line Volund writes for this load is printable ASCII, there are at most 1,000 such lines, and their total length is at most 1,048,576 characters.
    - The first line reads `set aside 20026 saved objects` (20,000 + 20 + 3 × 2). The last line reads `the log limit of 1048576 bytes and 1000 lines per world load was reached` with the number of lines left out. No line here is cut by the byte limit: the empty objects are listed first and use up the line limit with short lines.
    - Separately, load a save that holds only the 20 vehicles with 60,000-byte undecodable payloads. The first line reads `set aside 20 saved objects`. The payloads exceed the byte limit after a few whole lines: those lines carry each payload in full, the next ends `Cut at the per-load limit.` and carries a prefix of its payload, and the last line reads the log limit line with the number of lines left out. The total stays within 1,048,576 characters.
    - Records in other scopes load. After the next save all the set-aside objects are gone, and the following load writes none of these lines.

20. **`server.records.world-version`**
    - Load a world whose chunk header carries an earlier world version.
    - The log has no `"unknown prefabs"` warning for vehicles. The records load with their saved revisions.
    - Not provable with the game build alone: 1.0.32 always writes the current version into a chunk header (`ZDOMan.SaveChunk`, server `ZDOMan.cs:287`), and no save is edited by hand. It runs only with a save written by an earlier game version.

## Two accounts and crossplay

21. **`pair.records.isolation`**
    - A and B each receive grants.
    - A's `RequestOwn` returns only A's record. B's `OwnChanged` never fires for A's grants. Neither client ever holds a vehicle.

22. **`pair.records.binding`**
    - On Steam, B reports A's player ID after A's first grant.
    - B's `RequestOwn` returns null. `TryApply(connection B, ...)` returns `Refused`. B's `RequestLatch` on a listed key returns `Refused`. A's record is unchanged.

23. **`pair.latch.race`**
    - A and B send `RequestLatch("k", 0)` in the same frame.
    - Exactly one gets `Latched`. The other gets `AlreadyLatched` with the winner's player ID. Both see the same winner after a restart.

24. **`pair.records.oracle`**
    - A sends routed calls naming a private ID and an ordinary ID to B.
    - B receives both with the parameters A sent. Nothing B receives differs between the two.

25. **Crossplay binding**
    - In a PlayFab session, a second account sends A's reported account ID and player ID.
    - It reads A's record and its grants are accepted. Record the backend and the result as the documented weakness.

## Offline grants and record removal

26. **`server.records.offline-grant`**
    - Connect A, write bytes `{ 7 }` at revision 1 and verify A can read them. Disconnect A and wait until the server has dropped the connection.
    - A subject grant with a new ID returns `Applied`, writes `{ 8 }` at revision 2 and leaves the account binding unchanged. The old connection handle and a first grant for a different, unbound offline character both return `Refused`.
    - Reconnect the same account and character. `RequestOwn` returns `Exists == true`, bytes `{ 8 }` and revision 2.

27. **`server.records.remove`**
    - On dedicated and on a listen host, save a bound character record at revision 2 and a committed latch. While the character is connected, call `Remove(subject)` twice. Expect true, then false. The bound client's `OwnChanged` receives exactly one removal with the same subject and world/session, `Exists == false`, revision 0 and empty bytes. Its next `RequestOwn` returns null.
    - On the server, `TryRead` returns false immediately. Save and restart the world. The character's backing object is absent from the storage sector and `TryRead` still returns false. The latch's holder is unchanged. Restore the save made before removal and verify revision 2 returns.
    - In a separate run, remove the revision 2 record and reapply one of its old grant IDs before the next update. The client gets the removal once and then gets the new revision 1 with `Exists == true` and the new bytes.

## A removal that empties storage

The game saves the world by chunk and writes no chunk left without objects, even one that changed; the next load reads that chunk's last file again. Every record object lives in one storage sector, a chunk nothing else uses, so the store keeps one keeper object there. These two rows run early in the first session, on a fresh throwaway world, with a restart each.

28. **`server.records.remove-last`**
    - Write the world record of a new scope, save and restart. Read it back at revision 1. Remove it: `Remove` returns true, and a read on the ready scope finds nothing. In one server call, save, then count every persistent object in the largest chunk that can hold the storage sector (64 by 64 sectors), so the count includes anything a save-start handler added: exactly one properly placed keeper, and the other objects noted. Restart.
    - The scope is ready and the read finds nothing, in the same answer, and exactly one keeper is in storage. A record that came back fails the row.
    - When other persistent objects shared that chunk at the save, it never emptied and the row cannot show this case: if nothing failed, it ends skipped with the count.

29. **`server.records.update-loaded`**
    - Write the world record of a new scope, save and restart. Read it at revision 1, change it, save and restart. It reads at revision 2 with the changed bytes.

## A grant to the connection, nothing forged

30. **`server.records.connection-grant`**
    - The server's `Peers.TryIdentify` gives the client's own `Player.m_localPlayer.GetPlayerID()`, read from its character.
    - `TryApply(connection, ...)` with the client's live connection returns `Applied` and runs its callback. The server reads revision 1 under that player ID, and `RequestOwn` on the client returns the same bytes.

## A session without the scope

31. **`records.local.unregistered`** (single player or a listen host)
    - In a new scope, write the world record once and the character's record twice, and take a latch. Save and reload the world.
    - In that session nobody registers the scope. Server records is usable, no scope of that name is open, and the scope's three objects are in Storage, owned by `ZDOMan.GetSessionID()`, which only the loaded records set. A second scope writes a record, so the next save writes the storage chunk again. Save and reload.
    - The second scope's record is there. Register the first scope: both payloads, revisions 1 and 2 and the latch's holder are as written, and each of the three grants answers `AlreadyApplied` without running its callback.

## What each scenario catches

| What a broken or missing part removes or adds | Scenario |
| --- | --- |
| the sync filter | 5 |
| the drop of a server-originated routed call targeting a private ID | 16 |
| the drop of a server-originated `RequestZDO` for a private ID | 6, 16 |
| zeroing private IDs in a server-originated destroy list | 16 |
| the link filter | 5 |
| the data and invalidation guard | 7 |
| local destruction of a queued private destroy notice | 7, 16 |
| the wire-ID set | 16 |
| the sync postfix running last | 5, with the supported mod set |
| the data hook | 7 |
| the filter with exactly one record | 5 |
| the throw on a hook that fails to install | 18 |
| the prefab guard | 18 |
| the world-load guard | 18 |
| the save sweep | 8 |
| the sector-0 repair | 7 |
| the `Steam_` strip | 1, on a Steam host |
| the incoming flag | 15 |
| the local route marked as not incoming | 15 |
| forwarding a peer's routed call unchanged | 16, 24 |
| the vehicle stamp: data and owner revisions, prefab, position, persistence, sector, payload array | 7, 17 |
| the `SendZDOs` finalizer that drops a peer's packet when the sync filter throws | 18 |
| each filter's exception handler | 18 |
| indexing and prefab registration after a fault | 18 |
| the sweep over every live object by prefab and position | 8, 17 |
| the sweep by prefab only, missing other prefabs at Storage | 8 |
| the removal from the list that holds a victim, and its dirty mark | 8 |
| the removal from the portal lists | 8 |
| the scan's position and persistence check | 8 |
| the stamp's sector flag and data revision | 7, 17 |
| the sync filter aborting the packet, and the send marked as failed | 18 |
| the data guard failing closed | 18 |
| indexing in a world loaded after a fault | 18, the faulted state |
| save repair only for the world and manager that are loaded | 18, a host switching worlds |
| the load log's byte and line limits | 19 |
| the keeper that keeps the storage chunk from emptying | 28 |
| an update to a record loaded from the save | 29 |
| keeping the records and latches of a scope that is not registered | 31 |
