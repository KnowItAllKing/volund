# Contributing

## Comments

Write no comment unless the code cannot be understood without it, and then one sentence, two at most. Prefer a clear name, a constant or a simpler structure. Comments do not restate the code or record history, reasons for a change, plans, reviews or item numbers.

XML documentation (`///`) on the public surface of the library, the contracts, the testing kit and the examples is the API reference and stays.

## Commits

Each commit subject is one short plain line, with no body and no trailer.

## Building and testing

You need the .NET 10 SDK and a reference directory outside the checkout with `game/`, `server/`, `bepinex/` and `jotunn/` subdirectories, as described in the README. Pass it as the `VolundRefs` property, export it as an environment variable, or set it in `Environment.props` (copied from `Environment.props.example`).

```sh
export VolundRefs=/path/to/valheim-references
dotnet build Volund.slnx -c Release
dotnet test Volund.slnx -c Release --no-build
scripts/volund-check.sh coverage
```

The same works per command with `-p:VolundRefs=/path/to/valheim-references`. The in-game scenarios build separately; see `tests/Volund.Scenarios/README.md`.

## Running the in-game scenarios

### What runs where

The unit tests and the testing-kit tests need only the .NET 10 SDK and the reference directory described under "Building and testing". They never start the game.

The in-game scenarios in `tests/Volund.Scenarios` need three more things:

- Valheim at the version in the README's compatibility table, and the Valheim Dedicated Server for the server scenarios.
- A test profile, a folder holding BepInEx, Volund, the scenario plugin and a test harness.
- The harness. The scenario plugin registers its scenarios with it, and the harness runs them and writes the results.

The maintainers run the scenarios on a bench of their own. That bench is not part of this repository and is not published, and without its harness the scenario plugin does not build. This section describes what any setup that runs the scenarios must do, so you can check or build one for your own machine.

### What a bench must guarantee

These hold on every machine.

**A profile of its own.** The test game loads BepInEx, Volund, the scenario plugin and the harness, and nothing else. No mod or config from your own game. Start the game with the loader pointed at the profile's BepInEx folder, so the game's install folder holds only the loader's entry files. Deploy a fresh build into the profile before each run. The dedicated server gets a profile of its own too.
- **The entry files:** before every start, check the loader's entry files in the game folder (the proxy's exact bytes against a recorded digest, and its config enabled), and check again once the loader reports in. A missing or changed proxy makes the game ignore the loader's arguments and start unprotected, and a game update can replace it between the check and the start.
- **The profile's code:** before every start, verify the code in the profile exactly against the list the run deployed, and refuse assemblies of mods that report home under the player's account.
- **The build under test:** the Volund the game loads must be the build under test.
- **File types:** refuse symbolic links, special files and second hard links anywhere the game writes.

**Your saves stay out of reach.** Pass `-savedir` with a folder inside the profile to the client and to the server, and point the engine's persistent data folder into the profile as well.
- Point the process's temporary folder (`TEMP` and `TMP`) into the profile when the process is created.
- Turn cloud saves off for the test game.
- The run creates its own character and world under test names and never loads your real ones.
- These protections must be in force before any plugin loads. If one of them did not apply, stop the game.
- For each process, count nothing of the run until it has confirmed, naming that very process (process id and start time) and its private settings store, that the protections took hold. Otherwise stop that process and fail the run.
- Compare your own saves and settings before and after the run. Detect a change, never repair it: the run never writes to them or restores them by itself.

**Your game settings stay out of reach.** Unity keeps the game's settings, such as window size, graphics and the game's own options, in a per-user store. Give the test game a private store. It may start as a copy of yours, but nothing is written back.
- **Steam's keys:** on Windows the private store also needs Steam's own keys (`Software\Valve\Steam` and its `ActiveProcess`), or the Steam API cannot find the client.
- **Keys opened early:** a key the engine opened before the redirect keeps writing to your real one, which is one reason your own settings are compared after every run.

Where the store lives depends on the system:

| System | Settings store |
| --- | --- |
| Windows | the registry, `HKEY_CURRENT_USER\Software\IronGate\Valheim` |
| Windows build under Proton | the same key in the Wine prefix's registry, kept in the prefix's `user.reg` file |
| Native Linux | `~/.config/unity3d/IronGate/Valheim`, the same folder that holds the default saves |
| macOS | a `.plist` file in `~/Library/Preferences`, named after the app's bundle identifier (Valheim's identifier not checked) |

**A harness the scenario plugin can use.** It loads in every test process, client and dedicated server alike. It must:

- let the scenario plugin register scenarios, server checks and its hooks from its `Awake`, such as recovery and reset steps, server queries and fixture prefabs;
- run the scenarios a selector picks, by exact name, by name prefix such as `volund.credit.`, or `all`. An explicit-only scenario runs only by its exact name or by its own group (its name up to the last dot, with or without the trailing dot), never on `all` or on a shorter prefix;
- give each scenario a time limit and the run a total budget, and end the game from outside when the budget runs out;
- write a results file a script can read, with whether the run completed, each scenario's result and messages, what was registered, and whether Volund loaded.

A run passes only when all of these hold:
- it completed without error;
- at least one scenario ran, and none was left not run;
- every scenario passed;
- every result belongs to this run (its run id, mode and selector);
- Volund loaded;
- nothing touched cloud storage, and the log shows no refused cloud access;
- the loader was confirmed for each process;
- your own saves and settings are unchanged.

The scenario plugin compiles against the game's managed assemblies from the reference directory's `game` folder, the BepInEx core, Volund through a project reference, the harness assembly `Bench.Harness.dll`, and a source file of Volund hooks that the harness provides. Use the original, unpublicized `assembly_valheim.dll`, as the README asks; the project file itself does not check this. `BenchHarnessDir` and `BenchHooksDir` name the folders that hold the last two. The harness assembly is referenced and never copied into the plugin's output. The plugin may use only game members the dedicated server's build also has. To check that, build it once with `VolundRefs` pointing at a layout whose `game` folder holds the server's assemblies. `tests/Volund.Scenarios/README.md` has the build command.

**A dedicated server that the run controls.** Server checks, the scenarios named `volund.server.*`, run on one client joined to a dedicated server. The run:

- starts the server itself, from its own profile, on its own world, headless (`-batchmode -nographics`), with a password and `-public 0`;
- gives it ports of its own. Valheim uses the given UDP port and the next one. The run checks both are free before the start and refuses to share them with a server you play on;
- waits until the server reports its world loaded and its listener open, then starts the client;
- restarts the server on the same world while the client waits, for scenarios that ask for a restart, and lets the client join again;
- for a launch that asks for a throwaway world (`volund.server.records.crash` needs one), starts the server on a new world. The scenario may quit it without saving, and the run reopens that world when the scenario asks;
- counts an intended exit (a restart, or a quit without saving) only with both the server's receipt for it and its own exit status, so a server that crashes after its receipt does not pass;
- backs up any server settings file a scenario edits, restores it afterwards, and refuses to start while a backup is still outstanding;
- at the end, asks the server to save and quit and waits for it to exit.

Two scenarios need a server without Volund. Give it a second server profile with BepInEx and the harness only.

The dedicated server simulates nothing. It loads no `Character` for a creature, because the game creates instances only near the server's reference position, which it pins far outside the world. The game hands each creature to a nearby client to simulate. With one client, that client simulates every creature near it, and the server only relays and stores. One client can show what passes between a server and the client that owns a body. It cannot show ownership moving between clients, a client watching a body it does not own, or a client without Volund. Those scenarios wait for a second client.

**The run stops only what it started.** Record each process the run creates by its process id and start time, and act only on that identity. Never stop a process by name. Your own game or a server you play on may run beside the test. Ask a process to close first, and force the client only after a grace period; never force a server. Run one game per profile at a time, cap the number of test games at once, and allow one fewer while you are playing.

**Small windows, out of your way.** The test client runs windowed and small (for example 1280 by 720) through `-screen-width`, `-screen-height` and `-screen-fullscreen 0`, with a frame cap, and minimized. Unity brings its window to the front at start-up, so a brief focus then is possible. After that, the window is minimized whenever it comes to the front. The harness turns off the game's "reduce background usage" setting, which would cap an unfocused window at 30 frames a second.

**A test world, reset between scenarios.**

**The world:**
- In single player the world is the profile's own: made once, loaded again on every run, and swept near home for what earlier runs left.
- A dedicated server also keeps its world across runs, unless the launch asks for a throwaway world, which is new for that launch only.
- A throwaway world is granted only for a new name with nothing of that name on disk. Its folder is removed only once the server is confirmed gone, and only while it is still the very folder the run made.

**Before each scenario,** the harness recovers the session and resets the player. It:
- runs the scenario plugin's recovery, reset-wait, early-reset and player-reset steps;
- respawns a dead character;
- turns off god mode, ghost mode, debug flying and the no-placement-cost cheat;
- clears forced weather and resets the random event;
- clears inventory, food and status effects;
- removes every non-player character within 60 m, tamed ones included, taking ownership of any it does not own;
- heals the player, zeroes the body's velocity and takes them home;
- waits until the character is ready and takes input.

Natural spawning is off. Every client process locks the time of day at mid-morning; on a client of a dedicated server that governs only its own view and its bed.

**After each scenario:**
- **Put back:** world keys changed through the harness, objects the scenario registered with the harness (removed), and server settings edited through the harness.
- **Not reset:** world time, objects the harness does not track, and keys changed by other means. The scenarios clean up their own server state through recovery steps.

### Per environment

#### WSL beside a Windows game: proven

Every release gate has run this way.

- Build in WSL with the .NET SDK and the reference directory.
- The game and the dedicated server are the Windows builds, started from WSL as Windows processes. The Steam client runs on Windows, logged in. The server is started with `SteamAppId=892970` in its environment.
- Profiles live on the Windows drive, `/mnt/c` from WSL. That drive is mounted over 9P and differs from a Linux file system where a rename meets an open handle. Renaming a folder or file while a handle on it, or on something inside it, is open either fails or leaves both names unresolvable until the handle closes. A no-replace rename onto a free name is not supported, and an ordinary rename silently replaces an existing empty folder. Close every handle before you rename anything there, and check that the target does not exist.
- The settings store is the registry key above. Isolate it per test process.
- Ask Windows, not WSL, which process holds the server's ports, and identify processes by their Windows process id and creation time.

#### A Proxmox container with Proton: piloted successfully, not proven

A Linux container on Proxmox, running the Windows build of Valheim through Proton, has been piloted successfully. It is not proven: no in-game scenario has run there.

**What the pilot set up:**
- an unprivileged Debian 13 container with 8 cores, 8 GB of memory and a 40 GB disk (about 20 GB used);
- the host's GPU shared into the container through its DRM render node, with no passthrough. A Vulkan test rendered with no monitor attached;
- a headless compositor session on a virtual 1280 by 720 output, so the game renders with nobody at a display;
- the full Steam client, signed in;
- the Windows build of the game forced to Proton;
- the Windows build of BepInEx (the pack in the README's compatibility table), loaded through the `winhttp` override. Under Proton the game otherwise loads Wine's own `winhttp.dll` instead of BepInEx's proxy. The pilot set the override once in the Steam client's environment (below). BepInEx's documentation gives it as a per-game Steam launch option instead, `WINEDLLOVERRIDES="winhttp.dll=n,b" %command%`. The loader reported its platform as Windows.

**How the pilot was set up:**
- The container has nesting enabled, because Steam's runtime uses user namespaces.
- Only the DRM render node is shared into the container. The user that runs the game is in the container's `render` group, and `vulkaninfo --summary`, run as that user, is the check.
- The compositor is sway on the wlroots headless backend; gamescope is not packaged for Debian 13. The session sets `WLR_BACKENDS=headless`, `WLR_LIBINPUT_NO_DEVICES=1`, `WLR_RENDERER=gles2`, `WLR_RENDER_DRM_DEVICE` (the render node) and `WLR_HEADLESS_OUTPUTS=1`, and sway's config gives that one output 1280 by 720. Lingering (`loginctl enable-linger`) gives the user a session without a login.
- Steam installs the Windows build on Linux after two of its files are edited, with Steam stopped:
  - `config/config.vdf` maps the game (app 892970) to a Proton tool under `CompatToolMapping`;
  - the app manifest, `steamapps/appmanifest_892970.acf`, carries a platform override with `platform_override_source` set to `windows` and `platform_override_dest` set to `linux`.

  On its next start, Steam fetched Proton, the Steam Linux Runtime and the Windows build with no dialogs.
- The `winhttp=n,b` override was set once, as `WINEDLLOVERRIDES` in the Steam client's environment, and every game the client starts inherits it. No per-game launch option was set; the launch option above is the alternative.
- The game is started with `steam -applaunch 892970`. The menu is up when BepInEx's log prints `Starting music menu`.
- The game's reference assemblies came from that install. The server's came from the Windows dedicated server (app 896660), fetched anonymously with `steamcmd` with the platform forced to Windows.
- Versions that worked: Debian 13, Mesa 25.0.7, sway 1.10.1, Proton Experimental 11.0-20261123b, Steam Linux Runtime 4.0, BepInExPack_Valheim 5.4.2360, .NET SDK 10.

**What it showed:**
- The game reached its main menu.
- Volund built in the container. Its unit and kit tests all passed against the genuine game assemblies, including the ones that skip without them. The offline check passed for both roles.
- Volund loaded in the real client with every service available, and the live self-check report matched the registry.
- At the main menu, one client used about 2.2 GB of memory, 0.9 GB of GPU memory and half a CPU core.

**What the pilot did not run:**
- no in-game scenario, because it had no harness;
- no world. Without the save protections above, starting a game writes a character and world to the account's cloud saves, which is why those protections come first;
- no dedicated server, and no second client;
- Proton was the self-updating Experimental build, not a pinned version.

**The pilot's note:** Steam runs the game for one account on one machine at a time. A test machine apart from the one you play on either interrupts your own session or needs an account of its own. The dedicated server needs no account. (not run here)

**What the scenarios would also need there.** Points marked "(not run here)" have not been run by the maintainers; "(not checked)" means not confirmed against a source.
- Proton keeps a Wine prefix per game in `steamapps/compatdata/892970/pfx`. Without `-savedir`, the game's saves land in the prefix's `drive_c/users/<user>/AppData/LocalLow/IronGate/Valheim`; the user name inside Proton's prefixes is not checked. Pass `-savedir` as on Windows, with a path the game can reach through Wine. (not run here)
- The settings store is the prefix's `HKEY_CURRENT_USER`, kept in its `user.reg`. Your own game shares that prefix, and so its settings. Give the test game a prefix of its own, or isolate the key per process as on Windows. Whether Wine supports the Windows call that redirects `HKEY_CURRENT_USER` for one process is not checked. (not run here)
- The natural server is the native Linux dedicated server, started from its `start_server.sh` and needing glibc 2.29 or newer. Load BepInEx there with the Unix build's start script. Any part of the harness or loader that uses Windows calls, such as registry isolation or process control, needs a Linux counterpart on that server. (not run here)
- With client and server in the same container, the client joins on `127.0.0.1` and the server's port pair, as on Windows. (not run here)
- The scenarios themselves. (not run here)

#### macOS: should work in theory, untested

Nobody has run the scenarios on a Mac. The same markers apply.

- Valheim has a native macOS version, sold on Steam and on the Mac App Store. Use the Steam copy. The harness joins the server over Steam's sockets, and whether the App Store copy can do that is not checked.
- The official server guide gives no macOS save path. Unity's persistent data folder on macOS is under `~/Library/Application Support`. Where Valheim keeps its saves on a Mac, and whether `-savedir` works there, is not checked.
- The settings store is the `.plist` file from the table above. No registry trick applies. One way to isolate it is a separate macOS user account for testing. (not run here)
- BepInEx 5 supports macOS 10.13 and later and starts through `run_bepinex.sh` from its `nix` archive, set to the app's name. BepInEx 5 does not support games built with IL2CPP. Whether Valheim's Mac build uses Mono, and whether BepInEx's loader runs on Apple Silicon, is not checked. (not run here)
- Unity's `-screen-width`, `-screen-height` and `-screen-fullscreen` work on every standalone platform. How to keep the window from taking the focus on macOS is not checked.
- The official server guide covers Windows and Linux dedicated servers and mentions no macOS build. The server scenarios need a Linux or Windows server on another machine or VM that the Mac can reach, and the run must still start and stop that server itself. (not run here)

### What one client cannot run

| Needs | Scenarios |
| --- | --- |
| Single player only | The local rows of each group: `volund.selfcheck.*`, `volund.bodies.*`, `volund.clock.*` except `clock.ready`, `volund.channel.local`, `volund.owner-request.local`, `volund.records.local*`, `volund.latch.local`, `volund.holds.local.*`, `volund.credit.*`, `volund.health.floor.paths`, `volund.health.foreign-throw`, `volund.health.stale-heal`, `volund.health.hit-twice`, `volund.health.lethal-write`, `volund.items.foreign-throw` and `volund.player.*`, except the rows listed further down. The self-check and credit rows also run as a client of a server. |
| The game started with `--volund-test-outages` | `volund.holds.local.outage-restart`, `volund.holds.local.bodies-outage-faulted`, `volund.owner-request.local-outage`, `volund.items.equip-completion-outage`, `volund.health.floor.callbacks`, `volund.credit.outage-unchanged`. They need the argument. A selector picks an explicit-only row only by its exact name or by its own group, never on `all`. |
| A dedicated server and one client | Every `volund.server.*` row. Some restart the server mid-run. `volund.server.records.crash` also needs a throwaway server world and skips on any other. |
| A dedicated server without Volund | `volund.server.clock.vanilla` and `volund.credit.vanilla-server`. Both skip anywhere else. |
| A second client or a second account | The `pair.*` rows of the gate documents (not registered yet), `volund.server.credit.report`, `volund.credit.receive-parity`, `volund.server.channel.vanilla-peer` (a client without Volund) and `volund.server.channel.queue-yield` (a second machine moving a creature). `volund.server.channel.protocol-mismatch` needs a second, test-only Volund build. |
| A listen host | `volund.clock.ready` and `volund.server.records.fail-closed`. The harness never starts a listen host, because hosting opens a lobby under the player's own account. |

Other explicit-only rows wait for harness features, for example `volund.server.records.backup` and `volund.credit.mass-kill`. Each registration names what it is missing, and the row logs it when it runs.
