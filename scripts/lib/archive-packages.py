"""Archive the staged files, checking each DLL against the bytes inspected by the release guard."""
import hashlib
import json
import sys
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

ZIP_EPOCH = (1980, 1, 1, 0, 0, 0)

root = Path(sys.argv[1])
version = sys.argv[2]
scanned = json.loads((root / "scanned.json").read_text(encoding="utf-8"))
for folder, name in (("plugin", "Volund"), ("kit", "Volund.Testing")):
    stage = root / folder
    with ZipFile(root / f"{name}-{version}.zip", "w") as archive:
        for path in sorted(stage.rglob("*")):
            if path.is_file():
                data = path.read_bytes()
                if path.suffix.lower() == ".dll":
                    key = path.relative_to(root).as_posix()
                    if scanned.pop(key, None) != hashlib.sha256(data).hexdigest().upper():
                        sys.exit(f"Unscanned or changed DLL: {key}")
                entry = ZipInfo.from_file(path, path.relative_to(stage))
                entry.date_time = ZIP_EPOCH
                archive.writestr(entry, data, compress_type=ZIP_DEFLATED)

if scanned:
    sys.exit(f"Scanned DLLs missing from the archives: {', '.join(scanned)}")
