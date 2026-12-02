#!/usr/bin/env bash
# Offline check of Volund's game dependencies (no game is started).
#
#   scripts/volund-check.sh [Managed dir] [--role client|server] [--update-baseline] [--quiet] [--json FILE]
#       Check every registry entry against the game's assemblies (default: configured reference directory, game subdirectory). Writes the JSON report to
#       out/volund-check/report.json unless --json says otherwise. --update-baseline blesses the current method
#       bodies into the selected role's baseline (refused while anything is broken).
#   scripts/volund-check.sh coverage      Build Volund and fail if it reaches the game outside the registry.
#   scripts/volund-check.sh list          Print every registry entry as JSON.
#   scripts/volund-check.sh reach --volund DLL   Print each service's derived registry reach (coverage enforces it).
#
# Exit codes: 0 ok, 1 something moved (or a coverage violation), 2 usage or tool error,
#             3 only method bodies changed (review), 4 placeholder plugin id (release-guard).
# Runbook: docs/volund-update-runbook.md
set -uo pipefail
# A piped core handler ignores a zero limit. Exactly one byte tells Linux to skip the handler.
source "$(dirname "${BASH_SOURCE[0]}")/lib/dotnet-core-limit.sh"
cd "$(dirname "$0")/.."
ROOT="$(pwd)"
TOOL_PROJECT=tools/Volund.Check/Volund.Check.csproj
TOOL_DLL=tools/Volund.Check/bin/Release/net10.0/volund-check.dll

BUILD_LOG="$(mktemp)"
if ! dotnet build "$TOOL_PROJECT" -c Release -v q -nologo >"$BUILD_LOG" 2>&1; then
    cat "$BUILD_LOG" >&2; rm -f "$BUILD_LOG"
    echo "volund-check: building the checker failed" >&2
    exit 2
fi
rm -f "$BUILD_LOG"

case "${1:-}" in
    coverage)
        shift
        if ! dotnet build src/Volund/Volund.csproj -c Debug -v q -nologo >/dev/null 2>&1; then
            dotnet build src/Volund/Volund.csproj -c Debug -v q -nologo >&2
            echo "volund-check: building Volund failed" >&2
            exit 2
        fi
        refs="$(dotnet msbuild src/Volund/Volund.csproj -getProperty:LibDir)"
        exec dotnet "$TOOL_DLL" coverage --assemblies "${refs}game" --server-assemblies "${refs}server" --volund "$ROOT/src/Volund/bin/Debug/Volund.dll" "$@"
        ;;
    list|release-guard|compare-live|reach)
        exec dotnet "$TOOL_DLL" "$@"
        ;;
esac

explicit_dir=""
if [[ $# -gt 0 && "$1" != --* ]]; then explicit_dir=$1; shift; fi
args=("$@")
subdir=game
for ((i=0; i<${#args[@]}; i++)); do
    if [[ ${args[i]} == --role && ${args[i+1]:-} == server ]]; then subdir=server; fi
done
MANAGED=${explicit_dir:-"$(dotnet msbuild src/Volund/Volund.csproj -getProperty:LibDir)$subdir"}
JSON_ARGS=(--json "$ROOT/out/volund-check/report.json")
for a in "$@"; do [ "$a" = "--json" ] && JSON_ARGS=(); done
exec dotnet "$TOOL_DLL" check --assemblies "$MANAGED" "${JSON_ARGS[@]}" "$@"
