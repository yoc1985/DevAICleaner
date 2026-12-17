"""Verify the delivered Desktop/Mcp ZIP against an independently trusted inventory."""

import argparse
import hashlib
from pathlib import Path
import re
import stat
import sys
import zipfile


MANIFEST_NAME = "build.manifest"
MANIFEST_LIMIT = 16384  # MR40 inventory limit, including any UTF-8 BOM.
CHUNK_SIZE = 64 * 1024
PAYLOAD_PATHS = (
    "Desktop/CommunityToolkit.Mvvm.dll",
    "Desktop/DevAICleaner.Core.dll",
    "Desktop/DevAICleaner.Desktop.deps.json",
    "Desktop/DevAICleaner.Desktop.dll",
    "Desktop/DevAICleaner.Desktop.exe",
    "Desktop/DevAICleaner.Desktop.runtimeconfig.json",
    "Desktop/DevAICleaner.Mcp.Contracts.dll",
    "Desktop/DevAICleaner.Windows.dll",
    "Mcp/DevAICleaner.Mcp.Contracts.dll",
    "Mcp/DevAICleaner.Mcp.deps.json",
    "Mcp/DevAICleaner.Mcp.dll",
    "Mcp/DevAICleaner.Mcp.exe",
    "Mcp/DevAICleaner.Mcp.runtimeconfig.json",
    "Mcp/Microsoft.Extensions.AI.Abstractions.dll",
    "Mcp/Microsoft.Extensions.DependencyInjection.Abstractions.dll",
    "Mcp/Microsoft.Extensions.Logging.Abstractions.dll",
    "Mcp/ModelContextProtocol.Core.dll",
)
ZIP_PATHS = frozenset((*PAYLOAD_PATHS, MANIFEST_NAME))
REVISION = re.compile(r"[0-9a-f]{40}")
ROW = re.compile(r"([1-9][0-9]{0,17})\t([A-F0-9]{64})\t([^\t]+)")
NON_FILE_ATTRIBUTES = 0x08 | 0x10 | 0x40 | 0x400  # Label, directory, device, reparse point.


class VerificationError(Exception):
    """An input does not match the delivery contract."""


def read_inventory(path, revision):
    if not path.is_file():
        raise VerificationError(f"External manifest is not a readable regular file: {str(path)!r}")
    with path.open("rb") as stream:
        raw = stream.read(MANIFEST_LIMIT + 1)
    if len(raw) > MANIFEST_LIMIT:
        raise VerificationError("External manifest exceeds the MR40 size limit")

    # Match the MR40 line reader; don't recognize Unicode separators as line endings.
    lines = re.split(r"\r\n|\r|\n", raw.decode("utf-8-sig"))
    if lines[-1] == "":
        lines.pop()
    if lines[:3] != ["DesktopMcpPayload: 1", f"SourceRevision: {revision}", "Configuration: Release"]:
        raise VerificationError("Wrong manifest version, source revision or Release configuration")
    if len(lines) != 3 + len(PAYLOAD_PATHS):
        raise VerificationError("Wrong number of manifest payload rows")

    records = {}
    for line, expected in zip(lines[3:], PAYLOAD_PATHS):
        match = ROW.fullmatch(line)
        if match is None:
            raise VerificationError(f"Malformed manifest row for {expected}")
        length, digest, name = match.groups()
        if name != expected:
            raise VerificationError(f"Manifest layout or ordinal order mismatch: expected {expected}")
        records[name] = (int(length), digest)
    return raw, records


def index_members(archive):
    members = {}
    for member in archive.infolist():
        name = member.orig_filename
        if name not in ZIP_PATHS or member.filename != name:
            raise VerificationError(f"Unexpected ZIP member path: {name!r}")
        if name in members:
            raise VerificationError(f"Duplicate ZIP member: {name}")
        # A ZIP may have DOS-only attributes or Unix permission bits without
        # a file type. Never accept any explicit nonregular-file marker.
        unix_type = stat.S_IFMT(member.external_attr >> 16)
        if unix_type not in (0, stat.S_IFREG) or member.external_attr & NON_FILE_ATTRIBUTES:
            raise VerificationError(f"ZIP member is not a regular file: {name}")
        if member.compress_type == zipfile.ZIP_STORED and member.file_size != member.compress_size:
            raise VerificationError(f"Inconsistent stored ZIP member length: {name}")
        members[name] = member

    missing = ZIP_PATHS.difference(members)
    if missing:
        raise VerificationError(f"Missing ZIP members: {', '.join(sorted(missing))}")
    return members


def check_payload(archive, member, length, expected_digest):
    if member.file_size != length:
        raise VerificationError(f"Length mismatch: {member.filename}")
    digest = hashlib.sha256()
    seen = 0
    with archive.open(member, "r") as stream:
        while True:
            chunk = stream.read(CHUNK_SIZE)
            if not chunk:
                break
            seen += len(chunk)
            if seen > length:
                break
            digest.update(chunk)
    if seen != length:
        raise VerificationError(f"Length mismatch: {member.filename}")
    if digest.hexdigest().upper() != expected_digest:
        raise VerificationError(f"SHA256 mismatch: {member.filename}")


def verify(archive_path, manifest_path, revision):
    if REVISION.fullmatch(revision) is None:
        raise VerificationError("Revision must be a full lowercase Git SHA (40 hex characters)")
    raw_inventory, records = read_inventory(manifest_path, revision)
    if not archive_path.is_file():
        raise VerificationError(f"Archive is not a readable regular file: {str(archive_path)!r}")
    with zipfile.ZipFile(archive_path, "r") as archive:
        members = index_members(archive)
        embedded = members[MANIFEST_NAME]
        if embedded.file_size != len(raw_inventory):
            raise VerificationError("Embedded manifest differs from the trusted external inventory")
        with archive.open(embedded, "r") as stream:
            if stream.read(len(raw_inventory) + 1) != raw_inventory:
                raise VerificationError("Embedded manifest differs from the trusted external inventory")
        for name, (length, digest) in records.items():
            check_payload(archive, members[name], length, digest)


def main():
    parser = argparse.ArgumentParser(
        description="Verify a Desktop/Mcp distribution ZIP without extracting or running it.",
        epilog=(
            "Use stable inputs, a separately trusted external MR40 inventory, and an "
            "independently known revision. The embedded manifest is not a trust source. "
            "VERIFIED means the delivered layout and bytes match that inventory; it does not "
            "prove provenance, check an installation, or replace MR40 stage validation."
        ),
        allow_abbrev=False,
    )
    parser.add_argument("--archive", required=True, type=Path, help="delivered ZIP path")
    parser.add_argument("--manifest", required=True, type=Path, help="trusted external inventory path")
    parser.add_argument("--revision", required=True, metavar="SHA", help="full lowercase Git SHA")
    args = parser.parse_args()
    try:
        verify(args.archive, args.manifest, args.revision)
    except Exception as error:
        # ZIP readers use different exceptions for malformed input and codec failures.
        print(f"REJECTED: {error}", file=sys.stderr)
        return 1
    print("VERIFIED")
    return 0


if __name__ == "__main__":
    sys.exit(main())
