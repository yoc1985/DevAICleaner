#!/usr/bin/env python3
"""Verify one installed Windows portable copy without launching or removing it."""

import argparse
import contextlib
import os
from pathlib import Path
import sys
from types import SimpleNamespace


class Refusal(Exception):
    """The installed copy could not be verified."""


class UsageHelp(argparse.Action):
    def __call__(self, parser, namespace, values, option_string=None):
        # Reserve exit 0 and stdout for an actual successful verification.
        parser.print_help(file=sys.stderr)
        parser.exit(2)


def trusted_uninstaller():
    # As in MR101, use fixed adjacent source, not an ambient import, cached
    # bytecode or a caller path. Do not enter the uninstaller's CLI.
    path = Path(__file__).absolute().with_name("uninstall_portable.py")
    namespace = {"__name__": "_portable_uninstaller", "__file__": str(path)}
    exec(compile(path.read_bytes(), str(path), "exec"), namespace)
    return SimpleNamespace(**namespace)


def verify_installed_copy(args):
    if os.name != "nt" or sys.version_info < (3, 13):
        raise Refusal("Requires Windows and Python 3.13 or later")
    if not (sys.flags.isolated and sys.flags.no_site and sys.flags.dont_write_bytecode):
        raise Refusal("Run Python with -I -S -B")

    requested, working = Path(args.install_root), Path.cwd()
    if requested in Path(__file__).absolute().parents or requested in (working, *working.parents):
        raise Refusal("Run from outside the installation using trusted tools kept outside it")

    # Match MR101's input policy; the native path and inventory checks stay
    # in the shared read-only batch.
    uninstaller = trusted_uninstaller()
    installer = uninstaller.trusted_installer()
    verifier = installer.load_verifier()
    win = uninstaller.Windows(installer)
    root, manifest = map(win.paths.parse, (args.install_root, args.manifest))
    if (args.install_root != str(root) or args.manifest != str(manifest)
            or not (str(root).isprintable() and str(manifest).isprintable())):
        raise Refusal("Use exact printable DOS path spellings")
    if root.parent == Path(root.anchor):
        raise Refusal("The installation must be below an existing private parent, not a drive root")
    if installer.STAGE_NAME.fullmatch(root.name):
        raise Refusal("Portable-install staging names are not verification targets")
    if manifest == root or root in manifest.parents:
        raise Refusal("The trusted manifest must be outside the installation")
    if verifier.REVISION.fullmatch(args.revision) is None:
        raise Refusal("Revision must be a full lowercase Git SHA (40 hex characters)")
    targets = (*(root / name for name in (*verifier.PAYLOAD_PATHS, verifier.MANIFEST_NAME)),
               root / "Desktop", root / "Mcp", root)
    with contextlib.ExitStack() as stack:
        uninstaller.Batch(win, stack, False).verified(
            installer, verifier, root, manifest, args.revision, targets,
        )


def main():
    parser = argparse.ArgumentParser(
        description="Read-only verification of the exact installed Windows portable Desktop and MCP copy.",
        epilog="Run with python -I -S -B from outside the installation. Keep Desktop and MCP closed "
               "and the installation, parent and inputs private, stable and under your exclusive control. "
               "Keep trusted tools and an independently trusted manifest outside the installation. "
               "Matching bytes do not prove launch readiness, architecture or origin. "
               "If compromised, restore from an independently trusted source.",
        allow_abbrev=False,
        add_help=False,
    )
    parser.add_argument("-h", "--help", action=UsageHelp, nargs=0, help="show usage; no verification")
    parser.add_argument("--install-root", required=True, help="exact absolute private local NTFS installation path")
    parser.add_argument("--manifest", required=True, help="exact absolute trusted path outside the installation")
    parser.add_argument("--revision", required=True, help="independently trusted full lowercase Git SHA")
    args = parser.parse_args()
    try:
        verify_installed_copy(args)
    except (Exception, KeyboardInterrupt) as error:
        reason = "Interrupted" if isinstance(error, KeyboardInterrupt) else str(error)
        print(f"REJECTED: {reason}", file=sys.stderr)
        return 1
    print("INSTALLED_COPY_VERIFIED")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
