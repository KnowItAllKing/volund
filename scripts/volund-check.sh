#!/usr/bin/env bash
# Usage: scripts/volund-check.sh [Managed dir] [--role client|server] [--update-baseline] [--quiet] [--json FILE] | coverage | list | reach --volund DLL
set -uo pipefail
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
