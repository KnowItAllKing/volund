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
refs="$(dotnet msbuild src/Volund/Volund.csproj -getProperty:LibDir)"
dotnet "$check" coverage --assemblies "${refs}game" --server-assemblies "${refs}server" --volund "$plugin/Volund.dll"
mkdir -p dist
tmp=$(mktemp -d dist/.volund-XXXXXXXX)
trap 'rm -rf -- "$tmp"' EXIT
dotnet "$check" check --role client --assemblies "${refs}game" --quiet --json "$tmp/client.json"
dotnet "$check" check --role server --assemblies "${refs}server" --quiet --json "$tmp/server.json"
python3 - "$tmp" "$version" <<'PYTHON'
import json, re, sys
from pathlib import Path

tmp = Path(sys.argv[1])
identities = []
versions = set()
for role, filename in [('client', 'baseline.json'), ('server', 'baseline.server.json')]:
    report = json.loads((tmp / f'{role}.json').read_text())
    baseline = json.loads((Path('src/Volund/Registry') / filename).read_text())
    game = report['game']
    if (not game['version'] or game['version'] != baseline['game']['version']
            or game['assemblies'] != [{k: v for k, v in a.items() if v is not None}
                                      for a in baseline['game']['assemblies']]):
        sys.exit(f"{role} game identity differs from the reviewed baseline")
    versions.add(game['version'])
    identities.extend(["", f"### {role.capitalize()} build {game['version']}", ""])
    for a in game['assemblies']:
        identities.append(f"- {a['name']} MVID {a['mvid']}, SHA-256 {a['sha256']}")
if len(versions) != 1:
    sys.exit("Client and server versions differ")
game = versions.pop()
heading = f"## {sys.argv[2]} (Valheim {game})"
changelog = Path("CHANGELOG.md").read_text(encoding="utf-8")
entries = re.split(r"(?m)(?=^## )", changelog)
entry = next((section for section in entries if section.splitlines()[:1] == [heading]), None)
if entry is None:
    sys.exit(f"Missing changelog entry: {heading}")
(tmp / "RELEASE_NOTES.md").write_text(entry.rstrip() + "\n" + "\n".join(identities) + "\n", encoding="utf-8")
PYTHON
mkdir -p "$tmp/plugin/plugins/Volund" "$tmp/kit"
cp "$icon" thunderstore/manifest.json thunderstore/README.md CHANGELOG.md LICENSE "$tmp/plugin/"
cp "$plugin"/Volund{,.Contracts}.{dll,xml} "$tmp/plugin/plugins/Volund/"
cp "$kit"/Volund.{Contracts,Testing}.{dll,xml} "$tmp/kit/"
cp src/Volund.Testing/README.md LICENSE "$tmp/kit/"
dotnet "$check" release-guard --volund "$tmp/plugin/plugins/Volund/Volund.dll" --testing "$tmp/kit/Volund.Testing.dll" \
    --scan "$tmp" --json "$tmp/scanned.json"
python3 scripts/lib/archive-packages.py "$tmp" "$version"
mv "$tmp"/*.zip "$tmp/RELEASE_NOTES.md" dist/
