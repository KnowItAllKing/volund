#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/lib/dotnet-core-limit.sh
icon=thunderstore/icon.png
if [[ ! -f "$icon" ]]; then
    echo "Missing $icon (256 × 256 PNG required)." >&2
    exit 1
fi
version=$(dotnet msbuild src/Volund/Volund.csproj -getProperty:Version)
python3 - "$icon" "$version" <<'PY'
import json, struct, sys
from pathlib import Path

header = Path(sys.argv[1]).read_bytes()[:24]
if header[:8] != b'\x89PNG\r\n\x1a\n' or header[12:16] != b'IHDR' or header[16:24] != struct.pack('>II', 256, 256):
    sys.exit('icon.png must be a 256 × 256 PNG')
if json.loads(Path('thunderstore/manifest.json').read_text())['version_number'] != sys.argv[2]:
    sys.exit('Manifest and build versions differ')
PY
for project in src/Volund src/Volund.Testing tools/Volund.Check; do
    dotnet build "$project" -c Release --nologo -v q
done
check=tools/Volund.Check/bin/Release/net10.0/volund-check.dll
plugin=src/Volund/bin/Release
kit=src/Volund.Testing/bin/Release
managed="$(dotnet msbuild src/Volund/Volund.csproj -getProperty:LibDir)game"
dotnet "$check" release-guard --volund "$plugin/Volund.dll" --testing "$kit/Volund.Testing.dll"
dotnet "$check" coverage --volund "$plugin/Volund.dll"
mkdir -p dist
tmp=$(mktemp -d dist/.volund-XXXXXXXX)
trap 'rm -rf -- "$tmp"' EXIT
baseline=src/Volund/Registry/baseline.json
dotnet "$check" check --assemblies "$managed" --baseline "$baseline" --quiet --json "$tmp/check.json"
python3 - "$tmp/check.json" "$baseline" "$version" "$tmp/RELEASE_NOTES.md" <<'PYTHON'
import json, re, sys
from pathlib import Path

report, baseline = (json.loads(Path(path).read_text()) for path in sys.argv[1:3])
if report["game"]["version"] != baseline["game"]["version"]:
    sys.exit("Game version differs from the reviewed baseline")
for entry in report["entries"]:
    body = entry.get("body")
    if body and body["status"] not in ("unchanged", "no-body"):
        sys.exit(f"Unverified fingerprint for {entry['id']}")

game = report["game"]["version"]
heading = f"## {sys.argv[3]} (Valheim {game})"
changelog = Path("CHANGELOG.md").read_text(encoding="utf-8")
entries = re.split(r"(?m)(?=^## )", changelog)
entry = next((section for section in entries if section.splitlines()[:1] == [heading]), None)
if entry is None:
    sys.exit(f"Missing changelog entry: {heading}")
Path(sys.argv[4]).write_text(entry.rstrip() + "\n", encoding="utf-8")
PYTHON
mkdir -p "$tmp/plugin/plugins/Volund" "$tmp/kit"
cp "$icon" thunderstore/manifest.json thunderstore/README.md CHANGELOG.md LICENSE "$tmp/plugin/"
cp "$plugin"/Volund{,.Contracts}.{dll,xml} "$tmp/plugin/plugins/Volund/"
cp "$kit"/Volund.{Contracts,Testing}.{dll,xml} "$tmp/kit/"
cp src/Volund.Testing/README.md LICENSE "$tmp/kit/"
(cd "$tmp/plugin" && python3 -m zipfile -c "../Volund-$version.zip" *)
(cd "$tmp/kit" && python3 -m zipfile -c "../Volund.Testing-$version.zip" *)
mv "$tmp"/*.zip "$tmp/RELEASE_NOTES.md" dist/
