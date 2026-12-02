# Volund in-game scenarios

A test-only BepInEx plugin that checks Volund inside a running game and on a dedicated server. It registers scenarios
with an external test harness, **which is not part of this repository**: without it this project does not build and
the scenarios cannot run. Everything else in the repository builds and tests without it.

The plugin never ships. It is not in `Volund.slnx`, `scripts/package.sh` does not stage it, and the release guard that
packaging runs refuses any staged scenario or harness assembly, and any shipped assembly that references one
(`tools/Volund.Check/TestAssemblyGuard.cs`).

## Building

```sh
dotnet build tests/Volund.Scenarios/Volund.Scenarios.csproj -c Debug \
  -p:BenchHarnessDir=<folder holding Bench.Harness.dll> \
  -p:BenchHooksDir=<folder holding the harness's VolundHooks.cs>
```

Both properties can also come from the environment. Neither has a default; without them the build stops with one
line saying so. The project references Volund as a mod does (`[BepInDependency]`, public API only) and builds it
through a project reference; `VolundRefs` selects the game references as for the rest of the repository. Its output
folder holds only `Volund.Scenarios.dll`. `bench.toml` at the repository root tells the harness how to build and deploy
it.

The plugin loads on a client and on a dedicated server. It uses only members present in the dedicated server's build:
build it with `VolundRefs` pointing at a layout whose `game` folder is the server's to check that.

## Layout

| Path | What it holds |
| --- | --- |
| `ScenarioPlugin.cs` | The plugin: finds the groups, declares their hooks once, registers them. Not edited to add a group. |
| `Framework/` | The helpers shared by every group (below). |
| `Groups/` | One file per service's scenarios. |

### Adding a group

Add one file under `Groups/` with a class deriving from `ScenarioGroup` and one line naming it:

```csharp
[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.ClockScenarios))]

public sealed class ClockScenarios : ScenarioGroup
{
    public override string Name => "clock";

    public override void Register(Registrar r)
    {
        r.Scenario("volund.clock.ready", Ready);
        r.ServerCheck("volund.server.clock.sleep-limit", SleepLimit, 120f);
        s_limit = r.Query("volund-clock-limit", AnswerLimit);
    }
}
```

No shared file changes. The registrar checks each name and the plugin declares the union of the hooks the groups use.
A group whose registration throws is left out whole and replaced by a failing scenario `volund.load.<group>` naming
the error, so the others still load and the failure shows in every run.

Rules the registrar enforces:

- A scenario's name is `volund.` followed by its name in the gate document. A name starting `volund.server.` is a
  server check (it runs only on a client joined to the dedicated test server), and a server check's name starts so.
- A row that needs something the harness does not offer is registered with `Explicit(name, missing, body)`: it runs
  only when named, and logs what it needs.
- A row that joins a server with a different plugin set (a server without Volund: `server.clock.vanilla`,
  `credit.vanilla-server`) is written in full and registered with `Explicit`, its missing part given as
  `"mixed flavours"`: the harness will pair such a client and server later. That server runs neither Volund nor this
  plugin, so such a scenario asks it none of this plugin's queries.
- A server query's name starts with `volund-` and is not one of the harness's own.
- `Register` only registers: no game state is touched, because the plugin also loads on a server with no player,
  camera or graphics device.

## Helpers

| Helper | Use |
| --- | --- |
| `Scope` | `using (var scope = Scope.Open(ctx))`: `Add` a registration (limit, floor, rule, gate), `Undo` a change, `Subscribe` to an event. Undone in reverse order on every path. A scope left open fails the scenario and is closed. |
| `Waits` | `Until` (a condition, with a real-time limit, reporting whether it held), `Never` (nothing happens for a window), `WorldSeconds`, `FixedSteps`. |
| `Creatures` | `Spawn` a test creature, tracked as a fixture, with its AI off by default so it neither moves nor attacks. |
| `Hits`, `DamageLog` | A melee hit filled as an attack fills it, landed through `Character.Damage`; the game's own report of each applied hit. |
| `Observe` | Game state read the game's way: world time, role, server or client. |
| `ServerQuery` | `Registrar.Query` gives a typed query: the handler fills a `ServerAnswer`; `Ask` gives a `ServerReply` whose typed reads fail the scenario on a missing value. In single player the host is the server and the handler runs in-process, so one scenario serves both modes. |
| `ServerFixtures` | A registration made on the server for a scenario (`Hold`, then `Release`). Anything left is released before the next scenario and listed in the recovery's actions. |
| `Registrar.EveryFrame` | A watcher from the plugin's load, outside any scenario: for what happens before a scenario can run (a world loading, a server before its first client). |
| `LogCapture`, `LogFile` | Log lines while a scenario runs; this process's `BepInEx/LogOutput.log` for earlier ones. |
| `SelfCheckReport`, `MiniJson` | Volund's self-check report file, read as a mod reads it. |

## The self-check gate

`Groups/SelfCheckScenarios.cs` holds the scenario parts of the client and server self-check gate in
[`docs/releasing.md`](../../docs/releasing.md):

| Scenario | Where | Asserts |
| --- | --- | --- |
| `volund.selfcheck.report` | host (single player) and client | Role host or client in the report and the log; no entry deferred, missing, changed or in error; every entry ok or awaiting a scenario; the asset-holder entry ok and its resolved-at line kept; health available. |
| `volund.selfcheck.creature-hit` | host and client | A creature hits the client-owned test character once: one HP loss equal to the damage applied; health available before and after; no Volund warning or error. |
| `volund.server.selfcheck.report` | dedicated server, read before its first client joined | Role dedicated server in the report and the log; no entry deferred, missing, changed or in error; every not-applicable entry an animator parameter with the dedicated-server detail; every service available; the asset-holder entry ok and its line kept. |

Steps of the gate a tester still does by hand, with the harness's scripts from this checkout:

1. `game-test.sh volund.selfcheck.` in the `vllib` slot (host), and `game-test-server.sh volund.` (client and
   server checks).
2. `game-test.sh --boot <seconds>` in the `vlboot` slot: a host world with Volund and the harness only. Then
   `scripts/volund-check.sh compare-live --report <that slot's profile>/BepInEx/volund-selfcheck.json`; expect
   `role host` and five matching IDs.
3. For a client and the dedicated server, `compare-live` on each process's `BepInEx/volund-selfcheck.json` after a
   `game-test-server.sh` run; expect `role client` and `role dedicated server`.
4. Compare the `N entries` printed by `scripts/volund-check.sh` and `scripts/volund-check.sh --role server` with the
   entries count in the summary line each scenario logs.

What the harness does not give the gate: a profile with only BepInEx and Volund (a harness profile always adds the
harness and its preloader), the packaged Release plugin (it deploys this checkout's Debug build), a boot run on the
dedicated server, and a session kept open for `compare-live` while the client is in the world.

## Notes for scenario authors

Facts the later groups rest on, checked in the harness's source and the game's decompiled code (Valheim 1.0.32). The
harness's files are named as in its own source tree.

**The harness**

- Before each scenario the harness recovers the session, then resets the player (`TestEnvironment.cs:280-347`,
  `350-437`): this plugin's recovery steps, a respawn if dead, god, ghost and debug fly off, inventory, food and every
  status effect cleared, creatures within 60 m of the player destroyed, the player healed to its food-less maximum
  and taken home. World time, global keys and anything on the server are **not** reset.
- Every session sets `SpawnSystem.m_nospawn = true` (`TestEnvironment.cs:204`): no natural spawns.
- The reset unlocks and relocks the time of day at noon (`TestEnvironment.cs:396-397`, `451-463`): it sets
  `EnvMan.m_debugTimeOfDay`, `m_debugTime = 0.5` and the smoothed day fraction. Spawning and rejoining lock it too
  (`AutoLoader.cs:87`, `122`, `181`). World time keeps running. The dedicated server's harness does not lock it.
- `TestContext.SpawnPrefab` instantiates and nothing more (`TestContext.cs:284-298`): track the object with
  `FixtureScenery.Track` (or use `Creatures.Spawn`).
- `TestContext.WaitUntil` checks once per frame against real time and records a failure on timeout
  (`TestContext.cs:133-158`); `TestContext.Wait` counts scaled game time (`126-130`).
- A scenario stopped by a failure, an exception, its time limit or a lost connection has its iterators disposed,
  innermost first (`TestRunner.cs:603-630`): `using` and `finally` run, but cannot yield. Undo on the server through
  `ServerFixtures`, which the recovery clears.
- The context's time, console and creature helpers are internal (`TestContext.cs:216-260`, `299`): a scenario sets
  world time itself (`ZNet.SetNetTime` is public, `ZNet.cs:2798`) or, on the dedicated server, through the harness's
  `settime` query.
- `settime <seconds>` refuses a non-finite or unusable time and refuses while a time skip runs; it calls
  `ZNet.SetNetTime` and answers `time` (`ServerHarness.cs:476-489`). `sleep_state` answers `time`, `sleeping`,
  `timeSkipping`, `skipToTime`, `isNight`, `isAfternoon`, `dayFraction`, `everybodyInBed`, `characters`,
  `sleepStarts`, `sleepStops` and the last skip's `lastSkipCalledAt`, `lastSkipVanillaMorning`, `lastSkipTarget`,
  `lastSkipStarted`, `lastSkipPlan` (`491-515`). Both exist on the dedicated server only.
- The server harness records the last skip in a `SkipToMorning` postfix at `Priority.Last` (`ServerHarness.cs:788-806`),
  the same priority as Volund's own postfix, so `lastSkipTarget` is not known to be read after Volund's limit. It counts
  `SleepStart` and `SleepStop` broadcasts in a prefix on `ZRoutedRpc.InvokeRoutedRPC` (`821-833`).
- `AutoLoader.Rejoin` logs out, waits for the menu, joins again and relocks the time of day (`AutoLoader.cs:98-123`).

**The game**

- World time is `ZNet.m_netTime`. A dedicated server advances it only while a player is connected; a client always
  does (`ZNet.UpdateNetTime`, `ZNet.cs:1283-1296`). The server sends `NetTime` to ready peers every two seconds
  (`ZNet.SendPeriodicData`, `ZNet.cs:1553-1563`, `1595-1604`) and the client overwrites its time with it (`RPC_NetTime`, `ZNet.cs:1606-1609`).
- `EnvMan.IsNight` and `IsAfternoon` come from the smoothed day fraction (`EnvMan.cs:390-395`, `1107-1125`), which
  follows world time slowly (`EnvMan.cs:353-361`) unless the time of day is locked. At the harness's noon lock the day
  fraction is 0.5, which `CalculateAfternoon` counts as afternoon (`EnvMan.cs:1107-1115`): the lock alone does not keep a
  bed sleep from starting, so a scenario that must not start one keeps every character out of bed.
- The host or server checks for sleep every two seconds (`Game.cs:295`). It starts a skip when not skipping, in the
  afternoon or at night, with every character's object `inBed`, and ten seconds after the last sleep; it calls
  `EnvMan.SkipToMorning` and broadcasts `SleepStart`, and broadcasts `SleepStop` once the skip ends
  (`Game.cs:945-983`).
- `SkipToMorning` targets the next morning (day start plus 0.15 day) at a speed that takes twelve seconds
  (`EnvMan.cs:990-1001`). The skip advances in `EnvMan.FixedUpdate` (`EnvMan.cs:337-344`); its last step writes
  exactly the target through `ZNet.SetNetTime` (`EnvMan.cs:970-983`). The target field `m_skipToTime` is private
  (`EnvMan.cs:115`).
- `Character.Damage` sends the hit to the owner (`Character.cs:2244-2250`), which applies it in `RPC_Damage` and
  `ApplyDamage` (`Character.cs:2253`, `2429`); `m_onDamaged` fires once per applied hit, after the health write
  (`Character.cs:2479`, `2495-2497`). A melee attack fills its hit as `Attack.cs:1118-1139` shows.
- Disabling a creature's `BaseAI` takes it off the AI update list (`BaseAI.cs:259-268`).
- BepInEx writes `BepInEx/LogOutput.log` through a writer flushed every two seconds; a second process on the same
  profile writes `LogOutput.log.1` instead.

## What the harness's public surface lacks

Found while writing these helpers; each is worked around here or listed as missing:

- No way to read or set world time, lock or unlock the time of day, or run a console command from a scenario in
  single player (the context's helpers are internal; the `settime` and `sleep_state` queries exist only on the
  dedicated server).
- `worldKeyOwners` is a declarable hook with no public method to register it.
- No hook for a scenario plugin's own per-frame work on the dedicated server, or for state before the first client
  joins: this plugin uses its own `Update` (`Registrar.EveryFrame`).
- No server-side cleanup a scenario can yield to from `finally`: server registrations are released by a recovery step.
- No log access: this plugin reads `LogOutput.log` itself and cannot learn which file BepInEx actually opened.
- No way to keep a run's session open for a command outside the game, and no boot run on the dedicated server.
