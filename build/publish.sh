#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet_bin="$(command -v dotnet || true)"
if [[ -z "$dotnet_bin" ]]; then dotnet_bin="$HOME/.dotnet/dotnet"; fi
mkdir -p publish
"$dotnet_bin" publish src/PartitionTW.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=false -o publish/PartitionTW
cp README.md README.zh-TW.md LICENSE publish/PartitionTW/
rm -f publish/PartitionTW-0.2.2-win-x64-portable.zip
if command -v zip >/dev/null 2>&1; then
  (cd publish && zip -qr PartitionTW-0.2.2-win-x64-portable.zip PartitionTW)
else
  python3 - <<'PYZIP'
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED
root = Path('publish/PartitionTW')
with ZipFile('publish/PartitionTW-0.2.2-win-x64-portable.zip', 'w', ZIP_DEFLATED) as archive:
    for path in sorted(root.rglob('*')):
        if path.is_file(): archive.write(path, path.relative_to(root.parent))
PYZIP
fi
sha256sum publish/PartitionTW-0.2.2-win-x64-portable.zip
