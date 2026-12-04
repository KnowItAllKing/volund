# Owner requests: in-game gates

These scenarios prove what the off-game kit cannot. The kit runs the production router against simulated ownership. Only the game shows the adapter (`src/Volund/Game/OwnerNetwork.cs`) at work: a `ZDOID` rebuilt from a key, a scene lookup that also returns replicas the machine does not own, real zone unloads, and the game's own timing when ownership moves.

Rules for every run:
- Use a throwaway world made for the run. Record the Valheim version of every machine.
- A test plugin registers `OwnerRequests.Handle(new Source("volund.test", "owner"), handler)` on every machine that can own the target. The handler logs the request ID, `From`, `Target`, the body's type and the frame. It returns `OwnerVerdict.Admit(reply)` with a fixed 8-byte reply unless the scenario says otherwise.
- Requests use that source, a 16-byte payload and a 5 s timeout unless the scenario says otherwise. The target is an ordinary creature, keyed with `Peers.KeyOf(character)`.
- "The handler count" is the number of handler calls for one request ID across all machines.
- A test-only fixture plugin may act as a requester on the dedicated server, or change an object's owner on the server. It builds a key from a creature's record as `new ObjectKey(zdoid.UserID, zdoid.ID)`. It never ships.
- After each run, collect `BepInEx/LogOutput.log` and `BepInEx/volund-selfcheck.json` from every machine. Assert that the logs contain no Volund exception and no `Volund: owner-requests disabled after a fault` line, and that `Api.GetStatus(ServiceNames.OwnerRequests).IsUsable` is true at the start.

## Single player or a listen host

1. **`owner-request.local`**
   - The host owns a loaded creature next to the player. `Send` returns a ticket with `Pending == true`. Neither the handler nor `answered` runs inside `Send`.
   - On a later update the handler runs once with:
     - `request.Body` the creature's `Character`, `request.Target` equal to the key, and the payload equal byte for byte;
     - `request.From.Peer == Peers.Local`, `ReportedPlayerId` equal to `Player.m_localPlayer.GetPlayerID()`, and `ReportedCharacter` equal to `Peers.KeyOf(Player.m_localPlayer)`;
     - `PlatformUser` and `ReportedPlatformUser` empty, and `Backend == PeerBackend.Other`.
   - `answered` runs exactly once, with `Admitted`, `OwnerSeen == Peers.Local`, `Reply` equal to the handler's reply and `Connection.Peer == Peers.Local`. `ticket.Pending` is then false.
   - A handler that returns `OwnerVerdict.Refuse("busy")` gives `Refused` with `Reason == "busy"`. An unregistered source gives `Refused` with `Reason == "NoHandler"`. A handler that throws gives `Refused` with `Reason == "Handler failed"` and one logged warning.
   - A 513-byte payload, a timeout of 0 and a timeout of 10.5 each give `Unavailable` on a later update. The handler does not run.
   - Nine `Send` calls in one frame: the first eight are answered normally and the ninth is `RateLimited`.
   - `ticket.Cancel()` right after `Send` gives `Unavailable` once, and the handler never runs.
   - After an admission with an `ended` listener, the test plugin calls `OwnerRequests.NotifyEnded(request, "done")` from a later frame. `ended` runs once with `Ended`, `Reason == "done"` and `OwnerSeen == Peers.Local`. A `NotifyEnded` call made inside the admitting handler has no effect.
   - A key for a creature whose zone has unloaded and whose owner the game's sweep has cleared gives `OwnerChanged` with `OwnerSeen == 0`. The handler count is 0.

## One client on a dedicated server

2. **`server.owner-request.from-server`**
   - The client stands next to a creature it owns. A test-only server plugin builds the key from that creature's `ZDOID` and calls `Send` on the dedicated server.
   - The handler runs once, on the client. `request.Body` is the creature's `Character`, and `Peers.KeyOf` of that `Character` equals the key.
   - `request.From.Peer` equals the server's `Peers.Local`. `PlatformUser` and `ReportedPlatformUser` are empty, `Backend` is `PeerBackend.Other`, `ReportedPlayerId` is 0 and `ReportedCharacter.IsValid` is false.
   - The server's `answered` runs once with `Admitted`, `OwnerSeen` equal to the client's peer ID, `Reply` equal to the handler's reply, and `Connection.Peer` equal to the client's peer ID.
   - The handler queues claim acquisition instead of claiming inside the call. When the queued work runs, it checks again that the client owns the creature and that the instance is the same, then claims it with `CreatureBodies.Claim`. The creature moves under the claim.
   - Restart the server through its normal stop and start, and let the client rejoin. With a key built from the reloaded creature's `ZDOID`, the request is admitted the same way.
   - Repeat while the client runs into a dense area, so world sync fills the server's socket queue. The answer is `Admitted` before the deadline or `NoAnswer` at it. The handler count is never above 1.

3. **`server.owner-request.unloaded`**
   - The client owns a creature, then moves away until the creature's zone unloads on the client. Send within 2 s, before the server's sweep changes the owner.
   - The client's own request for that key gives `OwnerChanged` with `OwnerSeen` equal to the client's own peer ID. The handler count is 0.
   - A request from the test-only server plugin gives `OwnerChanged`, with `OwnerSeen` equal to the client's peer ID, or 0 once the sweep has cleared the owner. It never gives `Admitted`. The handler count is 0.

4. **`server.owner-request.rebuild`**
   - The test-only server plugin sends a request with an `ended` listener for a creature the client owns. The handler admits and starts a claim as in `server.owner-request.from-server`.
   - While the claim runs, the client moves away until the creature's zone unloads.
   - The claim's end callback runs once with `MotionEnd.OwnershipLost`. From it, the client calls `OwnerRequests.NotifyEnded(request, "unloaded")`.
   - The server's `ended` runs exactly once, with `Ended`, `Reason == "unloaded"`, `OwnerSeen` equal to the client's peer ID and `Connection.Peer` equal to the client's peer ID.
   - The handler count stays 1. No claim writes reach the creature after the unload.

5. **`server.owner-request.loopback`**
   - First, the local path. The client sends a request for a loaded creature it owns. The handler runs once on the client, and `request.From` equals, field for field, what the server's `Peers.TryIdentify(clientId)` returns. `answered` gives `Admitted` with `OwnerSeen` equal to the client's own peer ID.
   - The client's character dies. With the respawn screen held after the dead character is gone, the server's `Peers.TryIdentify(clientId)` still returns true with the client's peer ID and `ReportedPlayerId` 0, and 2 s later still returns true with the same peer ID, `ReportedPlayerId` 0 and no `ReportedCharacter`.
   - The client respawns. A request sent 2 s after the respawn carries `From.ReportedCharacter` equal to the new `Peers.KeyOf(Player.m_localPlayer)`.
   - Then the relay path. The client sends while its own copy of the creature names another owner, or none, and the server's copy names the client when the request arrives. A test-only server plugin can set the server's copy. In game this order is hard to arrange, because the request usually arrives before the object update.
     - The handler runs once, on the client. The handler count is 1.
     - `answered` gives `Admitted` with `OwnerSeen` equal to the client's own peer ID and `Connection.Peer == Peers.Local`.
     - A later `NotifyEnded(request, "done")` on the client reaches its own `ended` once, with `Ended` and `Reason == "done"`.

## Two accounts

These need a second account and cannot run today.

6. **`host path`**
   - A listen host and one client. The client sends a request for a loaded creature the host owns.
   - The host's handler runs once. `request.From.Peer` equals the client's peer ID, and `request.From` equals the host's `Peers.TryIdentify(clientId)` field for field.
   - The client's `answered` gives `Admitted` with `OwnerSeen` and `Connection.Peer` equal to the host's peer ID.
   - The host's later `NotifyEnded(request, "done")` reaches the client's `ended` once, with `Ended` and `OwnerSeen` equal to the host's peer ID.
   - The reverse: the host sends a request for a creature the client owns. The handler runs once, on the client, with `request.From.Peer` equal to the host's peer ID and `ReportedPlayerId` equal to the host's player ID. The host gets `Admitted` with `OwnerSeen` equal to the client's peer ID.

7. **`pair.owner-request.remote`**
   - Clients A and B on a dedicated server. A sends a request for a loaded creature B owns.
   - B's handler runs once. `request.From.Peer` equals A, and `request.From` equals the server's `Peers.TryIdentify(A)` field for field.
   - A's `answered` gives `Admitted` with `OwnerSeen == B` and `Connection` equal to the handle A received from `Peers.Joined` for B.
   - B's later `NotifyEnded(request, "done")` reaches A's `ended` once, with `Ended`, `OwnerSeen == B` and the same `Connection`.

8. **`pair.owner-request.owner-moves`**
   - B owns a creature. B walks away and A walks up to it, so ownership moves to A. Throughout the move, the test-only server plugin sends a request every 0.25 s.
   - Each request gets exactly one final answer: `Admitted`, `OwnerChanged` or `NoAnswer`. None ends `Unavailable` or `OwnerLeft` while both clients stay connected.
   - The handler count for each request ID is at most 1. A handler runs only on a machine whose own copy named itself as owner and which had the creature loaded at that moment.
   - For each `Admitted`, `OwnerSeen` names the machine whose handler ran.
   - Record how long each client's view of the owner differed from the server's. Record whether the former owner's position updates put it back as owner on the server, and for how long.

9. **`pair.owner-request.effect-handoff`**
   - The test-only server plugin sends a request with an `ended` listener. B admits it and claims the creature. Ownership then moves to A as in `pair.owner-request.owner-moves`.
   - B's claim ends with `MotionEnd.OwnershipLost`. B calls `NotifyEnded(request, "moved")`. The server's `ended` runs once, with `Ended`, `Reason == "moved"` and `OwnerSeen == B`.
   - A runs no handler for that request ID. No fixed step has claim writes from both A and B for that creature.

## Outages on a single player or a listen host

10. **`owner-request.local-outage`**
    - Run in a game started with `--volund-test-outages`. Register a handler for the test source and spawn a creature the host owns.
    - `TestOutages.Inject(source, "owner-requests", reason)`, then `TestOutages.Deliver()`. During the outage `Api.IsUsable("owner-requests")` is false, `OwnerRequests.Handle` throws `ServiceUnavailableException`, and a request to the creature answers `Unavailable` once. Let one frame pass so a Volund update runs.
    - Dispose the handle. `owner-requests` is usable at once, and `OwnerRequests.Handle` with the same source succeeds at once. A request to the creature answers `Admitted` from the handler registered after the outage. The handler from before never runs.
    - Inject and dispose again in the same frame, before any Volund update. `OwnerRequests.Handle` then throws `ServiceUnavailableException`, never `NullReferenceException`. Two frames later it succeeds.
    - The log has no Volund exception and no `owner-requests disabled after a fault` line.

## Summary

| Scenario | Side | In the smallest set before release |
| --- | --- | --- |
| `owner-request.local` | single player or host | yes |
| `server.owner-request.from-server` | one client on a dedicated server | yes |
| `server.owner-request.unloaded` | one client on a dedicated server | yes |
| `server.owner-request.rebuild` | one client on a dedicated server | no |
| `server.owner-request.loopback` | one client on a dedicated server | no |
| `host path` | listen host and one client | no |
| `pair.owner-request.remote` | two clients | no |
| `pair.owner-request.owner-moves` | two clients | no |
| `pair.owner-request.effect-handoff` | two clients | no |
| `owner-request.local-outage` | single player or host, test outages on | no |
