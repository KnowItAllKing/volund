# Releasing Volund

These are manual steps for the maintainer. For a newly verified game build that needs no new Volund version, follow the “also verified” rule in [the compatibility history](compatibility.md).

1. Set `VolundRefs` to the target build's reference directory. Run `scripts/volund-check.sh`. If dependencies or fingerprints moved, follow the [game update runbook](volund-update-runbook.md) to review the changes and update the baseline.
2. Bump the release version in `Directory.Build.props`, `src/Volund/PluginIdentity.cs` and `thunderstore/manifest.json`. Keep the contract major separate. Write a changelog entry headed `## <version> (Valheim <game version>)`.
3. Add the release row to both compatibility tables before tagging. Record Unity and the BepInEx pack from the verified environment. Mark superseded rows as kept for older game versions.
4. Run the following from the repository root and inspect both archives and the generated release notes.

   ```sh
   dotnet test Volund.slnx -c Release
   scripts/package.sh
   ```

   The release guard scans every DLL staged for either archive and rejects P/Invoke declarations. The archiver checks that every DLL it writes has the bytes the guard inspected.

   The IL name scan catches accidental uses of known APIs. It cannot establish what a determined author could do with `Expression.Compile`, function pointers, Reflection.Emit or reflection composed at runtime. In Volund, `GameStaticField.Get` uses `Expression.Compile` to cache a getter for a registry-verified static field read on repeated ticks.

   Packaging extracts the matching changelog entry using the game version in the checker report. To regenerate the supplied icon, run `python3 thunderstore/generate.py` on Linux with librsvg 2 and Cairo installed.

5. Commit and push the reviewed release changes to the repository. With the release commit checked out, substitute the actual versions below and run the commands by hand.

   ```sh
   v=0.6.0
   game=1.0.32
   git tag -a "v$v" -m "Volund $v (Valheim $game)"
   git push origin "v$v"
   gh release create "v$v" "dist/Volund-$v.zip" "dist/Volund.Testing-$v.zip" \
     --repo https://github.com/KnowItAllKing/volund --verify-tag --title "Volund $v (Valheim $game)" --notes-file dist/RELEASE_NOTES.md
   ```

6. Upload `dist/Volund-<version>.zip` to Thunderstore. The separate testing kit stays on the [GitHub Release](https://github.com/KnowItAllKing/volund/releases) for mod developers.

## Before the next release

- Run once with only BepInEx and Volund on a client and on a dedicated server. Load a world on the client and allow the server to start its world before anyone joins. Keep each process's `body.location-asset-holder resolved at` log line and the final JSON entry. A line naming `first world probe` or `first location inspection` confirms the deferred path ran. If it says `plugin start`, record that the deferred path is still unobserved on that process. Another plugin can cause the runtime to resolve the assembly before Volund starts. Check that the final entry reads `ok` and the report includes the assembly’s module ID.
- A location type still missing at the first world probe or location inspection stays missing for the session. Revisit retries if the client or server gate shows the game loading the assembly later.
- The compiler includes some internal self-check members in `Volund.xml`. Defer filtering the shipped XML until the release build can check that it preserves public and protected documentation and its cross-references.
- Run the offline checker against the dedicated server as well as the client. On Valheim 1.0.32 the server's `health.rpcdamage` body differs from the client baseline both at Volund 0.6.0 and on this branch. Review that difference and exercise owner-routed damage on the server. A server-specific fingerprint would distinguish a new server change from the known client/server difference. With only the client baseline, a later change could be mistaken for the known difference.
