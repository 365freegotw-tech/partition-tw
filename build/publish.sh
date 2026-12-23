#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet_bin="$(command -v dotnet || true)"
if [[ -z "$dotnet_bin" ]]; then dotnet_bin="$HOME/.dotnet/dotnet"; fi
version=0.4.0
mkdir -p publish
stage="$(mktemp -d publish/.partitiontw.XXXXXX)"
trap 'rm -rf "$stage"' EXIT
for project in App Worker; do
  "$dotnet_bin" publish "src/PartitionTW.$project" -c Release -r win-x64 --self-contained true \
    -p:PublishSingleFile=false -p:PublishReadyToRun=false -p:DebugType=None -p:DebugSymbols=false -o "$stage/$project"
done
python3 build/merge-publish.py "$stage/App" "$stage/Worker" "$stage/PartitionTW"
cp README.md README.zh-TW.md LICENSE "$stage/PartitionTW/"
mkdir -p "$stage/PartitionTW/docs"
cp docs/SECURITY-ARCHITECTURE.md "$stage/PartitionTW/docs/"
archive="PartitionTW-$version-win-x64-portable.zip"
python3 - "$stage" "$archive" <<'PYZIP'
from pathlib import Path
import sys
from zipfile import ZipFile, ZIP_DEFLATED

stage = Path(sys.argv[1])
with ZipFile(stage / sys.argv[2], "w", ZIP_DEFLATED) as archive:
    for path in sorted((stage / "PartitionTW").rglob("*")):
        if path.is_file():
            archive.write(path, path.relative_to(stage))
PYZIP
rm -rf publish/PartitionTW
mv "$stage/PartitionTW" publish/PartitionTW
mv -f "$stage/$archive" "publish/$archive"
sha256sum "publish/$archive"
