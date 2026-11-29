#!/usr/bin/env python3
"""Check every tracked file for private identifiers before publishing."""

from __future__ import annotations

import ipaddress
import re
import subprocess
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
# Encoded so this scanner can check its own source.
PRIVATE_TERMS = tuple(bytes.fromhex(value).decode() for value in (
    "7269636b68", "7269636b617069", "7269636b76", "77696e74657374",
    "35396974", "6f7263686573747261", "e7b8bde68c87e68fae", "e5b7a5e9a0ad",
    "436c61756465", "436f646578", "537472617461",
))
EMAIL = re.compile(r"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b")
IP = re.compile(r"(?<![\w.])(?:\d{1,3}\.){3}\d{1,3}(?![\w.])")
HOME = re.compile(r"/(?:home|Users)/[^/\s]+", re.I)
PHONE = re.compile(r"(?<!\d)09\d{8}(?!\d)")
LINE_ID = re.compile(r"\bLINE\s*(?:ID|帳號)\s*[:：=]\s*\S+", re.I)
SECRET = re.compile(r"\b(?:sk-[A-Za-z0-9_-]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|\d{8,11}:[A-Za-z0-9_-]{35})\b")
INTERNAL = re.compile(r"\b3(?:9)1[a-z0-9-]*\b|\bC[123]\b|\bS1\b", re.I)


def violations(path: Path) -> list[str]:
    data = path.read_bytes()
    text = data.decode("utf-8", errors="ignore") if b"\0" not in data else "\n".join(
        value.decode("ascii") for value in re.findall(rb"[\x20-\x7e]{6,}", data)
    )
    found = []
    for number, line in enumerate(text.splitlines(), 1):
        low = line.lower()
        if any(term.lower() in low for term in PRIVATE_TERMS) or INTERNAL.search(line):
            found.append(f"{path.relative_to(ROOT)}:{number}: private identifier")
        if HOME.search(line) or EMAIL.search(line) or PHONE.search(line) or LINE_ID.search(line):
            found.append(f"{path.relative_to(ROOT)}:{number}: personal contact or path")
        if SECRET.search(line):
            found.append(f"{path.relative_to(ROOT)}:{number}: secret pattern")
        for match in IP.finditer(line):
            address = ipaddress.ip_address(match.group())
            if address.packed[0] == 100 or address.is_private and address.packed[0] in (10, 172, 192):
                found.append(f"{path.relative_to(ROOT)}:{number}: private IP address")
    return found


def main() -> int:
    paths = subprocess.check_output(["git", "ls-files", "--cached", "-z"], cwd=ROOT).split(b"\0")
    issues = [issue for raw in paths if raw for issue in violations(ROOT / raw.decode())]
    for issue in issues:
        print(issue)
    print(f"Privacy scan: {len(issues)} finding(s) in {sum(bool(raw) for raw in paths)} tracked file(s).")
    return bool(issues)


if __name__ == "__main__":
    raise SystemExit(main())
