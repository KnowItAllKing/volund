# Changelog

## Unreleased

- The startup self-check no longer loads an assembly by name to look for optional location components. It verifies the two types when their game assemblies are loaded and reports missing dependencies at world load.
- The live report records module version IDs without reading game files. Full-assembly type rename hints are available in the offline checker.
- Registry descriptions no longer name a consumer's tests. This wording change does not affect behavior.

## 0.6.0 (Valheim 1.0.32)

First public release, verified offline against Valheim 1.0.32.

- **Player motion and wind:** Cooperating mods can lease local player motion, contribute wind, hold momentum across physics steps, and measure footing on steep surfaces.
- **Bodies, items, and health:** Body services check fixed contacts and arbitrate control over locally owned creatures and loose drops. Item and health APIs support inventory changes, healing, and damage interception.
- **Tooling and examples:** Includes portable movement contracts, a separate off-game testing kit (`Volund.Testing`), buildable example mods, and an offline dependency checker.
