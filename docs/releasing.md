# Releasing Volund

These are manual steps for the maintainer. For a newly verified game build that needs no new Volund version, follow the “also verified” rule in [the compatibility history](compatibility.md).

## Branches

Each planned release has its own branch, `release/<version>`.
- **Where it starts:** cut it from `main`. While the previous release's branch is still unmerged, cut it from that branch instead.
- **What lands on it:** work ruled into that release lands on its branch, never on `main` directly. Candidate work stays on its own branch until it is ruled into a release.
- **When the previous release is cut:** a release branch is never rebased. It takes the previous release in by merging that release's commit. When the previous release was cut after the branch was gated, that merge is the branch's bump (step 2), and step 4's `bump^` is its first parent, the gated branch.
- **What never changes:** `main` and published tags are never rewritten.
- **The old branch:** `next`, the single integration branch used up to 0.7.1, is retired after 0.7.1 and takes no further commits.

1. Set `VolundRefs` to the target build's reference directory. Run `scripts/volund-check.sh` and `scripts/volund-check.sh --role server`. If dependencies or fingerprints moved, follow the [game update runbook](volund-update-runbook.md) to review the changes and update the baseline.
2. Bump the release version in `Directory.Build.props`, `src/Volund/PluginIdentity.cs` and `thunderstore/manifest.json`. Keep the contract major separate. Write a changelog entry headed `## <version> (Valheim <game version>)`.

   Before 1.0, a release that only adds public members raises the patch number; a removal or a change of meaning raises the minor. A mod that uses an added member declares that release as its minimum version.
3. Add the release row to both compatibility tables before tagging. Record Unity and the BepInEx pack from the verified environment. Mark superseded rows as kept for older game versions.
4. Check that the plugin has not moved since the gated drop, then build from an export of the release commit, never inside a checkout: in a checkout the build stamps the commit into the version, and the bytes differ. The version bump lands on the release branch, and the release-candidate drop (step 5) is built this way with the bump commit checked out. The release itself is built the same way with the merge commit on `main` checked out (step 6). An export carries no commit ID, so both builds give the same bytes when their trees are equal. `gated` is the commit of the drop the in-game gates ran on, `bump` the commit that changes the version.

   ```sh
   gated=<gated drop commit>; bump=<version bump commit>
   git diff --quiet "$gated" "$bump^" -- src/Volund src/Volund.Contracts Directory.Build.props \
     || { echo "plugin sources changed after the gated drop"; exit 1; }
   test "$(git diff --name-only "$bump^" "$bump" -- src/Volund src/Volund.Contracts Directory.Build.props | sort | tr '\n' ' ')" = \
     "Directory.Build.props src/Volund/PluginIdentity.cs " \
     || { echo "the version bump changes more of the plugin than its version"; exit 1; }
   git diff --quiet "$bump" HEAD -- src/Volund src/Volund.Contracts Directory.Build.props \
     || { echo "plugin sources changed after the version bump"; exit 1; }
   out=$(mktemp -d); git archive HEAD | tar -x -C "$out"; cd "$out"
   dotnet test Volund.slnx -c Release
   scripts/package.sh
   ```

   Nothing under `src/Volund`, `src/Volund.Contracts` or `Directory.Build.props` may change after the gated drop, comments included: a comment that shifts lines changes the plugin's debug ID and so its bytes. Kit, test, scenario and documentation commits may land. Inspect both archives and the generated release notes.

   The release guard scans every DLL staged for either archive and rejects P/Invoke declarations. The archiver checks that every DLL it writes has the bytes the guard inspected.

   The IL name scan catches accidental uses of known APIs. It cannot establish what a determined author could do with `Expression.Compile`, function pointers, Reflection.Emit or reflection composed at runtime. In Volund, `GameStaticField.Get` uses `Expression.Compile` to cache a getter for a registry-verified static field read on repeated ticks.

   Packaging extracts the matching changelog entry using the game version in the checker report. To regenerate the supplied icon, run `python3 thunderstore/generate.py` on Linux with librsvg 2 and Cairo installed.

   **When the version was already set.** If the release branch's bump was made and the plugin changed after it (a candidate that was not released), make no second bump; that bump stays in the history. The commit with the last plugin change is the gated drop, and its self-check already reads the release version. Run instead:

   ```sh
   gated=<gated drop commit>; v=<release version>
   git show "$gated:Directory.Build.props" | grep -qF "<Version>$v</Version>" \
     && git show "$gated:src/Volund/PluginIdentity.cs" | grep -qF "Version = \"$v\"" \
     || { echo "the gated drop does not carry the release version"; exit 1; }
   git diff --quiet "$gated" HEAD -- src/Volund src/Volund.Contracts Directory.Build.props \
     || { echo "plugin sources changed after the gated drop"; exit 1; }
   ```

   Then build from an export of HEAD as above. HEAD is the release commit, and it takes the bump commit's place in steps 5 and 6. The step 5 reference build becomes a build of an export of the gated drop, and its plugin DLLs must equal the candidate's.

5. Run the in-game gates. Every scenario in [the smallest set](release-gates.md#the-smallest-set-before-release) must pass before the release is tagged.

   **Read every log to its end.** Read the logs of every gate launch, boot and candidate run to their last line, after the process has exited: every process's `LogOutput.log`, client, host and dedicated server, and every restart's. A log copied before its process has exited is not evidence; take it again. Count the lines from the library that start with `[Warning` or `[Error`, and record the count per run in the release record. A line after the run's "quitting" line holds the release. A line before it holds the release unless the run's row expects it (a test outage's own line) and the record names it. A run outside the test bench writes no "quitting" line; there, any such line holds the release unless the record names it as expected and says why.

   The gates run on the gated drop, which carries the previous version unless the version was already set (step 4). The version bump then changes the plugin's bytes, so the proof has two parts. The gate proves the code. The bench's candidate runs load a Debug build of the candidate's commit, so they prove the code at the new version; the shipped `Volund.dll` and `Volund.Contracts.dll` are first loaded by a consumer's run pinned to the candidate drop.
   - **Reference build:** from an export of the gated commit with only the bump commit's `Directory.Build.props` and `src/Volund/PluginIdentity.cs` applied, plus its `thunderstore/manifest.json` and `CHANGELOG.md`, which `scripts/package.sh` checks against the version but which are not built into the DLLs. The release build from step 4 must have exactly its `Volund.dll` and `Volund.Contracts.dll`.
   - **Candidate drop:** cut the build of the bump commit on the release branch as a release-candidate drop; when the version was already set, of the release commit. The reference build's equality already proves that the candidate is the gated code; only the version strings differ. So the candidate runs check only what a version string can change, not the whole gate again. Through the test bench:
     - the dedicated boot and the single-player boot, each with `compare-live` on its report (server, client);
     - `boot.host` with `compare-live` (role host), as step 4 of the self-check gate below asks;
     - the self-check pair (`selfcheck.report`, `selfcheck.creature-hit`), `server.channel.hello` with its group, `server.records.connection-grant` and `server.holds.rebuild-alive`.

     The version is read at run time only by the `BepInPlugin` attribute, `Api.PluginVersion` (a constant, compiled into each consumer), `Api.Version` (the assembly version) and the self-check line and JSON. No save or wire frame carries it: the hello compares the peer protocol version, a separate constant. These runs touch each of those reads. Each consumer then re-pins to the candidate drop and runs a small suite on it; an unreleased consumer checks its kit tests against the candidate's kit instead.
   - Publish nothing until both parts pass.
6. Merge the release branch `release/<version>` into `main` through a pull request, then tag the merge commit. Only the maintainer pushes, opens the pull request and merges it, and writes its title and description. If a draft is wanted, it is the release notes in plain words, with no credit or attribution lines.
   - Before merging, check that `main` has no commit that the release branch lacks except the previous release's merge commit: `git rev-list release/<version>..origin/main` prints at most that one commit, and the release branch contains its second parent.
   - Merge with a merge commit. Never squash or rebase the pull request: the release branch's commits reach `main` as they are.
   - After merging, fetch and check that the merge commit's tree is the candidate's: `git rev-parse origin/main^{tree}` equals `git rev-parse <bump commit>^{tree}`, or `<release commit>^{tree}` when the version was already set.
   - With the merge commit checked out, run step 4's checks and build from an export. Its `Volund.dll` and `Volund.Contracts.dll` must be byte-identical to the candidate drop's and to the reference build.

   Then substitute the actual versions below and run the commands by hand, with the merge commit checked out.

   ```sh
   v=0.6.0
   game=1.0.32
   git tag -a "v$v" -m "Volund $v (Valheim $game)"
   git push origin "v$v"
   gh release create "v$v" "dist/Volund-$v.zip" "dist/Volund.Testing-$v.zip" \
     --repo https://github.com/KnowItAllKing/volund --verify-tag --title "Volund $v (Valheim $game)" --notes-file dist/RELEASE_NOTES.md
   ```

7. Upload `dist/Volund-<version>.zip` to Thunderstore. The separate testing kit stays on the [GitHub Release](https://github.com/KnowItAllKing/volund/releases) for mod developers.

## What CI checks

The CI workflow (`.github/workflows/ci.yml`) downloads only the dedicated server's Managed DLLs, from a pinned depot manifest, and puts that build in both `server/` and `game/`. It builds the solution, runs the tests and `scripts/volund-check.sh coverage`, and requires `scripts/volund-check.sh --role server` to exit 0. That check shows the server build matches `baseline.server.json` and that every server method body that differs from `baseline.json` is a reviewed divergence. Tests that need the client build skip with a reason. The workflow lists them by name and fails if another test skips or a listed one runs. With the client build in `game/`, none skip.

CI never sees the client build. It cannot show that `baseline.json` matches the real client, and its coverage ownership scan reads server code in place of client code. Run steps 1 and 4 above on a machine with both builds before every release. CI does not run `scripts/package.sh`, which refuses unless `game/` holds the client build recorded in `baseline.json`. When you review a new client/server divergence, check for tests that read that method from `game/`. Mark each one's client case with `[ClientBuildFact]` or `[ClientBuildData]` and add its name to the workflow's skip list.

## Before the next release

- Run once with only BepInEx and Volund on a client and on a dedicated server. Load a world on the client and allow the server to start its world before anyone joins. Keep each process's `body.location-asset-holder resolved at` log line and the final JSON entry. A line naming `first world probe` or `first location inspection` confirms the deferred path ran. If it says `plugin start`, record that the deferred path is still unobserved on that process. Another plugin can cause the runtime to resolve the assembly before Volund starts. Check that the final entry reads `ok` and the report includes the assembly’s module ID.
- A location type still missing at the first world probe or location inspection stays missing for the session. Revisit retries if the client or server gate shows the game loading the assembly later.
- The compiler includes some internal self-check members in `Volund.xml`. Defer filtering the shipped XML until the release build can check that it preserves public and protected documentation and its cross-references.
- Review any changed client/server method pair before updating its hashes, reason and date in `baseline.divergence.json`. Verify the Managed directory and both build identities before removing a vanished pair. Refresh each reviewed baseline with `scripts/volund-check.sh --role client --update-baseline` or `scripts/volund-check.sh --role server --update-baseline`. Exercise owner-routed damage on the dedicated server.

### Client and server self-check gate

Run the gate with only BepInEx and the packaged Volund plugin in each profile. The Valheim 1.0.32 client ignores `-savedir` and writes characters, worlds and PlayerPrefs to the active user's profile. Use a test launcher that isolates **both saves and settings**, or a disposable OS user with its own settings and save storage and cloud sync disabled. A second game installation alone still shares the active user's data. If the test environment cannot provide that isolation and a profile containing only BepInEx and Volund, leave this gate pending.

Use the launcher's assigned UDP port pair and a disposable world. The 1.0.32 dedicated server calls its argument parser at startup and applies `-savedir`. Confirm its log says `Setting -savedir to:` followed by the test directory.

1. Start the server through the isolated launcher. Before anyone joins, wait for the game’s `Zonesystem Start` line in `BepInEx/LogOutput.log`. Check the latest `Volund self-check | role dedicated server` line: no deferred, missing, changed or failed entries, and an entry count equal to the `N entries` that `scripts/volund-check.sh --role server` prints for the build being released. The ok, not-applicable and awaiting-scenario counts change as registry entries are added, so read them from the report rather than comparing them with fixed numbers. In `BepInEx/volund-selfcheck.json` confirm `summary.deferred` is 0, every not-applicable entry is an animator parameter with detail `not-applicable (dedicated server)`, and every service in the offline report's `services` list is available.
2. Join through the isolated client launcher with a test character. After spawn, expect the `Volund self-check | role client` line in `BepInEx/LogOutput.log` with zero deferred and no entry missing, changed or in error. The OK and awaiting-scenario counts change whenever a registry entry is added, so do not compare them with a fixed number. Together they must equal the entry count that `scripts/volund-check.sh --role client` prints for the build being released (`N entries` on its summary line, also in `out/volund-check/report.json`). Every entry that check lists as `unverifiable-offline` must be OK or awaiting scenario in the live report. Keep each process's `body.location-asset-holder resolved at` log line, confirm that entry is `ok` in its JSON, and record whether it resolved at startup or at a later probe. Have a creature hit the client-owned test character once. Observe one HP loss and confirm the log has no health hook fault and the report lists `health` as available.
3. In the Volund checkout, set `SERVER` and `CLIENT` to the absolute install paths as seen by the shell. While the client is in the world, compare both reports.

   ```sh
   scripts/volund-check.sh compare-live --report "$SERVER/BepInEx/volund-selfcheck.json"
   scripts/volund-check.sh compare-live --report "$CLIENT/BepInEx/volund-selfcheck.json"
   ```

   Expect exit 0 and `compare-live ok | role dedicated server | 6 module version IDs match` for the server, then the same line with `role client`. Each report's top-level `role` must agree with its log.

4. In the same isolated client profile, host a fresh local world with the test character. After spawn, expect `role host` in the log and JSON. Run the client comparison again while in that world and expect six matching IDs.
