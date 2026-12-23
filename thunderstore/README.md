# Volund

Volund is a shared-mechanics library that lets cooperating Valheim mods cleanly share control over the local player's movement. Instead of fighting over the same Harmony patches, mods request a **motion lease**—allowing a controller to add drift to vanilla walking, drive a custom velocity, or hold the player in place for a physics step while preserving momentum.

Beyond player movement, Volund includes services to fit a support plane under the player's feet, check capsule clearance on steep faces, test fixed-world contacts, arbitrate claims on owned loose bodies, and help mods modify item records and inventory stacks. `Health.Intercept` registers damage rules; `Health.TryHeal` submits a heal with scaling and optional payment.

Volund handles the underlying mechanics; your mod provides the controls, gameplay rules, and content. Keep in mind that Volund only arbitrates between mods that use it—mods patching movement directly can still conflict. This is a `0.x` library with one consumer so far, so expect the API to evolve.

Between machines, Volund 0.7.0 adds:
- Byte channels between the server and its clients, with admin checks (`Channels`, `Peers`).
- Requests answered by whichever machine owns a body (`OwnerRequests`).
- World time, schedule inputs and server limits on sleep skips (`WorldClock`, `SleepSkip`, `Schedule`).
- Character and world records and one-time latches kept by the server in the world save (`ServerRecords`, `WorldKeys`).
- Damage credit and kill reports from the victim's owner, and floors that keep selected creatures alive (`Health`, `Kills`).
- Timed, paid holds on a creature or item that another machine simulates (`BodyHolds`).

Install the same Volund on the server and on every client. On a server without Volund these features answer that they are unavailable; Volund never refuses a connection. With Volund, a dedicated server or host ignores admin lists sent by peers, which the game would otherwise let overwrite its live list.

## Installing and depending on Volund

Volund is verified against **Valheim 1.0.32 (Unity 6000.0.85)** only.

- **Server and clients:** Install the Valheim BepInEx 5 pack and the same version of Volund on the dedicated server and all clients.
- **Manual installation:** Copy the package's `plugins/Volund` folder into `BepInEx/plugins`.
- **Dependencies:** Volund itself does not require Jötunn.

In your mod project, reference `Volund.dll` and `Volund.Contracts.dll` with copy-local disabled (`Private="false"`). Ship only your mod's own assemblies, and declare Volund as a BepInEx dependency with the minimum version you built against:

```csharp
[BepInDependency("knowitallking.volund", "0.7.0")]
[BepInPlugin("example.my-mod", "My Mod", "1.0.0")]
public class MyMod : BaseUnityPlugin { }
```

Without the version, a mod that uses anything added in 0.7.0 loads beside an older Volund and fails at its first call; with it, BepInEx refuses to load the mod and says which version it needs.

**Upgrading from 0.7.4:** recompile nothing. Install 0.7.5 on the server and every client together. 0.7.5 adds no member. Text that is not well-formed, such as an emoji cut in half, is refused before it can stop a world or character save. An exception from another mod during a hit, a heal or an item edit now costs that one call and no longer turns `health` or `items` off until the game restarts. Item merge and split rules are also asked for drops on the ground and at item and armor stands. A claim gate on a body stays until you dispose it, and a melee reach factor covers every copy of the weapon. The [changelog](https://github.com/KnowItAllKing/volund/blob/main/CHANGELOG.md) lists the details.

**Upgrading from 0.7.3:** recompile nothing. Install 0.7.4 on the server and every client together. 0.7.4 adds two members for the local player: `PlayerKnockback`, which scales the pushback the player receives, and `MeleeReach`, which scales the range of the player's melee swings with one kind of weapon (declare `"0.7.4"` to use them). A peer link announced under a machine's own number is now refused, and a client never counts itself the server because of one. The [changelog](https://github.com/KnowItAllKing/volund/blob/main/CHANGELOG.md) lists the details.

**Upgrading from 0.7.2:** recompile nothing. Install 0.7.3 on the server and every client together. 0.7.3 adds a damage stage, `DamageStage.BeforeStatusDamage`, for the fire, spirit and poison a hit hands to the burning, spirit and poison effects (declare `"0.7.3"` to use it). A mod that registers no rule there sees no change in damage, credit or health.

**Upgrading from 0.7.1:** recompile nothing. Install 0.7.2 on the server and every client together. 0.7.2 adds two server-side reads, `RecordScope.TryRead(connection, …)` (declare `"0.7.2"` to use them). A loose body's clearance no longer misses a player, boat or structure beyond an earlier, narrower check, and exempts only the departing player; a standing route counts a second terrain tile only across a continuous seam; a full record scope still releases a latch claim. The [changelog](https://github.com/KnowItAllKing/volund/blob/main/CHANGELOG.md) lists the details.

**Upgrading from 0.7.0:** recompile nothing. Install 0.7.1 on the server and every client together. 0.7.1 adds the server-side event `Peers.IdentityChanged` (declare `"0.7.1"` to use it). A kill notice for a player between characters is now held for up to 60 s instead of dropped. A capture now looks past a corpse, dropped item or limb to the fixed ground behind it. A rebuilt held body asks for its terms at once, and a player ID is read only from a character its connection created. The [changelog](https://github.com/KnowItAllKing/volund/blob/main/CHANGELOG.md) lists the details.

**Upgrading from 0.6.0:** recompile nothing. Install 0.7.0 on the server and every client. Status notifications for probes and faults now arrive on the next Volund update, each fault is logged once, and a few 0.6.0 services list game members they already used, so after a game update they report themselves unavailable at start-up instead of failing at first use. The [guide](https://github.com/KnowItAllKing/volund/blob/main/docs/volund-guide.md#upgrading-from-060) lists the details.

The portable contract major version is `1` (`Volund.Contracts.ContractVersion.Major`).

### What the self-check reads and writes

Volund never asks for an assembly to be loaded. It inspects game and Unity types, which can cause the runtime to resolve those types' dependencies as it would for any mod. The self-check reads no game files and contacts no network services. It writes one JSON report, `BepInEx/volund-selfcheck.json`, and updates it when deferred checks finish.

At startup, Volund runs a self-check against its registry of game dependencies. If a game update moves or changes a required member, the services that depend on it report themselves as unavailable and name the failed entry, and so do the services that build on them (requests, records and holds on the peer channel; kill credit on health). If an optional dependency fails, only the features relying on it degrade while everything else keeps working. Check `Volund.Api.GetStatus` and the BepInEx log before requesting a lease.

## Resources and license

The separate **Volund.Testing** archive provides game-free fakes for unit testing. The [source repository](https://github.com/KnowItAllKing/volund) also includes a modder guide, working examples, and the offline update checker. Distributed under the MIT License.
