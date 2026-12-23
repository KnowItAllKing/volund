# Release compatibility

Choose the row for your Valheim version. The [GitHub Release](https://github.com/KnowItAllKing/volund/releases) tagged `v<Volund version>` contains both the plugin and the developer test kit. The matching Thunderstore version contains the plugin.

| Volund | Valheim | Unity | BepInExPack_Valheim | Contract major | Status |
|---|---|---|---|---|---|
| 0.7.5 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Current |
| 0.7.4 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.5 |
| 0.7.3 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.4 |
| 0.7.2 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.3 |
| 0.7.1 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.2 |
| 0.7.0 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.1 |
| 0.6.0 | 1.0.32 | 6000.0.85 | 5.4.2360 | 1 | Superseded by 0.7.0 |

Each row records the game and Unity build verified for that release, the BepInEx pack used to build it and the portable contract major. For 0.6.0, 0.7.0, 0.7.1, 0.7.2, 0.7.3, 0.7.4 and 0.7.5 the offline checker verified Valheim 1.0.32; 0.7.0, 0.7.1, 0.7.2, 0.7.3, 0.7.4 and 0.7.5 also passed the in-game gates on that build. The pack version is the Thunderstore version. Its BepInEx core DLL reports 5.4.23.6.

Published releases are immutable. When a game update moves a binding, publish a new Volund version with a new row. Mark the preceding row “Kept for older game versions” and leave its tag, archives and Thunderstore version available.

If the offline checker passes against a new game build with unchanged bindings and fingerprints, the maintainer may append “also verified” with the game and Unity versions to the existing row. Record the additional verification in a documentation-only release note. Keep the existing tag and archives.

The primary game version lives in `game.version` in [the registry baseline](../src/Volund/Registry/baseline.json). Packaging compares it with the checker report before preparing the release notes. See the [release procedure](releasing.md).
