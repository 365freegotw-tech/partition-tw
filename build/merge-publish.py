#!/usr/bin/env python3
"""Merge two Windows self-contained publishes, verifying their PE manifests."""
import filecmp
from pathlib import Path
import shutil
import struct
import sys
import xml.etree.ElementTree as ET


def embedded_manifest(file):
    data = file.read_bytes()

    def unpack(fmt, offset):
        return struct.unpack_from("<" + fmt, data, offset)

    pe, = unpack("I", 0x3C)
    if data[:2] != b"MZ" or data[pe:pe + 4] != b"PE\0\0":
        raise ValueError(f"{file.name} is not a PE executable")
    sections, = unpack("H", pe + 6)
    optional_size, = unpack("H", pe + 20)
    optional = pe + 24
    magic, = unpack("H", optional)
    if magic not in (0x10B, 0x20B):
        raise ValueError(f"{file.name} has an invalid PE header")
    resource_rva, resource_size = unpack("II", optional + (112 if magic == 0x20B else 96) + 16)

    def offset_of(rva, size):
        for section in range(sections):
            _, address, raw_size, raw = unpack("IIII", optional + optional_size + section * 40 + 8)
            if address <= rva and rva + size <= address + raw_size and raw + raw_size <= len(data):
                return raw + rva - address
        raise ValueError(f"{file.name} has an unmapped resource")

    base = offset_of(resource_rva, resource_size)

    def entries(relative):
        named, numeric = unpack("HH", base + relative + 12)
        return [unpack("II", base + relative + 16 + i * 8) for i in range(named + numeric)]

    def directory(relative, number):
        value = dict(entries(relative))[number]
        if not value & 0x80000000:
            raise ValueError(f"{file.name} has an invalid resource directory")
        return value & 0x7FFFFFFF

    manifests = directory(directory(0, 24), 1)  # RT_MANIFEST, CREATEPROCESS_MANIFEST_RESOURCE_ID
    for _, address in entries(manifests):
        if address & 0x80000000:
            raise ValueError(f"{file.name} has an invalid resource leaf")
        rva, size = unpack("II", base + address)
        start = offset_of(rva, size)
        yield ET.fromstring(data[start:start + size].rstrip(b"\0"))


def verify(file, level):
    manifests = list(embedded_manifest(file))
    if not manifests:
        raise ValueError(f"{file.name} has no process manifest")
    for manifest in manifests:
        requested = manifest.findall(".//{*}requestedExecutionLevel")
        if len(requested) != 1 or requested[0].attrib != {"level": level, "uiAccess": "false"}:
            raise ValueError(f"{file.name} does not declare {level} / uiAccess=false")
        if level == "requireAdministrator" and not any(
            item.get("name") == "Microsoft.Windows.Common-Controls" and item.get("version") == "6.0.0.0"
            for item in manifest.findall(".//{*}assemblyIdentity")
        ):
            raise ValueError(f"{file.name} is missing Common Controls v6")
    print(f"{file.name}: {level}, uiAccess=false (embedded PE resource)")


def merge(app, worker, output):
    output.mkdir()
    seen = {}
    shared = 0
    for root in (app, worker):
        for source in sorted(root.rglob("*")):
            if not source.is_file():
                continue
            if source.suffix.lower() in (".ps1", ".pdb"):
                raise ValueError(f"Unexpected published file: {source.name}")
            name = source.relative_to(root)
            key = name.as_posix().casefold()
            if key in seen:
                if name != seen[key] or not filecmp.cmp(source, output / name, shallow=False):
                    raise ValueError(f"Publish collision: {name}")
                shared += 1
                continue
            seen[key] = name
            destination = output / name
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source, destination)
    verify(output / "PartitionTW.App.exe", "asInvoker")
    verify(output / "PartitionTW.Worker.exe", "requireAdministrator")
    print(f"Publish merge: {len(seen)} files, {shared} shared byte-identical files, 0 conflicts, 0 .ps1, 0 .pdb")


if __name__ == "__main__":
    merge(*map(Path, sys.argv[1:]))
