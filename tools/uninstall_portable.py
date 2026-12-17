#!/usr/bin/env python3
"""Preview or permanently remove one independently verified MR99 installation."""

import argparse
import contextlib
import ctypes
from ctypes import wintypes as w
import os
from pathlib import Path
import re
import stat
import sys
from types import SimpleNamespace


class Refusal(Exception):
    """The exact operation could not be established or completed."""


# Windows SDK: fileapi.h, minwinbase.h, winbase.h, winnt.h and winerror.h.
INVALID_HANDLE = ctypes.c_void_p(-1).value
READ_ATTRIBUTES = 0x80
READ_DATA_OR_LIST_DIRECTORY = 1
DELETE = 0x10000
SHARE_READ = 1
OPEN_EXISTING = 3
OPEN_NO_FOLLOW = 0x02000000 | 0x00200000  # BACKUP_SEMANTICS | OPEN_REPARSE_POINT
FILE_BASIC, FILE_STANDARD, FILE_STREAM, FILE_ID = 0, 1, 7, 18
FILE_FULL_DIRECTORY, FILE_FULL_DIRECTORY_RESTART, FILE_DISPOSITION_EX = 14, 15, 21
DELETE_LINK = 1 | 2  # FILE_DISPOSITION_FLAG_DELETE | POSIX_SEMANTICS
CHECK_IMAGE_SECTION = 4
NO_MORE_FILES, HANDLE_EOF = 18, 38
DOS_NAME, NT_NAME = 0, 2
UNORDINARY = stat.FILE_ATTRIBUTE_REPARSE_POINT | stat.FILE_ATTRIBUTE_DEVICE
ORDINARY_TARGET = (
    stat.FILE_ATTRIBUTE_DIRECTORY | stat.FILE_ATTRIBUTE_NORMAL | stat.FILE_ATTRIBUTE_ARCHIVE
)


class BasicInfo(ctypes.Structure):
    _fields_ = [("created", ctypes.c_int64), ("accessed", ctypes.c_int64),
                ("written", ctypes.c_int64), ("changed", ctypes.c_int64), ("attributes", w.DWORD)]


class StandardInfo(ctypes.Structure):
    _fields_ = [("allocation", ctypes.c_int64), ("size", ctypes.c_int64), ("links", w.DWORD),
                ("pending", ctypes.c_ubyte), ("directory", ctypes.c_ubyte)]


class FileId(ctypes.Structure):
    _fields_ = [("volume", ctypes.c_uint64), ("file", ctypes.c_ubyte * 16)]


class Windows:
    def __init__(self, installer):
        self.paths = installer.WindowsPaths()
        kernel = ctypes.WinDLL("kernel32.dll", use_last_error=True)
        handle, dword, pointer = w.HANDLE, w.DWORD, ctypes.c_void_p
        bind = self.paths.bind
        self.open_file = bind(kernel.CreateFileW, handle, w.LPCWSTR, dword, dword,
                              pointer, dword, dword, handle)
        self.close_file = bind(kernel.CloseHandle, w.BOOL, handle)
        self.get_info = bind(kernel.GetFileInformationByHandleEx, w.BOOL, handle, ctypes.c_int,
                             pointer, dword)
        self.set_info = bind(kernel.SetFileInformationByHandle, w.BOOL, handle, ctypes.c_int,
                             pointer, dword)
        self.final_name = bind(kernel.GetFinalPathNameByHandleW, dword, handle, w.LPWSTR, dword, dword)
        self.read_file = bind(kernel.ReadFile, w.BOOL, handle, pointer, dword, w.LPDWORD, pointer)
        self.console_mode = bind(kernel.GetConsoleMode, w.BOOL, handle, w.LPDWORD)

    def device(self, path):
        self.paths.require_fixed_ntfs(path)
        name = ctypes.create_unicode_buffer(32768)
        if not self.paths.dos_device(path.drive, name, len(name)):
            raise ctypes.WinError()
        if not re.fullmatch(r"\\Device\\HarddiskVolume[0-9]+", name.value):
            raise Refusal(f"Volume mapping is not ordinary: {path.drive}")
        return name.value

    def name(self, handle, kind):
        name = ctypes.create_unicode_buffer(32768)
        count = self.final_name(handle, name, len(name), kind)
        if not 0 < count < len(name):
            raise Refusal("Cannot determine the full normalized name of an open object")
        return name.value

    def info(self, handle, kind, value):
        if not self.get_info(handle, kind, ctypes.byref(value), ctypes.sizeof(value)):
            raise ctypes.WinError()
        return value

    def interactive(self):
        import msvcrt

        # A TTY-like stream alone is not proof of a real Windows console.
        for stream in (sys.stdin, sys.stdout):
            mode = w.DWORD()
            if not self.console_mode(msvcrt.get_osfhandle(stream.fileno()), ctypes.byref(mode)):
                return False
            if stream is sys.stdin and mode.value & 7 != 7:  # processed, line and echo input
                return False
        return True


class Member:
    """A fixed path bound to one live, no-follow Windows handle."""

    def __init__(self, batch, path, *, directory, target, external=False):
        self.batch, self.path, self.directory = batch, path, directory
        self.target, self.external = target, external
        self.win = batch.win
        # Attribute-only opens do not enforce file sharing. Request list/read
        # access on anchors as well, but never enumerate the outside directories.
        access = READ_ATTRIBUTES | READ_DATA_OR_LIST_DIRECTORY
        if target and batch.commit:
            access |= DELETE
        # Bind every ancestor before opening its child. Do not share writes or deletes.
        self.handle = self.win.open_file(
            str(path), access, SHARE_READ, None, OPEN_EXISTING, OPEN_NO_FOLLOW, None,
        )
        if self.handle == INVALID_HANDLE:
            error = ctypes.get_last_error()
            raise Refusal(f"Cannot bind exact object {path}: {ctypes.WinError(error)}")
        batch.stack.callback(self.close)
        self.initial = self.inspect()

    @property
    def name(self):
        return self.path.name

    def __str__(self):
        return str(self.path)

    def __truediv__(self, name):
        # MR99's verifier gets only paths and handles in the fixed allowlist.
        return self.batch.members[str(self.path / name)]

    def close(self):
        handle, self.handle = self.handle, None
        if handle is not None and not self.win.close_file(handle):
            raise Refusal(f"Cannot confirm handle release for {self.path}: {ctypes.WinError()}")

    def inspect(self):
        handle = self.handle
        basic = self.win.info(handle, FILE_BASIC, BasicInfo())
        standard = self.win.info(handle, FILE_STANDARD, StandardInfo())
        identity = self.win.info(handle, FILE_ID, FileId())
        file_id = bytes(identity.file)
        if (not any(file_id) or basic.attributes & UNORDINARY or standard.pending
                or bool(standard.directory) != self.directory
                or bool(basic.attributes & stat.FILE_ATTRIBUTE_DIRECTORY) != self.directory):
            raise Refusal(f"Not an ordinary object of the expected kind: {self.path}")
        dos = "\\\\?\\" + str(self.path)
        device = self.batch.devices[self.path.drive]
        if (self.win.name(handle, DOS_NAME) != dos
                or self.win.name(handle, NT_NAME).rstrip("\\") !=
                (device + str(self.path)[2:]).rstrip("\\")):
            raise Refusal(f"Path does not use its exact long name on the admitted volume: {self.path}")
        identity_stamp = (identity.volume, file_id, basic.created, basic.attributes)
        if not (self.target or self.external):
            return identity_stamp
        if standard.links != 1 or basic.attributes & ~ORDINARY_TARGET:
            raise Refusal(f"Additional links or unsupported attributes: {self.path}")
        self.require_streams(standard.size)
        # Access time is not evidence of a change; verification itself reads the file.
        return (*identity_stamp, basic.written, basic.changed, standard.size)

    def require_streams(self, size):
        data = ctypes.create_string_buffer(1024)
        if not self.win.get_info(self.handle, FILE_STREAM, data, len(data)):
            error = ctypes.get_last_error()
            if self.directory and error == HANDLE_EOF:
                return
            raise Refusal(f"Cannot verify streams on {self.path}: {ctypes.WinError(error)}")
        # FILE_STREAM_INFO: one final entry for the unnamed data stream only.
        stream = "::$DATA".encode("utf-16-le")
        offset, length, stream_size = (
            int.from_bytes(data.raw[start:end], "little")
            for start, end in ((0, 4), (4, 8), (8, 16))
        )
        if offset or length != len(stream) or data[24:24 + length] != stream or stream_size != size:
            raise Refusal(f"Unexpected data stream inventory on {self.path}")

    def is_file(self):
        return not self.directory

    @contextlib.contextmanager
    def open(self, mode):
        if mode != "rb" or self.directory:
            raise Refusal(f"Invalid verification read: {self.path}")
        yield self

    def read(self, length):
        data, count = ctypes.create_string_buffer(length), w.DWORD()
        if not self.win.read_file(self.handle, data, length, ctypes.byref(count), None):
            raise Refusal(f"Cannot read verified object {self.path}: {ctypes.WinError()}")
        return data[:count.value]

    def iterdir(self):
        # FILE_FULL_DIR_INFO; enumerate only the three installation directories,
        # by handle, never the parent or an unexpected directory.
        data = ctypes.create_string_buffer(8192)
        kind = FILE_FULL_DIRECTORY_RESTART
        seen = set()
        while True:
            ctypes.memset(data, 0, len(data))
            if not self.win.get_info(self.handle, kind, data, len(data)):
                error = ctypes.get_last_error()
                if error == NO_MORE_FILES:
                    return
                raise Refusal(f"Cannot enumerate {self.path}: {ctypes.WinError(error)}")
            position = 0
            while True:
                next_offset = int.from_bytes(data[position:position + 4], "little")
                length = int.from_bytes(data[position + 60:position + 64], "little")
                start = position + 68
                end = start + length
                if (not 0 < length <= 510 or length % 2 or end > len(data)
                        or next_offset and (position + next_offset < end
                                            or position + next_offset + 68 > len(data))):
                    raise Refusal(f"Invalid directory membership evidence: {self.path}")
                name = data[start:end].decode("utf-16-le")
                if name in seen:
                    raise Refusal(f"Duplicate directory membership evidence: {self.path}")
                seen.add(name)
                if name not in (".", ".."):
                    child = self.batch.members.get(str(self.path / name))
                    if (child is None or name != child.name or child.path.parent != self.path
                            or child.handle is None):
                        raise Refusal(f"Unexpected member {name!r} in {self.path}")
                    yield child
                if not next_offset:
                    break
                position += next_offset
            kind = FILE_FULL_DIRECTORY

    def dispose(self):
        flags = w.DWORD(DELETE_LINK | (0 if self.directory else CHECK_IMAGE_SECTION))
        if not self.win.set_info(self.handle, FILE_DISPOSITION_EX, ctypes.byref(flags), ctypes.sizeof(flags)):
            raise Refusal(f"Windows refused handle disposition: {ctypes.WinError()}")
        self.close()


class Batch:
    def __init__(self, win, stack, commit):
        self.win, self.stack, self.commit = win, stack, commit
        self.members, self.devices = {}, {}

    def bind(self, path, *, directory, target=False, external=False):
        name = str(path)
        if name not in self.members:
            if path.drive not in self.devices:
                self.devices[path.drive] = self.win.device(path)
            self.members[name] = Member(self, path, directory=directory, target=target, external=external)
        return self.members[name]

    def bind_parents(self, path):
        for parent in reversed(path.parents):
            self.bind(parent, directory=True)

    def require_kind(self, member, *, directory):
        if member.directory != directory or member.inspect() != member.initial:
            raise Refusal(f"Object changed during verification: {member.path}")

    def verified(self, installer, verifier, root, manifest, revision, targets):
        self.bind_parents(root)
        self.bind_parents(manifest)
        external = self.bind(manifest, directory=False, external=True)
        raw, records = verifier.read_inventory(external, revision)
        for path in reversed(targets):
            self.bind(path, directory=path in (root, root / "Desktop", root / "Mcp"), target=True)
        installer.check_stage(self, self.members[str(root)], verifier, raw, records)
        self.require_mapping()
        stamps = {name: member.inspect() for name, member in self.members.items()}
        if any(stamp != self.members[name].initial for name, stamp in stamps.items()):
            raise Refusal("An object changed during verification")
        if len({stamp[:2] for stamp in stamps.values()}) != len(stamps):
            raise Refusal("Multiple spellings resolve to the same object")
        return raw, stamps

    def require_mapping(self):
        for drive, device in self.devices.items():
            if self.win.device(Path(drive + "\\")) != device:
                raise Refusal(f"Volume mapping changed: {drive}")

    def require_ready(self, member):
        self.require_mapping()
        for parent in reversed(member.path.parents):
            anchor = self.members[str(parent)]
            if anchor.inspect()[:4] != anchor.initial[:4]:
                raise Refusal(f"Ancestor changed: {parent}")
        observed = member.inspect()
        if observed != member.initial and (not member.directory or observed[:4] != member.initial[:4]):
            raise Refusal(f"Object changed before removal: {member.path}")
        if member.directory and next(member.iterdir(), None) is not None:
            raise Refusal(f"Directory is not empty: {member.path}")


def trusted_installer():
    path = Path(__file__).absolute().with_name("install_portable.py")
    namespace = {"__name__": "_portable_installer", "__file__": str(path)}
    exec(compile(path.read_bytes(), str(path), "exec"), namespace)
    return SimpleNamespace(**namespace)


def confirm(win, root, revision):
    if not win.interactive():
        raise Refusal("Confirmation requires an interactive Windows console; no redirected input or output")
    for label, expected in (("install root", str(root)), ("revision", revision)):
        print(f"Type the exact {label} and press Enter (anything else cancels):", flush=True)
        if sys.stdin.readline(len(expected) + 2) != expected + "\n":
            raise Refusal(f"Confirmation cancelled: {label} did not match exactly")


def describe(root, revision, targets):
    print(f"Install root: {root}\nRevision: {revision}")
    print("Permanent removal, not Recycle Bin, in this order:")
    for target in targets:
        print(f"  Target: {target}")
    print("Only the owner may proceed, with both applications closed and the private copy and its "
          "parent stable and exclusively controlled. Leave the installation out of use.")
    print("Preview only unless you request --confirm and personally type the exact root and revision.")


def main():
    parser = argparse.ArgumentParser(
        description="Preview permanent removal of one verified private Windows portable installation.",
        epilog="Run with python -I -S -B. Keep Desktop and MCP closed. Use an independently trusted "
               "external manifest and revision, exact local NTFS paths, and an exclusively controlled "
               "stable installation and parent. No Recycle Bin, registration changes or automatic retry.",
        allow_abbrev=False,
    )
    parser.add_argument("--install-root", required=True, help="exact absolute installation path")
    parser.add_argument("--manifest", required=True, help="exact absolute trusted path outside the installation")
    parser.add_argument("--revision", required=True, help="independently trusted full lowercase Git SHA")
    parser.add_argument(
        "--confirm", action="store_true",
        help="request human confirmation after preview; type the exact root and revision at the console",
    )
    args = parser.parse_args()
    targets = ()
    completed = attempted = 0
    try:
        if os.name != "nt" or sys.version_info < (3, 13):
            raise Refusal("Requires Windows and Python 3.13 or later")
        if not (sys.flags.isolated and sys.flags.no_site and sys.flags.dont_write_bytecode):
            raise Refusal("Run Python with -I -S -B")
        requested, working = Path(args.install_root), Path.cwd()
        if requested in Path(__file__).absolute().parents or requested in (working, *working.parents):
            raise Refusal("Run from outside the installation using trusted tools kept outside it")
        installer = trusted_installer()
        verifier = installer.load_verifier()
        win = Windows(installer)
        root, manifest = map(win.paths.parse, (args.install_root, args.manifest))
        if (args.install_root != str(root) or args.manifest != str(manifest)
                or not (str(root).isprintable() and str(manifest).isprintable())):
            raise Refusal("Use exact printable DOS path spellings")
        if root.parent == Path(root.anchor):
            raise Refusal("The installation must be below an existing private parent, not a drive root")
        if installer.STAGE_NAME.fullmatch(root.name):
            raise Refusal("Portable-install staging names are not uninstall targets")
        if manifest == root or root in manifest.parents:
            raise Refusal("The trusted manifest must be outside the installation")
        if verifier.REVISION.fullmatch(args.revision) is None:
            raise Refusal("Revision must be a full lowercase Git SHA (40 hex characters)")
        targets = (*(root / name for name in (*verifier.PAYLOAD_PATHS, verifier.MANIFEST_NAME)),
                   root / "Desktop", root / "Mcp", root)
        with contextlib.ExitStack() as stack:
            review = Batch(win, stack, False).verified(installer, verifier, root, manifest, args.revision, targets)
        describe(root, args.revision, targets)
        if not args.confirm:
            return 0
        confirm(win, root, args.revision)
        with contextlib.ExitStack() as stack:
            batch = Batch(win, stack, True)
            current = batch.verified(installer, verifier, root, manifest, args.revision, targets)
            if current != review:
                raise Refusal("The reviewed installation, ancestors or external manifest changed")
            for target in targets:
                member = batch.members[str(target)]
                batch.require_ready(member)
                attempted = completed + 1
                member.dispose()
                batch.require_mapping()
                if win.paths.attributes(target, allow_missing=True) is not None:
                    raise Refusal("Removal could not be confirmed at the exact reviewed path")
                completed = attempted
        print("UNINSTALLED")
        return 0
    except (Exception, KeyboardInterrupt) as error:
        reason = "Interrupted" if isinstance(error, KeyboardInterrupt) else str(error)
        if not attempted:
            print(f"Refused; no removal attempted: {reason}", file=sys.stderr)
            return 1
        print(f"Removal stopped; do not retry automatically: {reason}", file=sys.stderr)
        for label, group in (("Removed", targets[:completed]), ("Uncertain", targets[completed:attempted]),
                             ("Not attempted", targets[attempted:])):
            for target in group:
                print(f"  {label}: {target}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
