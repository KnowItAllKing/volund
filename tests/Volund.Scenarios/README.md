# Volund in-game scenarios

The bench this README names is the maintainers' own and is not published; "Running the in-game scenarios" in [CONTRIBUTING.md](../../CONTRIBUTING.md) says what a setup of your own must do.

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
- A row that needs something the harness does not offer is registered with `Explicit(name, missing, body)`, and logs
  what it needs. The bench runs it when it is named exactly, or when the selector names its own group: a prefix of its
  name that reaches at least its group, such as `volund.server.channel` for `volund.server.channel.vanilla-peer`
  (harness `TestRegistry.cs:144-152`). It never runs on `all` or on a shorter prefix such as `volund.server`. A group
  run therefore starts every explicit row of the group, and each such row must stand on its own there.
- A row that joins a server without Volund (`server.clock.vanilla`, `credit.vanilla-server`) runs against
  `bench.toml`'s server flavour `peer`: BepInEx, the bench's preloader and its harness, no plugin of this project. The
  manifest pairs it with the `lib` client (`[server] pairs`), and the run is
  `game-test-server.sh <row> --flavour peer`. That server runs neither Volund nor this plugin, so such a scenario asks
  it only the harness's own queries. It is not an unmodified game: the harness is there, patching the game's clock
  writers to observe them and answering its queries. Each such row starts with `VolundFreeServer.Require`, which asks
  the server's harness (`info`) for its plugin under test and skips the row unless it is none, so broad selections on
  the usual servers and in single player skip it.
- A row that needs a client without Volund (`server.channel.vanilla-peer`, half 1) stays `Explicit`: the bench's test
  client always runs this plugin, which needs Volund, and the plugin under test, and a run has one client. The row's
  other half, a client announcing another protocol version, is its own explicit row,
  `server.channel.protocol-mismatch`, which needs a second protocol build and is not run. Neither can pass on this
  bench, so both skip at their first line however they are selected, a `volund.server.channel` group run included;
  their checks are kept, unregistered, for a run that has the second client or build.
- A row that puts a Volund service into an outage (`Volund.TestOutages`, client or host only) is registered with
  `WithTestOutages(name, body)`: an ordinary scenario in a game started with `--volund-test-outages`, explicit-only
  (naming the argument) otherwise. The bench passes the argument when the flavour's `test_args` name it; `bench.toml`
  does not yet.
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
| `HeldDeath` | The local player's death with the respawn held (a `Game.FindSpawnPoint` prefix), so the server reads ID 0 for the connection until `Release`; the scope removes the hold, the death's ragdoll, tombstone and pin, and restores skills. |
| `Observe` | Game state read the game's way: world time, role, server or client. |
| `ServerQuery` | `Registrar.Query` gives a typed query: the handler fills a `ServerAnswer`; `Ask` gives a `ServerReply` whose typed reads fail the scenario on a missing value. In single player the host is the server and the handler runs in-process, so one scenario serves both modes. |
| `ServerFixtures` | A registration made on the server for a scenario (`Hold`, then `Release`). Anything left is released before the next scenario and listed in the recovery's actions. |
| `Registrar.EveryFrame` | A watcher from the plugin's load, outside any scenario: for what happens before a scenario can run (a server before its first client). It installs no patch: a group's game patches are installed by the scenario (or server fixture) that reads them and removed when it ends. |
| `LogCapture`, `LogFile` | Log lines while a scenario runs; for earlier ones, the log file BepInEx opened for this process as the harness names it (`HarnessMode.LogFile`, `LogOutput.log.1` when another process took `LogOutput.log`). |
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
harness and its preloader) and the packaged Release plugin (it deploys this checkout's Debug build). It now has a
dedicated server boot run (`scripts/server.sh boot`, `state/boot.json`) and a test argument that keeps the session open
(`--bench-test-keep-open`); the steps above do not use them yet.

## Notes for scenario authors

Facts the later groups rest on, checked in the harness's source and the game's decompiled code (Valheim 1.0.32). The
harness's files are named as in its own source tree.

**The harness** (its contract is `docs/project/harness-api.md` and `harness-members.md` in its own tree)

- Before each scenario the harness recovers the session, then resets the player (`TestEnvironment`): this plugin's
  recovery steps, a respawn if dead, god, ghost and debug fly off, inventory, food and every status effect cleared,
  creatures within 60 m of the player destroyed, the player healed to its food-less maximum and taken home. World
  time, global keys and anything on the server are **not** reset.
- Every session sets `SpawnSystem.m_nospawn = true`: no natural spawns.
- The reset locks the time of day at mid-morning (day fraction 0.375); spawning, rejoining and a world switch lock it
  too. At 0.375 no bed accepts a sleep and, in single player, the game's own sleep decision cannot start a skip; a
  direct `EnvMan.SkipToMorning` call still can. World time keeps running. The dedicated server's harness does not lock it.
- `TestContext.SetTimeOfDay` and `ReleaseTimeOfDay` lock (refreshing the game's day, afternoon, night and sleep flags at
  once) and unlock it; a non-finite fraction throws. `SetWorldTime` sets world time on the local host only, with the
  `settime` query's range check: it throws on a client of a server, with no hosted world, and on a time the clock
  refuses. `WorldTime` reads it (NaN before a world). The harness never rewinds world time.
- `TestContext.RunConsoleCommand` runs a command in this process and returns its lines; it throws when the command did
  not run or reported a failure (a cheat without cheats, a command the server decides). A handler's own refusal without
  the game's error line comes back as output.
- `TestContext.SetWorldKey` sets or clears a world key where the world keeps it and restores it after the scenario; a key
  a plugin owns goes through its owner (`Hooks.SetWorldKeyOwner`, the `worldKeyOwners` hook).
- `TestContext.SpawnPrefab` instantiates and nothing more: track the object with `FixtureScenery.Track` (or use
  `Creatures.Spawn`).
- `TestContext.WaitUntil` checks once per frame against real time and records a failure on timeout; `TestContext.Wait`
  counts scaled game time.
- A scenario stopped by a failure, an exception, its time limit or a lost connection has its iterators disposed,
  innermost first: `using` and `finally` run, but cannot yield. Undo on the server through `ServerFixtures`, which the
  recovery clears.
- `TimeObservations` records, from the harness's load on every role, each call of the game's clock writers (`load`,
  `load-old`, `join`, `net`, `set`, `skip-step`), with the clock in its outermost prefix and innermost postfix, a world
  generation and a cursor (`Seq`), and each `SkipToMorning` call as a skip plan (its target after every postfix). The
  buffers keep 256 records per kind and plan ids restart with each world: find a new record by `Seq` and the current
  generation, never by count or id. Consecutive `net` (and `skip-step`) calls merge into one record.
- On the dedicated server, `settime <seconds>` refuses a non-finite or unusable time; `sleep_state` answers the sleep and
  skip state and the last skip's `lastSkip...` keys: the plan's own record (`lastSkipId`, `lastSkipPlanTarget`,
  `lastSkipPlanRan`) and a sample of EnvMan's skip state taken on a later frame than the call (`lastSkipTarget`,
  `lastSkipStarted`, `lastSkipSampleFrame`). `zdo_value` reads `bool`, `int`, `long`, `zdoid` and `bytes` (presence,
  length, SHA-256, and the bytes as hex up to 256).
- `AutoLoader.Rejoin` logs out, waits for the menu, joins again and relocks the time of day. `AutoLoader.SwitchWorld`
  (single player) logs out and loads the manifest's second test world (`[names] second_world`, none declared yet).

**The game**

- World time is `ZNet.m_netTime`. A dedicated server advances it only while a player is connected; a client always
  does (`ZNet.UpdateNetTime`, `ZNet.cs:1283-1296`). The server sends `NetTime` to ready peers every two seconds
  (`ZNet.SendPeriodicData`, `ZNet.cs:1553-1563`, `1595-1604`) and the client overwrites its time with it (`RPC_NetTime`, `ZNet.cs:1606-1609`).
- `EnvMan.IsNight` and `IsAfternoon` come from the smoothed day fraction (`EnvMan.cs:390-395`, `1107-1125`), which
  follows world time slowly (`EnvMan.cs:353-361`) unless the time of day is locked. The harness's mid-morning lock
  (0.375) is neither afternoon nor night, so on a host it keeps a bed sleep from starting; a scenario that sleeps locks
  the time of day elsewhere (or unlocks it) first. On a dedicated server nothing is locked.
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

- No hook for a scenario plugin's own per-frame work on the dedicated server, or for state before the first client
  joins: this plugin uses its own `Update` (`Registrar.EveryFrame`).
- No server-side cleanup a scenario can yield to from `finally`: server registrations are released by a recovery step.
- `RunConsoleCommand` and the world-time helpers belong to a scenario's context, on a client or host: a server fixture
  runs the game's console and writes world time itself.
- No listen host, no failed world load, and no second process within a run: `clock.ready`'s listen-host and failed-load
  parts and `holds.local.unload-ending` stay explicit-only.
