# Peer channel: in-game gates

These scenarios prove what the off-game kit cannot. The kit runs the production protocol over a simulated network. Only the game shows the adapter (`src/Volund/Game/PeerNetwork.cs`) at work: the real handshake order, real `ZPackage` frames on the `Volund.PeerChannel` RPC, Steam identities, the `admin-list-guard` prefix on `ZNet.RPC_AdminList`, and the socket queue the channel shares with world sync.

Rules for every run:
- Use a throwaway world made for the run. Record the Valheim version of every machine.
- A test plugin opens one channel on the server and on each client with `Channels.Open(new Source("volund.test", "peer"), 8192, handler)`. The handler logs the frame number, `Sender`, `Connection`, `FromServer` and the payload length of every message.
- A test-only fixture plugin may change the server's admin list, send a game RPC that a modified client could send, or make a client report a chosen peer ID. It never ships.
- Read the server's `peerRateDrops`, `peerRelayDrops` and `peerWarningsSuppressed` live from `Peers.Counters` through the group's server query, a few seconds after the last send. The same values reach `BepInEx/volund-selfcheck.json`, but when only the counters change the file is rewritten at most once a minute; collect it after the run.
- After each run, collect `BepInEx/LogOutput.log` and `BepInEx/volund-selfcheck.json` from every machine. Assert that the logs contain no Volund exception and no `Volund: peer-channel disabled after a fault` or `Volund: admin-list-guard disabled after a fault` line, unless the scenario says so.

## Single player or a listen host

1. **`channel.local`**
   - `Api.GetStatus(ServiceNames.PeerChannel).IsUsable` and `Api.GetStatus(ServiceNames.AdminListGuard).IsUsable` are true. `Peers.IsServer` is true. `Peers.Ready` is empty.
   - `ToServer(bytes)` and `ToPeer(Peers.Local, bytes)` each return `Queued`. The handler does not run inside either call.
   - Each message arrives once, from Volund's update, with `Sender == Peers.Local`, `Connection.Peer == Peers.Local`, `FromServer == true` and the payload equal byte for byte.
   - A message sent from inside the handler arrives on a later frame than that handler call.
   - A payload one byte over the channel's limit returns `TooLarge`. `Channels.Open` with a limit of 8193 throws `ArgumentOutOfRangeException`.
   - 250 one-byte sends to itself in one frame: the first 200 return `Queued` and the other 50 return `RateLimited`. `peerRateDrops` rises by 50.
   - A handler that throws on one message is logged once with a `peer-channel:` warning. Later messages still arrive.
   - `Peers.AskAdmin` answers `true`, from a later Volund update than the call.

## One client on a dedicated server

2. **`server.channel.hello`**
   - Start the server and wait for its self-check before anyone joins. `peer-channel` and `admin-list-guard` are usable on the headless server, and its log has no `peer-channel:` line.
   - Join with one client. On the server, `Peers.Ready` lists the client's peer ID once, and `Peers.Joined` fires once with a handle whose `Peer` is that ID. On the client, `Peers.Ready` lists the server's peer ID, and `Joined` fires once.
   - This holds whether or not the server's first announcement reached the client. Neither log contains an `announced protocol` line.
   - On a Steam server, `Peers.TryIdentify(clientId, out var who)` returns true with:
     - `who.Backend == PeerBackend.Steam`;
     - `who.PlatformUser` equal to the client's 17-digit Steam ID, and `who.ReportedPlatformUser` equal to it;
     - `who.ReportedPlayerId` equal to the client's `Player.m_localPlayer.GetPlayerID()`;
     - `who.ReportedCharacter` equal to the client's `Peers.KeyOf(Player.m_localPlayer)`.
   - `Peers.TryIdentify` with the handle from `Joined` returns the same identity.
   - On the client, `Peers.TryIdentify` and `Peers.IsAdmin` return false.

3. **`server.channel.loopback`**
   - Stand in a quiet area so world sync keeps the server's socket queue to the client small.
   - The client's `ToPeer(Peers.Local, bytes)` returns `Sent`. The message comes back through the server with `Sender == Peers.Local`, `Connection.Peer == Peers.Local`, `FromServer == false`, and the payload equal byte for byte. Check payloads of 0, 1 and 2048 bytes.
   - The client's `ToServer(bytes)` returns `Sent`. The server sees `Sender` equal to the client's ID, `Connection` equal to the handle from the server's `Joined`, and `FromServer == false`.
   - The server's `ToPeer(clientId, bytes)` returns `Sent`. The client sees `Sender` equal to the server's peer ID and `FromServer == true`.
   - The server's `ToAll(bytes, out var destinations)` returns `Sent`, with one entry: the client's ID mapped to `Sent`. On the client, `ToAll` returns `Unavailable`.
   - A frame larger than 8,128 bytes cannot pass the server. A frame is the payload plus the channel key plus 11 bytes, and 8 more for a relay. The client's self-relay of such a frame is refused on the client with `TooLarge`, because the server could never forward it, and `peerRelayDrops` does not change. The server's direct `ToPeer` of the same payload returns `TooLarge`, and its `ToAll` returns `TooLarge` with no destinations.
   - The client sends 250 one-byte frames to the server in one frame. The server's handler receives at most 200 of them in any trailing second, and `peerRateDrops` rises by the number not delivered.
   - With a channel key under 100 bytes, the client sends ten 8,000-byte payloads to the server in one frame. The server admits at most 65,536 bytes in any trailing second, so eight arrive and `peerRateDrops` rises by two.
   - Two seconds later, the client sends 150 one-byte self-relays in one frame. At most 100 come back in any trailing second, and `peerRelayDrops` rises by the rest.

4. **`server.channel.admin`**
   - A test-only server plugin adds the client's Steam ID to the server's admin list, then removes it.
   - In each state, the server's `Peers.IsAdmin(clientId)` equals the game's own `ZNet.instance.IsAdmin(who.ReportedPlatformUser)`.
   - In each state, the client's `Peers.AskAdmin` callback receives `true` while listed and `false` while not. It runs from a later Volund update than the call and within 5 s.
   - With the client not listed, a test-only client plugin sends the server an `AdminList` RPC that lists the client's own ID. Two seconds later the server's `Peers.IsAdmin(clientId)` and the game's own check are both false, the server's admin list is unchanged, and the client's `AskAdmin` answers `false`.
   - `admin-list-guard` stays usable on the server throughout.

5. **`server.channel.vanilla-peer`**
   - Join with a client that has no Volund. It connects and plays normally. The server never refuses or disconnects it.
   - The server's `Peers.Ready` never lists it and `Joined` never fires for it. The server's `ToPeer(itsId, bytes)` returns `NoPeerSupport`. `ToAll(bytes, out var destinations)` has no entry for it.
   - The server log has no `peer-channel:` line about that client, and no Volund line repeats per frame.
   - Repeat with a client whose Volund announces another protocol version. Use a test-only build that is never shipped.
     - The server logs exactly one `peer-channel: Peer <id> announced protocol <n>, expected 2.` line for that connection. The client logs one such line naming the server.
     - The connection stays open. The client's `ToServer` and the server's `ToPeer` for that connection return `NoPeerSupport` (the server's own `ToServer` is a send to itself and is not part of this check). `Joined` fires on neither side.

6. **`server.channel.relog`**
   - Keep the handle from the server's `Joined`. The client sends 50 messages to the server, logs out to the menu in the same frame, and rejoins.
   - On the server, `Left` fires once with a handle equal to the kept one. `Joined` then fires once with a new handle that is not equal to it.
   - `ToPeer(oldHandle, bytes)` returns `NotConnected`. `Peers.TryIdentify(oldHandle, out _)` returns false. `ToPeer(newHandle, bytes)` returns `Sent`.
   - After `Left`, the server's handler never receives a message whose `Connection` equals the old handle. Every message after the rejoin carries the new handle.
   - If the client rejoins under the same peer ID, the numeric `ToPeer(clientId, bytes)` reaches the new connection while the old handle still returns `NotConnected`.

7. **`server.channel.closed-socket`**
   - The client is on the server's admin list. It arms a job on the server, which runs one second later from the server's own every-frame step, outside any Volund callback. The job first waits up to 10 s for the server's queue to the client to fall below 2,048 bytes. The whole job is one call, so no game update runs in between.
   - Control, with the socket open: `Peers.TryIdentify` returns true with a platform account, `Peers.IsAdmin` returns true, a plain `ToPeer` returns `Sent` or `Queued`, and a first grant by connection in a control scope returns `Applied`.
   - The server then closes the client's socket with `m_rpc.GetSocket().Close()`. The row asserts that the game still lists the peer, that the peer's RPC is not connected, and that `Left` has not fired. It logs the closed socket's host name.
   - `Peers.TryIdentify` by handle and by number, and `Peers.IsAdmin`, return false. A plain and a kept `ToPeer` return `NotConnected`. In a second scope, a first grant by connection and one by subject return `Refused`, neither callback runs and there is no record.
   - The client rejoins and reads the result. `Left` fired once for the old handle. `OnSent` and `OnDropped` never ran.
   - A first grant by the new connection in the second scope returns `Applied`, and the client's `RequestOwn` returns its bytes at revision 1.

8. **`server.channel.queue-yield`**
   - A test-only server plugin calls `ToPeer(clientId, payload)` with 4,096-byte payloads every frame for 30 s. Before each call it reads the socket queue with `GetSendQueueSize()`.
     - Each call that returns `Sent` was made while the queue plus the frame was at most 8,128 bytes. Each call that would pass 8,128 bytes returns `RateLimited`.
     - Record the world-sync bytes sent to that client per second with and without the flood. World sync keeps sending in every round during the flood, and a creature moving near the client keeps updating on the client.
   - The client then runs into a dense area. While world sync fills the queue, the plugin's sends return `RateLimited`, and they return `Sent` again once the queue drains. Self-relays sent by the client during that time are dropped and counted in `peerRelayDrops`.
   - A server handler throws on every message while the client sends 20 messages a second for 10 s. The server log has at most 11 handler warnings for that channel, at most one per second. `peerWarningsSuppressed` rises by 200 minus the number of warnings logged.

9. **`server.channel.join-queue`**
   - Needs the test tool's read-only server query `send_queue`: a per-frame sample of each peer's send-queue size since its join. Until the tool has it, the scenario is registered explicit-only with the missing part "send_queue query".
   - The client rejoins, so world sync fills its queue on the server. From its spawn, it asks the server for a direct 64-byte `ToPeer` every 0.1 s until one returns `Sent`.
   - Record the time from the spawn to that first `Sent` frame and to its arrival on the client, and how many attempts returned `RateLimited` first.
   - 45 s after the spawn, read the trace through `send_queue`. Over the join sync, from the first sample to the last above 8,192 bytes, record:
     - how many frames had the queue below 8,128 bytes;
     - how many gaps there were and how long they lasted (median and longest);
     - the longest stretch at or above 8,128 bytes, and the largest queue.
   - Record `peerQueueRefusals`, `peerKeptDrops` and `peerKeptSent` from the server's `Peers.Counters` (through the server query) before the rejoin and after it.
   - The flush before world sync. Beside the probe above, the client sends a request every 0.5 s from its spawn until the sync ends, and the server answers each on a channel opened with `KeepSeconds = 30`, through the per-send form with the request number as its tag and `OnSent` set. When the flush did its work, the log and counters show:
     - `peerKeptSent`, and its part `peerKeptSentChannels`, rising during the join, by the number of answers that returned `Queued`, each with one `OnSent` line;
     - `peerKeptDrops` staying 0, with no `OnDropped` line;
     - the time from the spawn to the first library frame on the client at most the time to the first request plus 1 s, and every answer within 1 s of its request (the kit's bound; the model's worst at a 0.1 to 0.2 s round trip is 0.38 s);
     - on the server, no line saying `net.object-sync` was switched off after a fault, and `net.object-sync` ok in the self-check report.
   - The row measures and asserts only that the data came. Compare it with the off-game kit's model of the game (`NetKit`'s default refill mode) at 153,600 B/s, a 0.1 s round trip and 50 fps. In the model, 70% of frames during a sync have no room for a 200-byte frame, the longest stretch without room is 0.16 s, and a reply waits at most 0.26 s. A trace with no gaps during the sync means the kit's model is kinder than the game.

10. **`server.peers.identity-changed`**
   - The server subscribes to `Peers.IdentityChanged` and, at that moment, reads the client's identity. If the server already knows it, the reading gives the client's player ID and character. If not, an event for this connection comes within 10 s.
   - The client's player dies, and the row holds the respawn. Within 10 s the server reads player ID 0 for the connection. The respawn is then let go, and within 15 s the server reads the same player ID with the new character.
   - Every event names this connection.
   - An identity known at the subscription raises no event of its own: the first event is the one with ID 0. Otherwise every event before the death carries the player's ID, and there is at least one.
   - No event comes between the death and the first one with ID 0, which comes within 12 s of the death. Record how many events carry ID 0.
   - After them comes one event with the player's ID and the new character. It is the last one, and no other event names that character.

## Two clients

These need a second account and cannot run today.

11. **`pair.channel.relay`**
   - Clients A and B both join.
   - When A joins, B's `Joined` fires once for A, and A's fires once for B.
   - A's `ToPeer(B, bytes)` returns `Sent`. On B, `Sender == A`, `FromServer == false`, `Connection` equals the handle B received from `Joined` for A, and the payload is equal byte for byte.
   - A test-only plugin on A sends raw frames on the `Volund.PeerChannel` RPC that claim B, or the server, as sender. B never receives a message originated by A with `Sender == B` or with `FromServer == true`.
   - With two ready clients, each sender may relay 50 frames and 8,192 bytes per trailing second to one destination. For 5 s, A sends B 100 one-byte relays a second while B sends itself 10 a second. B receives at most 50 a second from A and all 10 of its own. `peerRelayDrops` rises by about 50 a second.
   - When A leaves, B's `Left` fires once with the same handle. B's `ToPeer(A, bytes)` then returns `NoPeerSupport`.
   - A test-only plugin makes a rejoining client report A's old peer ID. B gets `Joined` with a new handle that is not equal to the old one. Messages from the newcomer carry the new handle. B's `ToPeer(oldHandle, bytes)` returns `NotConnected`.

## Summary

| Scenario | Side | In the smallest set before release |
| --- | --- | --- |
| `channel.local` | single player or host | yes |
| `server.channel.hello` | one client on a dedicated server | yes |
| `server.channel.loopback` | one client on a dedicated server | yes |
| `server.channel.admin` | one client on a dedicated server | yes |
| `server.channel.vanilla-peer` | one client on a dedicated server | yes |
| `server.channel.relog` | one client on a dedicated server | no |
| `server.channel.closed-socket` | one client on a dedicated server | yes |
| `server.channel.queue-yield` | one client on a dedicated server | no |
| `server.channel.join-queue` | one client on a dedicated server | no |
| `server.peers.identity-changed` | one client on a dedicated server | no |
| `pair.channel.relay` | two clients | no |
