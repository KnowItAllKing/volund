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
