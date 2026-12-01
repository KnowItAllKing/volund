#!/usr/bin/env bash
# Offline check of Volund's game dependencies (no game is started).
#
#   scripts/volund-check.sh [Managed dir] [--update-baseline] [--quiet] [--json FILE]
#       Check every registry entry against the game's assemblies (default: configured reference directory, game subdirectory). Writes the JSON report to
#       out/volund-check/report.json unless --json says otherwise. --update-baseline blesses the current method
#       bodies into src/Volund/Registry/baseline.json (refused while anything is broken).
#   scripts/volund-check.sh coverage      Build Volund and fail if it reaches the game outside the registry.
#   scripts/volund-check.sh list          Print every registry entry as JSON.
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
        exec dotnet "$TOOL_DLL" coverage --volund "$ROOT/src/Volund/bin/Debug/Volund.dll" "$@"
        ;;
    list|release-guard)
        exec dotnet "$TOOL_DLL" "$@"
        ;;
esac

MANAGED="$(dotnet msbuild src/Volund/Volund.csproj -getProperty:LibDir)game"
if [ $# -gt 0 ] && [ "${1#--}" = "$1" ]; then MANAGED="$1"; shift; fi
JSON_ARGS=(--json "$ROOT/out/volund-check/report.json")
for a in "$@"; do [ "$a" = "--json" ] && JSON_ARGS=(); done
exec dotnet "$TOOL_DLL" check --assemblies "$MANAGED" --baseline "$ROOT/src/Volund/Registry/baseline.json" "${JSON_ARGS[@]}" "$@"
