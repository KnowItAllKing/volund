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
