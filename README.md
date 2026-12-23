# Volund

Volund is a shared-mechanics library that lets cooperating Valheim mods cleanly share control over the local player's movement. Instead of fighting over the same Harmony patches, mods request a **motion lease**—allowing a controller to add drift to vanilla walking, drive a custom velocity, or hold the player in place for a physics step while preserving momentum.

Beyond player movement, Volund includes services to:
- Fit a support plane under the player's feet and check capsule clearance for walking on steep surfaces.
- Test fixed-world contacts and arbitrate control over locally owned creatures and loose bodies.
- Register damage rules with `Health.Intercept` and submit a heal with scaling and optional payment through `Health.TryHeal`.
- Modify item records and inventory stacks safely.

Volund handles the underlying mechanics; your mod provides the controls, gameplay rules, and content. Keep in mind that Volund only arbitrates between mods that use it—mods patching movement directly can still conflict. This is a `0.x` library with one consumer so far, so expect the API to evolve.

Between machines, Volund 0.7.0 adds:
- Byte channels between the server and its clients, with admin checks (`Channels`, `Peers`).
- Requests answered by whichever machine owns a body (`OwnerRequests`).
- World time, schedule inputs and server limits on sleep skips (`WorldClock`, `SleepSkip`, `Schedule`).
- Character and world records and one-time latches kept by the server in the world save (`ServerRecords`, `WorldKeys`).
- Damage credit and kill reports from the victim's owner, and floors that keep selected creatures alive (`Health`, `Kills`).
- Timed, paid holds on a creature or item that another machine simulates (`BodyHolds`).

Install the same Volund on the server and on every client. On a server without Volund these features answer that they are unavailable; Volund never refuses a connection. With Volund, a dedicated server or host ignores admin lists sent by peers, which the game would otherwise let overwrite its live list.

## Compatibility

| Volund | Valheim | Unity | BepInExPack_Valheim | Contract major | Status |
|---|---|---|---|---|---|
| 0.7.5 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Current |
| 0.7.4 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.5 |
| 0.7.3 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.4 |
| 0.7.2 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.3 |
| 0.7.1 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.2 |
| 0.7.0 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.1 |
| 0.6.0 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.0 |

See the [compatibility history](docs/compatibility.md) to find the release for your game version.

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

**Upgrading from 0.6.0:** recompile nothing. Install 0.7.0 on the server and every client. Status notifications for probes and faults now arrive on the next Volund update, each fault is logged once, and a few 0.6.0 services list game members they already used, so after a game update they report themselves unavailable at start-up instead of failing at first use. The [guide](docs/volund-guide.md#upgrading-from-060) lists the details.

The portable contract major version is `1` (`Volund.Contracts.ContractVersion.Major`).

### What the self-check reads and writes

Volund never asks for an assembly to be loaded. It inspects game and Unity types, which can cause the runtime to resolve those types' dependencies as it would for any mod. The self-check reads no game files and contacts no network services. It writes one JSON report, `BepInEx/volund-selfcheck.json`, and updates it when deferred checks finish.

At startup, Volund runs a self-check against its registry of game dependencies. If a game update moves or changes a required member, the services that depend on it report themselves as unavailable and name the failed entry, and so do the services that build on them (requests, records and holds on the peer channel; kill credit on health). If an optional dependency fails, only the features relying on it degrade while everything else keeps working. Check `Volund.Api.GetStatus` and the BepInEx log before requesting a lease. Operations that require a usable service throw `ServiceUnavailableException`; Boolean checks such as `PlayerMotion.TryStart` return `false`. If motion is unavailable, `PlayerMotion.Start` returns `Refused` with reason `ServiceUnusable` (or `Shutdown` if the provider is closing).

## Developing and testing a mod

The separate **Volund.Testing** archive ships game-free fakes for unit testing. Your tests can run the exact same compiled movement step as your in-game plugin, simulate competing claims, and verify payments or lease handbacks without launching Valheim. (These fakes do not reproduce Unity physics or network timing.)

The repository includes three working examples:
- **Glider** and **Glider.Rule** — a paid movement controller shared between the plugin and unit tests.
- **RopeSwing** — a basic motion lease.
- **Whetstone** — an item transaction.

Read the [modder guide](docs/volund-guide.md) for a full walkthrough.

After a game update, run the offline checker (`scripts/volund-check.sh`) to compare Volund's registry declarations and method fingerprints against the original game assemblies. It outputs a JSON report highlighting broken members, changed method bodies, and behavioral assumptions to re-verify in game. See the [update runbook](docs/volund-update-runbook.md) for the complete process.

## Build from source

You will need the **.NET 10 SDK**. Create a reference directory **outside this checkout** containing the following subdirectories (or symbolic links to them):

- `game/` — the original DLLs from Valheim's `valheim_Data/Managed` directory.
- `server/` — the dedicated server’s original Managed DLLs for the full test suite, server checks and packaging.
- `bepinex/` — the DLLs from your installed BepInEx pack's `BepInEx/core` directory.
- `jotunn/` — `Jotunn.dll` from your Jötunn installation (only required to compile the Glider example in the full solution).

Without Jötunn, the solution skips the Glider plugin example; `Glider.Rule` still builds and its tests run with `dotnet test`.

> **Note:** Always use the original, unpublicized `assembly_valheim.dll`. All bindings to non-public game members go through Volund's registry, and publicizing the assembly would defeat that compile-time safeguard.

Point `VolundRefs` at your reference directory, then build, test, and verify coverage:

```sh
export VolundRefs=/path/to/valheim-references
dotnet build Volund.slnx -c Release
dotnet test Volund.slnx -c Release --no-build
scripts/volund-check.sh coverage
```

To run the in-game scenarios, see "Running the in-game scenarios" in [CONTRIBUTING.md](CONTRIBUTING.md).

Projects that vendor the registry also need both role baselines (including explicit `no-body` records) for coverage and the divergence list for server checks.

Alternatively, copy `Environment.props.example` to `Environment.props` and set the reference path there. To build just the Volund provider without the examples or tests, run:

```sh
dotnet build src/Volund -c Release
```

To package archives locally, run `scripts/package.sh` (requires Bash and Python 3). Separate archives for the plugin and the testing kit are written to `dist/`. To regenerate the included icon, run `python3 thunderstore/generate.py` on Linux with librsvg 2 and Cairo installed.

## License

Volund is distributed under the MIT License. See [LICENSE](LICENSE).
