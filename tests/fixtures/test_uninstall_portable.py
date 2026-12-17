"""Offline CLI tests; create a fresh fixture root and never clean it up."""

import contextlib
import ctypes
from ctypes import wintypes as w
import hashlib
import io
import msvcrt
import os
from pathlib import Path
import runpy
import sys
import unittest
from unittest.mock import Mock, patch


ROOT = Path(__file__).resolve().parents[2]
CLI = ROOT / "tools" / "uninstall_portable.py"
MR94 = runpy.run_path(str(Path(__file__).with_name("test_verify_distribution.py")))
REVISION = MR94["REVISION"]
MANIFEST = MR94["EMBEDDED"]
TARGET = MR94["TARGET"]
SCRATCH = None


def inventory(directory):
    result = {}
    for path in directory.rglob("*"):
        info = path.stat()
        directory_entry = path.is_dir()
        result[path.relative_to(directory).as_posix()] = (
            info.st_ino, None if directory_entry else path.read_bytes(),
            None if directory_entry else info.st_mtime_ns,
        )
    return result


class ConsoleText(io.StringIO):
    def __init__(self, value="", *, before_read=None):
        super().__init__(value)
        self.before_read = before_read

    def fileno(self):
        return 0

    def readline(self, size=-1):
        if self.before_read is not None:
            action, self.before_read = self.before_read, None
            action()
        return super().readline(size)


class UninstallPortableTests(unittest.TestCase):
    def setUp(self):
        self.assertIsNotNone(SCRATCH, "Pass a fresh scratch path as argv[1]")
        self.parent = SCRATCH / self.id().rsplit(".", 1)[-1]
        self.parent.mkdir(mode=0o700)
        self.root = self.parent / "Portable copy"
        self.manifest = self.parent / "trusted inventory.txt"
        self.neighbor = self.parent / "unrelated.txt"
        self.files = MR94["payload"]()
        self.raw = MR94["inventory"](self.files, bom=True, newline=b"\r\n")
        self.root.mkdir(mode=0o700)
        for name in ("Desktop", "Mcp"):
            (self.root / name).mkdir(mode=0o700)
        for name, body in self.files.items():
            (self.root / name).write_bytes(body)
        (self.root / MANIFEST).write_bytes(self.raw)
        self.manifest.write_bytes(self.raw)
        self.neighbor.write_bytes(b"Unrelated inert neighbor\n")

    def assert_valid_fixture(self):
        self.assertEqual(self.root.resolve(strict=True), self.root)
        members = inventory(self.root)
        self.assertEqual(set(members), {*MR94["PATHS"], MANIFEST, "Desktop", "Mcp"})
        self.assertEqual(len(MR94["PATHS"]), 17)
        self.assertEqual(members["Desktop"][1], None)
        self.assertEqual(members["Mcp"][1], None)
        raw = self.manifest.read_bytes()
        self.assertEqual(members[MANIFEST][1], raw)
        rows = ["DesktopMcpPayload: 1", f"SourceRevision: {REVISION}", "Configuration: Release"]
        for name in MR94["PATHS"]:
            file = self.root / name
            body = members[name][1]
            self.assertEqual(body, self.files[name])
            self.assertEqual(file.stat().st_nlink, 1)
            rows.append(f"{len(body)}\t{hashlib.sha256(body).hexdigest().upper()}\t{name}")
        self.assertEqual(raw.decode("utf-8-sig").splitlines(), rows)

    @property
    def targets(self):
        return [self.root / name for name in (*MR94["PATHS"], MANIFEST, "Desktop", "Mcp", "")]

    def accepted_input(self, **kwargs):
        return ConsoleText(f"{self.root}\n{REVISION}\n", **kwargs)

    def run_cli(self, *options, root=None, manifest=None, revision=REVISION, stdin=None, tty=False,
                allow_dispose=0, fail_at=None, reparse=None):
        self.assertTrue(CLI.is_file(), f"CLI missing: {CLI}")
        argv = [str(CLI), "--install-root", str(self.root if root is None else root),
                "--manifest", str(self.manifest if manifest is None else manifest),
                "--revision", revision, *options]
        stdout, stderr = ConsoleText(), io.StringIO()
        if stdin is None:
            stdin = Mock(readline=Mock(side_effect=AssertionError("unexpected terminal input")))
        original_dll = ctypes.WinDLL
        self.dispositions = []
        overreach = []

        def guarded_dll(*args, **kwargs):
            dll = original_dll(*args, **kwargs)
            if args[0].lower() != "kernel32.dll":
                return dll
            final_name = dll.GetFinalPathNameByHandleW
            final_name.argtypes = [w.HANDLE, w.LPWSTR, w.DWORD, w.DWORD]
            final_name.restype = w.DWORD
            set_info = dll.SetFileInformationByHandle
            get_info = dll.GetFileInformationByHandleEx

            def exact_name(handle):
                result = ctypes.create_unicode_buffer(32768)
                self.assertGreater(final_name(handle, result, len(result), 0), 0)
                return result.value

            def disposition(handle, kind, flags, size):
                index = len(self.dispositions)
                actual = exact_name(handle)
                if (kind != 21 or index >= allow_dispose
                        or actual != "\\\\?\\" + str(self.targets[index])):
                    overreach.append((kind, actual))
                    raise AssertionError(f"Unapproved synthetic disposition: {actual}")
                self.dispositions.append(self.targets[index])
                if index == fail_at:
                    ctypes.set_last_error(5)
                    return False
                return set_info(handle, kind, flags, size)

            def inspect(handle, kind, data, size):
                result = get_info(handle, kind, data, size)
                if result and kind == 0 and exact_name(handle) == "\\\\?\\" + str(reparse):
                    attributes = w.DWORD.from_address(ctypes.addressof(data._obj) + 32)
                    attributes.value |= 0x400
                return result

            def console_mode(handle, output):
                if tty:
                    output._obj.value = 7
                return tty

            set_info.argtypes = get_info.argtypes = [w.HANDLE, ctypes.c_int, ctypes.c_void_p, w.DWORD]
            set_info.restype = get_info.restype = w.BOOL
            dll.SetFileInformationByHandle = Mock(side_effect=disposition)
            if reparse is not None:
                dll.GetFileInformationByHandleEx = Mock(side_effect=inspect)
            dll.GetConsoleMode = Mock(side_effect=console_mode)
            return dll

        code = 0
        with (patch.object(sys, "argv", argv), patch.object(sys, "stdin", stdin),
              contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr),
              patch.object(msvcrt, "get_osfhandle", return_value=42),
              patch.object(ctypes, "WinDLL", side_effect=guarded_dll)):
            try:
                runpy.run_path(str(CLI), run_name="__main__")
            except SystemExit as error:
                self.assertIsInstance(error.code, int)
                code = error.code
        self.assertEqual(overreach, [])
        return code, stdout.getvalue(), stderr.getvalue()

    def test_preview_preserves_exact_installation(self):
        self.assert_valid_fixture()
        before = inventory(self.parent)
        try:
            with patch("builtins.input", side_effect=AssertionError("preview requested input")):
                code, stdout, stderr = self.run_cli()
            self.assertEqual((code, stderr), (0, ""))
            self.assertIn(f"Install root: {self.root}\n", stdout)
            self.assertIn(f"Revision: {REVISION}\n", stdout)
            self.assertIn("permanent", stdout.lower())
            self.assertIn("--confirm", stdout)
            self.assertEqual(
                {line.removeprefix("  Target: ") for line in stdout.splitlines()
                 if line.startswith("  Target: ")},
                {str(self.root / name) for name in (*self.files, MANIFEST, "Desktop", "Mcp", "")},
            )
        finally:
            self.assertEqual(inventory(self.parent), before, "preview changed the fixture")

    def assert_refused(self, *options, **kwargs):
        before = inventory(self.parent)
        code, stdout, stderr = self.run_cli(*options, **kwargs)
        self.assertEqual(code, 1, (stdout, stderr))
        self.assertNotIn("UNINSTALLED", stdout.splitlines())
        self.assertIn("no removal attempted", stderr)
        self.assertEqual(self.dispositions, [])
        self.assertEqual(inventory(self.parent), before)
        return stderr

    def test_requires_native_interactive_console_even_with_exact_piped_text(self):
        stdin = self.accepted_input()
        stderr = self.assert_refused("--confirm", stdin=stdin)
        self.assertIn("interactive Windows console", stderr)
        self.assertEqual(stdin.tell(), 0)

    def test_refuses_declined_or_inexact_confirmation(self):
        for text, prompt in (
            ("", "install root"), ("\n", "install root"), ("yes\n", "install root"),
            (f"{self.root} \n{REVISION}\n", "install root"),
            (f"{self.root}\n{REVISION.upper()}\n", "revision"),
            (f"{self.root}\n{REVISION}", "revision"),
        ):
            with self.subTest(text=text):
                stderr = self.assert_refused("--confirm", stdin=ConsoleText(text), tty=True)
                self.assertIn(f"{prompt} did not match exactly", stderr)

    def test_rejects_noncanonical_root_spellings(self):
        for name in (
            self.root.anchor, str(self.root) + ".", str(self.root) + " ",
            str(self.parent) + r"\.\Portable copy", r"\\?\D:\fake",
            str(self.root.with_name("portable copy")), str(self.root) + ":extra",
        ):
            with self.subTest(name=name):
                self.assert_refused(root=name)

    def test_rejects_internal_manifest_and_wrong_revision(self):
        self.assertIn("outside", self.assert_refused(manifest=self.root / MANIFEST))
        self.assert_refused(revision=MR94["OTHER_REVISION"])

    def test_rejects_modified_file_of_same_length(self):
        (self.root / TARGET).write_bytes(MR94["modified_payload"]()[TARGET])
        self.assertIn("SHA256 mismatch", self.assert_refused())

    def test_rejects_modified_embedded_manifest(self):
        (self.root / MANIFEST).write_bytes(self.raw[3:])
        self.assertIn("manifest differs", self.assert_refused())

    def test_rejects_extra_member(self):
        (self.root / "Desktop" / "data.txt").write_bytes(b"Unrelated inert data")
        self.assertIn("Unexpected member", self.assert_refused())

    def test_rejects_missing_member(self):
        missing = self.root / TARGET
        missing.rename(self.parent / "moved.txt")
        self.assertIn(f"Cannot bind exact object {missing}: [WinError 2]", self.assert_refused())

    def test_rejects_multiple_links(self):
        os.link(self.root / TARGET, self.parent / "alias.txt")
        self.assertIn("Additional links", self.assert_refused())

    def assert_rejects_named_stream(self, name):
        stream = str(self.root / name) + ":inert"
        with open(stream, "xb") as file:
            file.write(b"inert alternate stream")
        try:
            self.assertIn("stream inventory", self.assert_refused())
        finally:
            self.assertEqual(Path(stream).read_bytes(), b"inert alternate stream")

    def test_rejects_named_stream_on_file(self):
        self.assert_rejects_named_stream(TARGET)

    def test_rejects_named_stream_on_directory(self):
        self.assert_rejects_named_stream("Desktop")

    def test_refuses_native_reparse_evidence_on_member_or_ancestor(self):
        for path in (self.parent, self.root / "Desktop", self.root / TARGET):
            with self.subTest(path=path):
                self.assertIn("Not an ordinary object", self.assert_refused(reparse=path))

    def test_refuses_same_bytes_replacement_after_review(self):
        payload = self.root / TARGET
        saved = self.parent / "original payload.txt"
        reviewed = inventory(self.parent)
        key = payload.relative_to(self.parent).as_posix()
        expected = {}

        def replace():
            payload.rename(saved)
            payload.write_bytes(self.files[TARGET])
            expected.update(inventory(self.parent))
            self.assertNotEqual(reviewed[key][0], expected[key][0])

        code, stdout, stderr = self.run_cli("--confirm", tty=True, stdin=self.accepted_input(before_read=replace))
        self.assertEqual(code, 1, (stdout, stderr))
        self.assertIn("changed", stderr)
        self.assertEqual(self.dispositions, [])
        self.assertTrue(expected)
        self.assertEqual(inventory(self.parent), expected)

    def test_refuses_membership_change_after_review(self):
        extra = self.root / "arrived.txt"
        before = inventory(self.parent)
        code, stdout, stderr = self.run_cli(
            "--confirm", tty=True, stdin=self.accepted_input(before_read=lambda: extra.write_bytes(b"new")),
        )
        self.assertEqual(code, 1, (stdout, stderr))
        self.assertIn("Unexpected member", stderr)
        self.assertEqual(self.dispositions, [])
        after = inventory(self.parent)
        self.assertEqual(after.pop(f"{self.root.name}/arrived.txt")[1], b"new")
        self.assertEqual(after, before)

    def test_refuses_external_manifest_replacement_after_review(self):
        saved = self.parent / "original inventory.txt"

        def replace():
            self.manifest.rename(saved)
            self.manifest.write_bytes(self.raw)

        before = inventory(self.parent)
        code, stdout, stderr = self.run_cli(
            "--confirm", tty=True, stdin=self.accepted_input(before_read=replace),
        )
        self.assertEqual(code, 1, (stdout, stderr))
        self.assertIn("external manifest changed", stderr)
        self.assertEqual(self.dispositions, [])
        after = inventory(self.parent)
        replacement = after.pop(self.manifest.name)
        self.assertEqual(replacement[1], self.raw)
        self.assertNotEqual(replacement[0], before[self.manifest.name][0])
        before[saved.name] = before.pop(self.manifest.name)
        self.assertEqual(after, before)

    def test_loads_trusted_adjacent_sources_not_working_directory(self):
        for name in ("install_portable.py", "verify_distribution.py"):
            (self.parent / name).write_bytes(b"raise AssertionError('loaded source from CWD')\n")
        before = inventory(self.parent)
        cwd = Path.cwd()
        try:
            os.chdir(self.parent)
            code, stdout, stderr = self.run_cli()
        finally:
            os.chdir(cwd)
        self.assertEqual((code, stderr), (0, ""))
        self.assertIn(str(self.root), stdout)
        self.assertEqual(inventory(self.parent), before)

    def test_only_exact_verified_installation_is_removed(self):
        self.assert_valid_fixture()
        before = inventory(self.parent)
        parent_id = self.parent.stat().st_ino
        code, stdout, stderr = self.run_cli(
            "--confirm", tty=True, stdin=self.accepted_input(), allow_dispose=len(self.targets),
        )
        self.assertEqual((code, stderr), (0, ""))
        self.assertEqual(stdout.splitlines()[-1], "UNINSTALLED")
        self.assertEqual(self.dispositions, self.targets)
        self.assertEqual(self.parent.stat().st_ino, parent_id)
        self.assertFalse(self.root.exists())
        self.assertEqual(inventory(self.parent), {name: before[name] for name in (
            self.manifest.name, self.neighbor.name,
        )})

    def test_stops_on_first_disposition_failure_with_exact_accounting(self):
        before = inventory(self.parent)
        code, stdout, stderr = self.run_cli(
            "--confirm", tty=True, stdin=self.accepted_input(), allow_dispose=2, fail_at=1,
        )
        self.assertEqual(code, 2, (stdout, stderr))
        self.assertNotIn("UNINSTALLED", stdout)
        self.assertEqual(self.dispositions, self.targets[:2])
        self.assertEqual(stderr.splitlines()[1:], [
            f"  Removed: {self.targets[0]}", f"  Uncertain: {self.targets[1]}",
            *(f"  Not attempted: {path}" for path in self.targets[2:]),
        ])
        self.assertIn("do not retry", stderr)
        before.pop(self.targets[0].relative_to(self.parent).as_posix())
        self.assertEqual(inventory(self.parent), before)

    def test_help_names_inputs_and_interactive_trust_boundary(self):
        code, stdout, stderr = self.run_cli("--help")
        self.assertEqual((code, stderr), (0, ""))
        help_text = " ".join(stdout.split())
        for label in ("--install-root", "--manifest", "--revision", "--confirm",
                      "independently trusted", "permanent", "human confirmation"):
            self.assertIn(label, help_text)


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("Pass a new absolute scratch directory under TMPDIR as argv[1].")
    try:
        SCRATCH = MR94["new_scratch"](sys.argv.pop(1))
    except (OSError, KeyError, ValueError) as error:
        raise SystemExit(f"Cannot create private fixture root: {error}") from None
    unittest.main()
