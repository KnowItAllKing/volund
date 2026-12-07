# Updating Volund After a Game Patch

Volund declares every dependency it has on Valheim's internals in a single registry under `src/Volund/Registry/Dependencies/*.cs`. Two checks read that registry:

- The **offline checker** compares the registry against Valheim's assembly files without launching the game.
- The **startup self-check** verifies the registry against the running game every time Volund loads.

For release steps and recording additional verified game versions, see the [release procedure](releasing.md).

## 1. Run the offline check

```sh
# Check the configured client assemblies:
scripts/volund-check.sh

# Check the configured dedicated server assemblies:
scripts/volund-check.sh --role server

# Or point directly at a client Managed directory:
scripts/volund-check.sh "/path/to/valheim_Data/Managed"
```

Keep your previous client and server reference assemblies outside the checkout so you can compare them against the new patch. Point `VolundRefs` at the updated reference directory (see the [README](../README.md#build-from-source)). If you pass a folder path on the command line, it must come first—running `scripts/volund-check.sh --quiet "/path"` is rejected as a usage error (exit `2`).

The script builds the checker, prints a human-readable summary, and writes a JSON report to `out/volund-check/report.json`. Pass `--json FILE` to write the report elsewhere, or `--quiet` to print only the summary line. Valheim is never started.

| Exit code | Meaning | Next step |
|---|---|---|
| `0` | Every offline-verifiable entry matches, and all existing method fingerprints match. Missing fingerprints are reported separately as `no-baseline`; packaging rejects them. | If the game version in the summary differs from `game.version` in `src/Volund/Registry/baseline.json`, follow [Section 1a](#1a-a-new-game-build-with-no-detected-changes-exit-0). Otherwise, nothing to fix—build and test the solution. |
| `1` | A registry check failed, coverage found a violation (including a missing method record in either baseline), a release DLL failed inspection, or `compare-live` found a role or module mismatch. | Follow [Section 3](#3-fix-a-missing-or-changed-entry-exit-1). |
| `2` | Invalid input or a refused baseline update, including client modules supplied for a server update, server modules supplied for a client update, or a vanished divergence awaiting review. An unexpected checker error also exits `2` and prints its stack trace. | Check the error message and fix the invocation or file. |
| `3` | A registered method body changed, appeared or disappeared, or a server check found an unreviewed client/server pair, a stale hash in a reviewed pair, or a reviewed pair that no longer differs (`vanished-divergence`, usually a client baseline blessed from the server build). | Follow [Section 4](#4-review-a-changed-method-body-exit-3). |
| `4` | (`release-guard` only) The plugin ID is still set to the placeholder value. | Follow [Section 7](#7-other-commands). |

## 1a. A new game build with no detected changes (exit 0)

Some Valheim updates only bump the version number or modify assets, leaving every declared member and hooked method body untouched. In that case, the offline check exits `0`, but the baseline file still records the old build.

1. Compare the previous and updated assemblies in a local decompiler and note what changed.
2. For an “also verified” documentation-only note, keep the existing baseline and continue to step 3. Only when preparing a new Volund release for this build, record its identity:

   ```sh
   scripts/volund-check.sh --update-baseline
   scripts/volund-check.sh --role server --update-baseline
   ```

   Review both roles and refresh both identities for packaging. Method fingerprints stay identical. Each baseline records the new `game.version` and the `mvid` and `sha256` of each updated assembly. Confirm this with `git diff -- src/Volund/Registry/baseline.json src/Volund/Registry/baseline.server.json`, then commit the change with the game version in the commit message.
3. Run the test suite and coverage check:

   ```sh
   dotnet test Volund.slnx -c Release
   scripts/volund-check.sh coverage
   ```

4. Run `scripts/volund-check.sh --role server` against the new dedicated server build. Review the server report against its own baseline and inspect each client/server difference. The checker requires the exact pair in `baseline.divergence.json`. For Valheim 1.0.32 the list contains only `health.rpcdamage`. Check the server assembly identity before removing a vanished pair. A server update refuses the reviewed client module or an unresolved vanished pair.
5. The offline check looks for animator parameter names in game code. The live check verifies the parameters on the player’s controller, which updated asset bundles can change. On your next test run in single player and on a dedicated server, inspect the self-check log line and `volund-selfcheck.json` (see [Section 6](#6-the-in-game-self-check)). Confirm that it reports the new game version and zero failed entries.

## 2. Read the report

The console summary names the game build and any affected services. The JSON report contains full details:

- `verdict` (`ok`, `broken`, or `review`) and `exitCode` (matches the process exit code).
- `game.version` (read from the game assemblies), `game.assemblies[]` (assembly name, module version ID (MVID), and an offline SHA-256 file hash), and `baseline.game` (the build the stored method fingerprints came from).
- `summary`: counts by status, plus `disabledServices`, `degradedServices`, and `servicesToReview` (usable services whose hooked method bodies changed).
- `services[]`: each service's `state`, `failedRequired`, `failedOptional`, `bodyChanged`, and every registry entry it depends on.
- `rechecks[]`: manual in-game checks to perform (the repository ships no scenario runner), along with the behavioral assumption each verifies and why it was triggered (for example, `character.update-walking body changed`).
- `entries[]`: one object per registry entry:
  - `id`: stable identifier (for example, `character.update-walking`).
  - `kind`: `type`, `method`, `field`, `property`, `animator-parameter`, `prefab`, `environment`, or `assumption`.
  - `status`: `ok`, `missing` (the assembly, type, member, or name is gone), `changed` (the name exists with a different shape), `unverifiable-offline` (can only be verified in a running game), or `error` (the check itself failed; treat as missing).
  - `requiredBy` / `optionalFor`: services disabled vs. degraded if this entry fails.
  - `expected` / `found`: the declared shape (for example, `instance void UpdateWalking(float)`) vs. what the game actually contains (`null` if missing), along with `candidates` (same-named overloads or types elsewhere) and a one-sentence `detail`.
  - `declaredAt` (`file:line`) and `handle` (for example, `MotionDependencies.UpdateWalking`): where the dependency is declared. Search for the handle to find every usage.
  - `body` (methods only): `status` (`unchanged`, `changed`, `no-baseline`, or `no-body`), hashes, instruction counts, and `referencesAdded`/`referencesRemoved` (members the method started or stopped referencing).
  - `fix`: a short paragraph explaining how to resolve the issue.

A service is **disabled** if any required entry fails, and **degraded** if only optional entries fail. A broken entry only affects the services that declare it.

## 3. Fix a missing or changed entry (exit 1)

For every entry marked `missing` or `changed`:

1. **Locate the member.** Inspect the updated game assembly in a local decompiler. Search for the old name, inspect `candidates`, and look at `referencesAdded` on nearby changed method bodies—renamed members usually keep their callers.
2. **Update renamed or reshaped members.** If only the name or signature changed while the behavior stayed the same, update the declaration at `declaredAt`. Use Volund's canonical type syntax:
   - C# keywords for built-in types (`float`, `bool`)
   - Namespace-qualified names (`UnityEngine.Vector3`)
   - `+` for nested types (`HitData+DamageModifier`)
   - `ref ` or `out ` prefixes on parameters

   Then update every usage of the `handle`: bindings in `src/Volund/Game/`, Harmony hook methods whose parameters mirror the target, and delegate types passed to `Bind.Method`.
3. **Handle semantic changes honestly.** If a member's behavior changed or it was removed without a replacement, do not paper over it. Either downgrade it to `Need.Optional(...)` and make the calling code degrade gracefully without it, or remove the feature that depended on it. Document the decision in `CHANGELOG.md`.
4. **Fix missing animator parameters.** A `missing` animator-parameter entry means the game code no longer references that parameter string. Look for the updated name—usually near other `ZSyncAnimation.GetHash("...")` calls in the same class—and update the key.
5. **Re-verify.** Re-run `scripts/volund-check.sh` until it exits `0` or `3`, then run the test suite and coverage check.

> **Important:** Never edit `baseline.json` by hand, and never try to refresh it to silence exit `1`—the checker refuses `--update-baseline` while any entry is broken.

## 4. Review a changed method body (exit 3)

Exit `3` calls for review of a changed method body, a change in whether IL exists, or a server difference whose exact client/server pair has not been reviewed. Inspect `summary.unreviewedDifferences` for the IDs of those pairs.

1. For each entry listed under `servicesToReview`, open the updated assembly in a local decompiler and inspect the code around `referencesAdded` and `referencesRemoved`.
2. Re-run every scenario listed under `rechecks[]`. Each scenario verifies a behavioral assumption—such as call ordering, a threshold, or timing—that signatures alone cannot guarantee. Test these in game with a consumer mod; the off-game testing kit cannot verify live engine behavior.
3. If everything still behaves as expected, bless the updated method bodies:

   ```sh
   scripts/volund-check.sh --update-baseline
   ```

   For the server use `scripts/volund-check.sh --role server --update-baseline`. Each command rewrites its role’s baseline with the new fingerprints and game identity, then re-runs the report (which should now exit `0`). Commit the updated baseline with a message naming the game version and the scenarios that passed.
4. If the behavior did change, update Volund's code (or the assumption's description) first, then bless the baseline.

Note that compiler-generated names (such as lambdas and closures) are masked out during fingerprinting, so benign recompilations of unchanged game code will not trigger false positives.

## 5. Assumptions and their scenarios

Behavioral assumptions are registry entries with kind `assumption`. Because neither automated check can prove them, they report as `unverifiable-offline` offline or `awaiting-scenario` in game, and they never mark a service as failed. Each assumption names the in-game scenario that verifies it and the method entries it watches:

| Assumption | Scenario ID | Watched methods |
|---|---|---|
| `motion.assume.owner-only` | `volund.motion.remote-player-untouched` | `character.custom-fixed-update`, `character.update-motion` |
| `motion.assume.friction-reset` | `volund.motion.friction-restored-on-release` | `character.update-motion` |
| `motion.assume.swim-exit-grace` | `volund.motion.swim-exit` | `character.update-motion`, `character.update-swimming` |
| `motion.assume.ground-force-once` | `volund.motion.walk-drift-once` | `character.update-walking`, `character.apply-ground-force` |
| `motion.assume.landing-damage` | `volund.motion.landing-damage-credit` | `character.update-ground-contact` |
| `motion.assume.cutscene-tag` | `volund.motion.no-claim-in-cutscene` | `character.in-cutscene` |
| `motion.assume.ground-contact-rule` | `volund.motion.landing-damage-credit` | `character.on-collision-stay` |
| `health.assume.delivery` | `volund.health.hit` | `health.rpcdamage`, `health.apply`, `health.tick.stats`, `health.tick.wet`, `health.tick.burning`, `health.tick.smoke`, `health.tick.poison` |
| `health.assume.corpse` | `volund.health.corpse` | `health.characterragdoll`, `health.humanoidragdoll`, `health.tomb`, `health.setuptomb` |
| `health.assume.split` | `volund.health.split.part` | `health.rpcdamage`, `health.apply`, `health.tick.burning`, `health.tick.poison`, `credit.fire-dose`, `credit.spirit-dose`, `credit.poison-dose` |

For the cutscene and ground-contact checks, verify that motion claims are refused when entering a cutscene and that contact classification matches Valheim's landing-damage rule. For health, verify that each decoded hit reaches final HP subtraction once, periodic damage arrives as separate hits, the owner initializes the ragdoll or tombstone while the victim is still readable, and the fire, spirit and poison the game passes to its effect calls after armour are the parts the status-damage stage offered, with ticks scaled by `ApplyDamage`'s taken rate.

## 6. The in-game self-check

Whenever Volund loads, it checks every registry entry against the running game before any service is used. It outputs:

- A summary line in the BepInEx log (`BepInEx/LogOutput.log`), plus one warning per failed entry showing what was expected, what was found, the game version, and where it is declared.
- A runtime JSON report with `"mode": "runtime"`, omitting the offline-only `exitCode` and `baseline` fields, at `BepInEx/volund-selfcheck.json`.

If an optional location type's assembly is absent at startup, its entry stays `deferred`. On clients and dedicated servers, the world probe completes it once the `znetscene.instance` binding resolves and returns a scene. The first location inspection can also complete it. If the scene binding fails or the probes stop, the entry waits for a location inspection. The log names the point at which a type resolved. A location inspection updates the live status immediately. Volund writes the report at the start of its next `Update`, before notifying subscribers. If Volund shuts down first, it flushes the pending report once active callbacks have returned.

The live check verifies animator parameters when a local player first spawns. On a dedicated server, no local player spawns, so animator entries report `not-applicable` with the detail `not-applicable (dedicated server)`. The session role appears in the summary and at the top of the report. A client hosting a world reports `host` once its local player spawns.

Consumer mods inspect service availability through `Volund.Api.GetStatus(name)` and `Api.StatusChanged`. Operations that require a usable service throw `ServiceUnavailableException`; Boolean checks such as `PlayerMotion.TryStart` return `false`. Some operations use other fallbacks: `Wind.Register` may return an inactive handle, and `Health.TryHeal` returns the numeric HP gain (zero when unavailable). Volund never throws a `NullReferenceException` from a broken binding, and it never prevents other services or the game from running.

Reports produced before the role field was added fail `compare-live` with exit 1. Run comparisons through the script or from the Volund checkout. The script resolves relative report paths from the checkout root.

If something misbehaves in game even though the offline check passed, check `BepInEx/volund-selfcheck.json` to see what the live runtime actually saw. After world load, run `scripts/volund-check.sh compare-live --report /path/to/BepInEx/volund-selfcheck.json`. The checker matches the complete set of assembly names and MVIDs with the baseline for the reported role. Hosts use the client build. An MVID match means the modules report the same build identifier. It cannot establish byte-for-byte equality or rule out edits that preserved the MVID. Schema 1 makes `sha256` optional. Only the offline checker opens the DLL files to hash their bytes.

## 7. Other commands

```sh
# Verify Volund touches game internals only through registry bindings and hooks, and that every service
# requires each entry its code reaches (exit 1 lists violations)
scripts/volund-check.sh coverage

# Print each service's registry reach derived from the built library, with a call path per entry
scripts/volund-check.sh reach --volund src/Volund/bin/Debug/Volund.dll

# Dump every registry entry as JSON (id, kind, services, target, expected, declaration)
scripts/volund-check.sh list

# Build release packages (exits 4 if the plugin ID is still a placeholder)
scripts/package.sh
```

Volund's BepInEx plugin ID is `knowitallking.volund`, defined in `src/Volund/PluginIdentity.cs`. The packaging script checks the compiled plugin ID. Its release guard inspects every DLL staged for either archive, including both copies of the contracts DLL. Exit `1` identifies the prohibited reference, literal or native import. Exit `4` identifies a placeholder plugin ID.

## 8. Adding a new dependency

To add a new game dependency:

1. Declare it as a `static readonly` field inside the relevant service's class under `src/Volund/Registry/Dependencies/` using `Declare.Type`, `Declare.Method`, `Declare.Field`, `Declare.Property`, `Declare.AnimatorParameter`, `Declare.Prefab`, `Declare.Environment`, or `Declare.Assumption`.
2. Give it a stable lowercase ID, a one-line reason, and the services that rely on it (`Need.Required` or `Need.Optional`). List every service whose code reaches the member, including through shared helpers, except a service that requires another one which already lists it (`ServiceCatalog.Links`: requests, records and holds require the peer channel; kill credit requires health). Coverage derives each service's reach from the built library and names any service you missed, with the call path. A method Volund only watches for a rule it mirrors, and never calls, is declared with `.WatchOnly()`.
3. If a service starts to build on another service, add one line to `ServiceCatalog.Links` (required or optional, with what it loses) rather than copying the other service's entries.
4. Access the member exclusively through that declaration handle—using `Bind.Field<TOwner, TValue>(...)`, `Bind.Method<TDelegate>(...)`, `Bind.Property<T>(...)`, `Bind.StaticField<T>(...)`, or `Hooks.Prefix`/`Hooks.Postfix(service, entry, patch)`. The coverage check rejects direct game-member references in the built library.
5. Run `scripts/volund-check.sh --update-baseline` and `scripts/volund-check.sh --role server --update-baseline` to record the reviewed method in both baselines. A method without managed IL gets an explicit `no-body` record. If a body appears or disappears, the checker exits 3.

The ownership check examines storage setters, writable ownership properties and game methods within two direct call levels of an ownership change on either build. It checks registry declarations and their consumers, with an empty caller exception list. Installing a prefix on a target does not invoke that target. Coverage requires both game assembly folders to derive the helper list. It flags named reflection and expression lookups in a method that obtains a game type with `typeof`. It checks string-based Harmony `AccessTools` and `Traverse` lookups when the same method obtains a game type or names an ownership setter or helper. Review runtime-derived types, lookups assembled across methods, virtual dispatch, longer helper chains and native code separately. The scan cannot follow those paths reliably.

The reach pass starts from each service's guarded code: delegates handed to `ServiceGate` with the service's name, and methods that check that service alone. It follows calls, delegates, compiler-generated state machines, in-library virtual and interface implementations, and methods named in a string beside a type token or in their own type (patches installed by name, methods a transpiler inserts). It stops at another service's guarded code. It cannot see reflection on names assembled at run time, delegates handed in from outside the library, or which branch of a method runs; a guard that is a state flag rather than a usability check looks like no guard. `Reach.Shared` in the checker lists the three places reviewed for this, each with its reason, and a test fails when one of them is no longer needed.
