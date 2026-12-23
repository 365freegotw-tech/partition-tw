"""Keep partition deletion in the reviewed service only."""
from pathlib import Path
import re

files = [p for p in Path("src").rglob("*") if p.suffix.lower() in {".cs", ".ps1"}]
found = []
for p in files:
    source = p.read_text(encoding="utf-8")
    if re.search(r"(?i)\b(?:Remove-Partition|DeletePartition)\b", source) and p.name != "DeleteService.ps1":
        found.append((str(p), "partition deletion outside DeleteService"))
    if re.search(r"(?i)\bClear-Disk\b", source):
        found.append((str(p), "Clear-Disk"))
service = Path("src/PartitionTW.Worker/Storage/DeleteService.ps1").read_text(encoding="utf-8")
if len(re.findall(r"(?i)\bRemove-Partition\b", service)) != 1:
    found.append(("DeleteService.ps1", "expected one Remove-Partition call"))
if found:
    raise SystemExit(f"Disallowed storage call: {found}")
print(f"Storage call check passed: {len(files)} source files")
