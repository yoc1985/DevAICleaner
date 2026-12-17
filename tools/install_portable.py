"""Install a verified Desktop/Mcp distribution without running or registering it."""

import argparse
import ctypes
from ctypes import wintypes
import hashlib
import os
from pathlib import Path
import re
import secrets
import stat
import sys
from types import SimpleNamespace
import zipfile


class InstallError(Exception):
    """The operation could not be safely performed."""


STAGE_NAME = re.compile(r"di[0-9a-f]{6}", re.IGNORECASE | re.ASCII)
INVALID_ATTRIBUTES = 0xFFFFFFFF
ERROR_FILE_NOT_FOUND = 2
DRIVE_FIXED = 3


class WindowsPaths:
    """Check literal ordinary DOS paths before touching installation data."""

    def __init__(self):
        kernel = ctypes.WinDLL("kernel32.dll", use_last_error=True)
        text, buffer, dword = wintypes.LPCWSTR, wintypes.LPWSTR, wintypes.DWORD
        self.drive_type = self.bind(kernel.GetDriveTypeW, wintypes.UINT, text)
        self.dos_device = self.bind(kernel.QueryDosDeviceW, dword, text, buffer, dword)
        self.volume_info = self.bind(
            kernel.GetVolumeInformationW, wintypes.BOOL,
            text, buffer, dword, wintypes.LPDWORD, wintypes.LPDWORD, wintypes.LPDWORD,
            buffer, dword,
        )
        self.file_attributes = self.bind(kernel.GetFileAttributesW, dword, text)

    @staticmethod
    def bind(function, result, *parameters):
        function.argtypes = parameters
        function.restype = result
        return function

    @staticmethod
    def parse(raw):
        if not re.match(r"[A-Za-z]:[\\/]", raw) or ("/" in raw and "\\" in raw):
            raise InstallError(f"Expected an ordinary absolute drive path: {raw!r}")
        parts = raw[3:].replace("/", "\\").split("\\")
        # Inspect the raw spelling before Path can discard syntax such as ".".
        if any(part in ("", ".", "..") or os.path.isreserved(part) for part in parts):
            raise InstallError(f"Ambiguous or reserved Windows path: {raw!r}")
        return Path(raw[0].upper() + raw[1:])

    def require_fixed_ntfs(self, directory):
        drive = directory.drive
        root = drive + "\\"
        target = ctypes.create_unicode_buffer(32768)
        if self.drive_type(root) != DRIVE_FIXED:
            raise InstallError(f"Not a local fixed drive: {root}")
        # Exclude SUBST and other redirected DOS devices, even if reported as fixed.
        if not self.dos_device(drive, target, len(target)):
            raise ctypes.WinError()
        if not re.fullmatch(r"\\Device\\HarddiskVolume[0-9]+", target.value):
            raise InstallError(f"Not an ordinary local volume mapping: {root}")
        filesystem = ctypes.create_unicode_buffer(32)
        if not self.volume_info(root, None, 0, None, None, None, filesystem, len(filesystem)):
            raise ctypes.WinError()
        if filesystem.value != "NTFS":
            raise InstallError(f"Unsupported filesystem on {root}: {filesystem.value!r}")

    def attributes(self, path, *, allow_missing=False):
        result = self.file_attributes(str(path))
        if result != INVALID_ATTRIBUTES:
            return result
        code = ctypes.get_last_error()
        if allow_missing and code == ERROR_FILE_NOT_FOUND:
            return None
        raise InstallError(f"Cannot inspect {str(path)!r}: {ctypes.WinError(code)}")

    def require_kind(self, path, *, directory):
        attributes = self.attributes(path)
        forbidden = stat.FILE_ATTRIBUTE_REPARSE_POINT | stat.FILE_ATTRIBUTE_DEVICE
        if (attributes & forbidden or
                bool(attributes & stat.FILE_ATTRIBUTE_DIRECTORY) != directory):
            raise InstallError(f"Not an ordinary {'directory' if directory else 'file'}: {path}")
        if not directory:
            info = path.lstat()
            if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
                raise InstallError(f"Not an unaliased regular file: {path}")

    def require_existing(self, path, *, directory):
        self.require_fixed_ntfs(path)
        # Inspect every prefix before touching its children or resolving aliases.
        for parent in reversed(path.parents):
            self.require_kind(parent, directory=True)
        self.require_kind(path, directory=directory)
        canonical = os.path.realpath(path, strict=True)
        if canonical[0].upper() + canonical[1:] != str(path):
            raise InstallError(f"Path does not use its exact long name: {path}")

    def require_fresh(self, path):
        if STAGE_NAME.fullmatch(path.name):
            raise InstallError("Destination name is reserved for portable-install staging")
        if self.attributes(path, allow_missing=True) is not None:
            raise InstallError(f"Destination already exists: {path}")


def load_verifier():
    # Execute only the trusted adjacent Python source, never an ambient module,
    # a cached bytecode file or a path supplied by the ZIP or caller.
    path = Path(__file__).absolute().with_name("verify_distribution.py")
    namespace = {"__name__": "_portable_distribution_verifier", "__file__": str(path)}
    exec(compile(path.read_bytes(), str(path), "exec"), namespace)
    return SimpleNamespace(**namespace)


def load_installed_verifier():
    path = Path(__file__).absolute().with_name("verify_installation.py")
    namespace = {"__name__": "_portable_installed_verifier", "__file__": str(path)}
    exec(compile(path.read_bytes(), str(path), "exec"), namespace)
    verify = namespace.get("verify_installed_copy")
    if not callable(verify):
        raise InstallError("Adjacent verify_installation.py has no usable verifier")
    # Check the verifier's transitive source dependencies before publishing.
    # These trusted sources must stay stable; the verifier uses its own loaders.
    namespace["trusted_uninstaller"]().trusted_installer().load_verifier()
    return verify


def require_runtime_inventory():
    from contextlib import redirect_stdout
    from io import StringIO

    # As in load_verifier, execute the fixed trusted adjacent source only.
    path = Path(__file__).absolute().with_name("check_portable_runtimes.py")
    namespace = {"__name__": "_portable_runtime_checker", "__file__": str(path)}
    exec(compile(path.read_bytes(), str(path), "exec"), namespace)
    checker = SimpleNamespace(**namespace)
    try:
        try:
            inventory = checker.read_inventory(sys.stdin)
        except (OSError, ValueError, AttributeError) as error:
            raise InstallError(f"Could not read runtime inventory from stdin: {error}") from None
        roots = checker.parse_inventory(inventory)
    except checker.InvalidInventory as error:
        raise InstallError(f"Invalid runtime inventory: {error}") from None

    # Reuse MR104's verdict and diagnostics without adding to installer stdout.
    summary = StringIO()
    with redirect_stdout(summary):
        status = checker.report(roots)
    if status != 0:
        details = "; ".join(summary.getvalue().splitlines())
        raise InstallError(f"Runtime inventory does not meet the prerequisites: {details}")


def copy_member(archive, member, output, length, chunk_size):
    if member.file_size != length:
        raise InstallError(f"ZIP member length changed before copy: {member.filename}")
    with archive.open(member, "r") as source, output.open("xb") as target:
        remaining = length
        while remaining:
            data = source.read(min(chunk_size, remaining))
            if not data or len(data) > remaining:
                raise InstallError(f"ZIP member length mismatch during copy: {member.filename}")
            if target.write(data) != len(data):
                raise InstallError(f"Incomplete staged write: {member.filename}")
            remaining -= len(data)
        if source.read(1):
            raise InstallError(f"ZIP member exceeds its verified length: {member.filename}")


def fill_stage(stage, zipped, verifier, raw, records):
    for folder in ("Desktop", "Mcp"):
        (stage / folder).mkdir()
    members = verifier.index_members(zipped)
    for name in verifier.PAYLOAD_PATHS:
        copy_member(zipped, members[name], stage / name, records[name][0], verifier.CHUNK_SIZE)
    name = verifier.MANIFEST_NAME
    copy_member(zipped, members[name], stage / name, len(raw), verifier.CHUNK_SIZE)


def check_stage(paths, stage, verifier, raw, records):
    root_names = {"Desktop", "Mcp", verifier.MANIFEST_NAME}
    paths.require_kind(stage, directory=True)
    if {entry.name for entry in stage.iterdir()} != root_names:
        raise InstallError("Unexpected staged root inventory")
    for folder in ("Desktop", "Mcp"):
        directory = stage / folder
        paths.require_kind(directory, directory=True)
        expected = {name.split("/")[1] for name in records if name.startswith(folder + "/")}
        if {entry.name for entry in directory.iterdir()} != expected:
            raise InstallError(f"Unexpected staged inventory in {folder}")

    manifest = stage / verifier.MANIFEST_NAME
    paths.require_kind(manifest, directory=False)
    with manifest.open("rb") as stream:
        if stream.read(len(raw) + 1) != raw:
            raise InstallError("Staged manifest differs from the trusted external inventory")
    for name, (length, expected_digest) in records.items():
        file = stage / name
        paths.require_kind(file, directory=False)
        digest = hashlib.sha256()
        remaining = length
        with file.open("rb") as stream:
            while remaining:
                chunk = stream.read(min(verifier.CHUNK_SIZE, remaining))
                if not chunk:
                    break
                digest.update(chunk)
                remaining -= len(chunk)
            if remaining or stream.read(1):
                raise InstallError(f"Staged file length mismatch: {name}")
        if digest.hexdigest().upper() != expected_digest:
            raise InstallError(f"Staged file SHA256 mismatch: {name}")


def install(args):
    if os.name != "nt" or sys.version_info < (3, 13):
        raise InstallError("Portable installation requires Python 3.13+ on Windows")
    if not (sys.flags.isolated and sys.flags.no_site and sys.flags.dont_write_bytecode):
        raise InstallError("Run Python with -I -S -B")

    paths = WindowsPaths()
    archive_path, manifest_path, destination = map(
        paths.parse, (args.archive, args.manifest, args.destination),
    )
    paths.require_existing(destination.parent, directory=True)
    paths.require_fresh(destination)
    paths.require_existing(archive_path, directory=False)
    paths.require_existing(manifest_path, directory=False)
    verifier = load_verifier()
    if verifier.REVISION.fullmatch(args.revision) is None:
        raise InstallError("Revision must be a full lowercase Git SHA (40 hex characters)")
    raw, records = verifier.read_inventory(manifest_path, args.revision)
    verifier.verify(archive_path, manifest_path, args.revision)

    # An 8.3-compatible basename has no distinct DOS short name. The entire
    # reserved pattern is disjoint from destinations, including case variants.
    stage = destination.with_name("di" + secrets.token_hex(3))
    try:
        stage.mkdir(mode=0o700)  # Exclusive creation; no ambient temp roots.
    except FileExistsError:
        raise InstallError("Staging name already exists; no installation attempted") from None
    except KeyboardInterrupt:
        raise InstallError(f"Interrupted during stage creation. Inspect staging path: {stage}") from None

    try:
        with zipfile.ZipFile(archive_path, "r") as zipped:
            fill_stage(stage, zipped, verifier, raw, records)
        if verifier.read_inventory(manifest_path, args.revision)[0] != raw:
            raise InstallError("Trusted external inventory changed")
        check_stage(paths, stage, verifier, raw, records)
        # On Windows rename never replaces an existing target. Both locations
        # are siblings on the same admitted volume; there is no copy fallback.
        os.rename(stage, destination)
    except (Exception, KeyboardInterrupt) as error:
        # No recursive removal or pathname-based guessing about ownership on
        # failure. The operator can inspect the disclosed private stage.
        reason = "Interrupted" if isinstance(error, KeyboardInterrupt) else str(error)
        raise InstallError(f"{reason}. Inspect staging path (if present): {stage}") from None


class InstallArgumentParser(argparse.ArgumentParser):
    def error(self, message):
        # Keep legacy usage in errors; advertise the optional checks in --help.
        self.runtime_option.help = argparse.SUPPRESS
        self.verify_option.help = argparse.SUPPRESS
        super().error(message)


def main():
    parser = InstallArgumentParser(
        prog="python -I -S -B tools/install_portable.py",
        description="Install the verified Desktop/Mcp ZIP into a new Windows directory.",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog="""\
Use stable, private local inputs and an existing destination parent
controlled exclusively by the operator throughout installation and verification.
Supply exact absolute drive paths on fixed local NTFS; names di followed by
six hex digits are reserved for staging.
Keep the installer, its adjacent verifier and its optional adjacent runtime
checker trusted. Supply a separately trusted external MR40 inventory and
independently known revision. The embedded manifest does not establish trust
or provenance. Installation does not run or register either application or
replace MR40/MR93. On failure, inspect any reported private staging directory
before removing it.

PowerShell example with the optional gate ($dotnet is the absolute path to the
trusted Windows host matching the payload architecture; use UTF-8 for stdin):

  $inventory = & $dotnet --list-runtimes
  if ($LASTEXITCODE -ne 0) { throw 'dotnet --list-runtimes failed' }
  $savedEncoding = $OutputEncoding
  try {
      $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
      $inventory | python -I -S -B tools/install_portable.py --require-runtime-inventory `
          --archive $zip --manifest $manifest --revision $revision --destination $destination
  } finally { $OutputEncoding = $savedEncoding }

The gate requires stable .NET Runtime and Windows Desktop Runtime 10.0.x
entries in the same reported shared root. Without the option, stdin is not
read. Listing does not prove availability on disk, architecture, provenance,
or launch readiness.

Add --verify-installed (alone or with the runtime gate) to check the published
copy with the same external manifest and revision. Keep verify_installation.py
and uninstall_portable.py beside install_portable.py and verify_distribution.py
in the trusted tools directory outside the installation. Use exact long paths
with uppercase drive letters and backslashes for the destination and manifest.
Only a successful final check prints INSTALLED_COPY_VERIFIED (exit 0).
INSTALLED_BUT_UNVERIFIED (exit 1) means the copy was left in place but not
verified: do not launch it; inspect it with verify_installation.py. A match does
not prove launch readiness, architecture or origin.""",
        allow_abbrev=False,
    )
    parser.add_argument("--archive", required=True, help="delivered ZIP path")
    parser.add_argument("--manifest", required=True, help="separately trusted external inventory path")
    parser.add_argument("--revision", required=True, metavar="SHA", help="full lowercase Git SHA")
    parser.add_argument("--destination", required=True, help="fresh direct child of an existing parent")
    parser.runtime_option = parser.add_argument(
        "--require-runtime-inventory", action="store_true",
        help="before installing, require both prerequisites in a UTF-8 runtime inventory on stdin",
    )
    parser.verify_option = parser.add_argument(
        "--verify-installed", action="store_true",
        help="after publishing, verify the installed copy without launching or removing it",
    )
    args = parser.parse_args()
    try:
        if args.require_runtime_inventory:
            require_runtime_inventory()
        if args.verify_installed:
            verify = load_installed_verifier()
        install(args)
    except (Exception, KeyboardInterrupt) as error:
        reason = "Interrupted" if isinstance(error, KeyboardInterrupt) else str(error)
        print(f"REJECTED: {reason}", file=sys.stderr)
        return 1

    if not args.verify_installed:
        print("INSTALLED")
        return 0

    try:
        verify(SimpleNamespace(install_root=args.destination, manifest=args.manifest,
                               revision=args.revision))
    except (Exception, KeyboardInterrupt) as error:
        reason = "Interrupted" if isinstance(error, KeyboardInterrupt) else str(error)
        print(
            f"INSTALLED_BUT_UNVERIFIED: {args.destination}: {reason}. "
            "Do not launch Desktop or MCP. Inspect with python -I -S -B tools/verify_installation.py "
            "using the same destination (--install-root), manifest and revision.",
            file=sys.stderr,
        )
        return 1
    print("INSTALLED_COPY_VERIFIED")
    return 0


if __name__ == "__main__":
    sys.exit(main())
