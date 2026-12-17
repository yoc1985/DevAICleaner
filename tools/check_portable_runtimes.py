"""Report Windows portable prerequisites from a supplied .NET runtime inventory."""

import argparse
import re
import sys


CORE = "Microsoft.NETCore.App"
DESKTOP = "Microsoft.WindowsDesktop.App"
MAX_BYTES = 65536

ROW = re.compile(r"([A-Za-z0-9][A-Za-z0-9_.-]*)[ \t]+([^ \t]+)[ \t]+\[(.+)\]")
NUMBER = r"(?:0|[1-9][0-9]*)"
IDENTIFIERS = r"[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*"
VERSION = re.compile(
    rf"(?P<release>{NUMBER}\.{NUMBER}\.{NUMBER})"
    rf"(?:-(?P<prerelease>{IDENTIFIERS}))?(?:\+{IDENTIFIERS})?"
)


class InvalidInventory(Exception):
    """stdin cannot serve as a runtime inventory."""


def read_inventory(stream):
    if stream is None:
        raise InvalidInventory("No stdin is available. Pipe a runtime inventory to the checker.")
    if stream.isatty():
        raise InvalidInventory("Pipe a runtime inventory to stdin; interactive input is not read.")
    data = bytearray()
    while len(data) <= MAX_BYTES:
        block = stream.buffer.read(MAX_BYTES + 1 - len(data))
        if block is None:
            raise InvalidInventory("Could not read the complete inventory from stdin.")
        if not block:
            break
        data.extend(block)
    if len(data) > MAX_BYTES:
        raise InvalidInventory(f"Inventory exceeds the {MAX_BYTES}-byte limit.")
    try:
        return data.decode("utf-8-sig")
    except UnicodeDecodeError:
        raise InvalidInventory("Inventory must be UTF-8.") from None


def shared_root(directory, framework):
    """Compare reported parent paths lexically, without consulting the filesystem."""
    if re.search(r"[\x00-\x1f\x7f-\x9f]", directory):
        return None

    if re.match(r"[A-Za-z]:[/\\]", directory):
        prefix, tail, minimum_parts = directory[:2], directory[3:], 1
    elif directory.startswith(("\\\\", "//")):
        prefix, tail, minimum_parts = "//", directory[2:], 3  # Server/share/framework.
    elif directory.startswith("/"):
        prefix, tail, minimum_parts = "", directory[1:], 1
    else:
        return None

    if prefix:  # Ordinary Windows drive and UNC spelling; a path remains just text.
        if re.search(r'[<>:"|?*]', tail):
            return None
        tail = tail.replace("\\", "/")
    parts = tail.split("/")
    if len(parts) < minimum_parts or parts[-1] != framework:
        return None
    if any(part in {"", ".", ".."} or (prefix and part.endswith((" ", "."))) for part in parts):
        return None
    return prefix, tuple(parts[:-1])


def parse_inventory(text):
    roots = {CORE: set(), DESKTOP: set()}
    has_records = False
    for line_number, line in enumerate(text.replace("\r\n", "\n").split("\n"), 1):
        line = line.strip(" \t")
        if not line:
            continue
        row = ROW.fullmatch(line)
        if row:
            framework, version, directory = row.groups()
            parsed = VERSION.fullmatch(version)
            root = shared_root(directory, framework)
            if parsed and root is not None:
                prerelease = parsed["prerelease"]
                if not prerelease or not any(
                    len(part) > 1 and part.startswith("0") and part.isdigit()
                    for part in prerelease.split(".")
                ):
                    has_records = True
                    if framework in roots and version == parsed["release"] and version.startswith("10.0."):
                        roots[framework].add(root)
                    continue
        raise InvalidInventory(f"Malformed inventory at line {line_number}; expected a --list-runtimes record.")
    if not has_records:
        raise InvalidInventory("Inventory is empty; no runtime records were supplied.")
    return roots


def report(roots):
    core, desktop = roots[CORE], roots[DESKTOP]
    print(f"MCP: listed ({CORE} 10.0.x)" if core else f"MCP: missing {CORE} 10.0.x")
    if core & desktop:
        print(f"Desktop: listed ({CORE} and {DESKTOP} 10.0.x in the same shared root)")
        return 0
    missing = [f"{name} 10.0.x" for name in (CORE, DESKTOP) if not roots[name]]
    if missing:
        print("Desktop: missing " + " and ".join(missing))
    else:
        print("Desktop: required runtimes are listed under different shared roots")
    return 1


def main():
    parser = argparse.ArgumentParser(
        prog="python -I -S -B tools/check_portable_runtimes.py",
        description=f"Check a UTF-8 dotnet --list-runtimes inventory from stdin (up to {MAX_BYTES} bytes).",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog="""\
PowerShell example ($dotnet is the absolute path to the trusted Windows host
matching the payload architecture; use UTF-8 for the pipeline):

  $inventory = & $dotnet --list-runtimes
  if ($LASTEXITCODE -ne 0) { throw 'dotnet --list-runtimes failed' }
  $inventory | python -I -S -B tools/check_portable_runtimes.py

Exit codes: 0 both listed; 1 prerequisites missing or split; 2 invalid input
or usage. MCP needs the stable .NET Runtime 10.0.x. Desktop additionally
needs the stable Windows Desktop Runtime 10.0.x in the same reported
shared root. If missing or split, use the matching, trusted Windows
runtime installation and collect a fresh inventory from one host.

The checker does not open inventory paths or run dotnet or either program.
Listing is not proof of readiness, architecture, provenance, or launch.
See docs/INSTALACION-PORTATIL.md for the complete PowerShell example.""",
    )
    parser.parse_args()
    try:
        roots = parse_inventory(read_inventory(sys.stdin))
    except InvalidInventory as error:
        print(f"Invalid inventory: {error}", file=sys.stderr)
        return 2
    except (OSError, KeyboardInterrupt):
        print("Invalid inventory: could not read the complete inventory from stdin.", file=sys.stderr)
        return 2
    return report(roots)


if __name__ == "__main__":
    sys.exit(main())
