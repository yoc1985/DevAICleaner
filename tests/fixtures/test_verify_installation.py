"""Offline installed-copy CLI fixtures. Only inert files; leave scratch intact."""

import ctypes
from ctypes import wintypes as w
import os
from pathlib import Path
import runpy
import sys
import unittest
from unittest.mock import Mock, patch
import zipfile


HERE = Path(__file__).resolve().parent
CLI = HERE.parents[1] / "tools" / "verify_installation.py"
MR108 = runpy.run_path(str(HERE / "test_install_portable.py"))
MR94 = MR108["MR94"]
inventory = runpy.run_path(str(HERE / "test_uninstall_portable.py"))["inventory"]
REVISION = MR94["REVISION"]
MANIFEST = MR94["EMBEDDED"]
SCRATCH = None


class VerifyInstallationTests(unittest.TestCase):
    def setUp(self):
        setup = MR108["InstallPortableTests"]()
        # Reuse MR108's distribution and checked installation, not its test suite.
        with patch.dict(setup.setUp.__globals__, SCRATCH=SCRATCH), patch.object(setup, "id", return_value=self.id()):
            setup.setUp()
        self.directory, self.inputs = setup.directory, setup.inputs
        setup.distribution(bom=True)
        stream = MR108["InventoryInput"](b"\xef\xbb\xbf" + MR108["RUNTIME_INVENTORY"])
        with patch.object(sys, "stdin", stream):
            self.assertEqual(setup.install(require_runtimes=True), (0, "INSTALLED\n", ""))
        setup.assert_installed_bytes()
        self.root, self.manifest = setup.destination, setup.manifest

    def run_cli(self, *options, manifest=None, revision=REVISION, cwd=None, help_only=False):
        args = options if help_only else (
            "--install-root", str(self.root),
            "--manifest", str(self.manifest if manifest is None else manifest),
            "--revision", revision, *options,
        )
        self.assertTrue(CLI.is_file(), f"CLI missing: {CLI}")
        native_dll = ctypes.WinDLL
        prohibited = []
        opens = []

        def guarded_dll(name, **kwargs):
            dll = native_dll(name, **kwargs)
            if name.lower() != "kernel32.dll":
                return dll
            create_file = dll.CreateFileW
            create_file.argtypes = [w.LPCWSTR, w.DWORD, w.DWORD, ctypes.c_void_p, w.DWORD, w.DWORD, w.HANDLE]
            create_file.restype = w.HANDLE

            def open_read_only(path, access, share, security, disposition, flags, template):
                opens.append(path)
                # Windows SDK: list/read + attributes only, shared read, existing,
                # backup semantics + open reparse point. No DELETE or write access.
                self.assertEqual(
                    (access, share, security, disposition, flags, template),
                    (0x81, 1, None, 3, 0x02200000, None),
                )
                return create_file(path, access, share, security, disposition, flags, template)

            def unexpected_operation(*args):
                raise AssertionError("unexpected disposition or console access")

            dll.CreateFileW = Mock(side_effect=open_read_only)
            forbidden = [Mock(side_effect=unexpected_operation) for _ in range(2)]
            dll.SetFileInformationByHandle, dll.GetConsoleMode = forbidden
            prohibited.extend(forbidden)
            return dll

        before = inventory(self.directory)
        capture = MR94["VerifyDistributionTests"]().run_cli
        try:
            with (
                patch.dict(capture.__globals__, CLI=CLI),
                patch.object(sys, "stdin", MR108["UntouchableInput"]()),
                patch("builtins.input", side_effect=AssertionError("unexpected input")) as prompt,
                patch.object(zipfile.ZipFile, "__init__", side_effect=AssertionError("unexpected ZIP access")) as zip_open,
                patch.object(ctypes, "WinDLL", side_effect=guarded_dll),
            ):
                result = capture(self.inputs if cwd is None else cwd, *args)
            prompt.assert_not_called()
            zip_open.assert_not_called()
            for operation in prohibited:
                operation.assert_not_called()
        finally:
            self.assertEqual(inventory(self.directory), before, "Verifier changed the fixture inventory")
        self.opens = opens
        return result

    def assert_refused(self, reason, *options, **kwargs):
        code, stdout, stderr = self.run_cli(*options, **kwargs)
        self.assertNotEqual(code, 0)
        self.assertEqual(stdout, "")
        self.assertIn(reason, stderr)

    def test_exact_installed_copy(self):
        self.assertEqual(self.run_cli(), (0, "INSTALLED_COPY_VERIFIED\n", ""))
        expected = {
            self.root, *self.root.parents, self.manifest, *self.manifest.parents,
            *(self.root / name for name in (*MR94["PATHS"], MANIFEST, "Desktop", "Mcp")),
        }
        self.assertCountEqual(self.opens, map(str, expected))

    def test_refuses_same_size_byte_change(self):
        target = self.root / MR94["TARGET"]
        old = target.read_bytes()
        new = MR94["modified_payload"]()[MR94["TARGET"]]
        self.assertNotEqual(old, new)
        self.assertEqual(len(old), len(new))
        target.write_bytes(new)
        self.assert_refused("SHA256 mismatch")

    def test_refuses_extra_member(self):
        (self.root / "Desktop" / "extra.dll").write_bytes(b"Inert extra file\n")
        self.assert_refused("Unexpected member")

    def test_refuses_missing_member(self):
        missing = self.root / "Mcp" / "DevAICleaner.Mcp.exe"
        missing.rename(self.inputs / "Moved Mcp.exe")
        self.assert_refused(f"Cannot bind exact object {missing}: [WinError 2]")

    def test_refuses_internal_manifest_as_authority(self):
        self.assert_refused("manifest must be outside", manifest=self.root / MANIFEST)
        self.assertEqual(self.opens, [])

    def test_refuses_different_embedded_manifest(self):
        (self.root / MANIFEST).write_bytes(self.manifest.read_bytes() + b"\r\n")
        self.assert_refused("manifest differs")

    def test_refuses_wrong_revision(self):
        self.assert_refused("source revision", revision=MR94["OTHER_REVISION"])

    def test_refuses_confirmation_flag(self):
        self.assert_refused("unrecognized arguments: --confirm", "--confirm")
        self.assertEqual(self.opens, [])

    def test_refuses_abbreviated_flag(self):
        self.assert_refused("unrecognized arguments: --rev", "--rev", REVISION)
        self.assertEqual(self.opens, [])

    def test_refuses_staging_root(self):
        self.root = self.root.rename(self.root.with_name("di012abc"))
        self.assert_refused("staging names")
        self.assertEqual(self.opens, [])

    def test_refuses_working_directory_inside_installation(self):
        self.assert_refused("Run from outside the installation", cwd=self.root / "Desktop")
        self.assertEqual(self.opens, [])

    def test_refuses_noncanonical_path(self):
        self.assert_refused("exact printable DOS path spellings", manifest=self.manifest.as_posix())
        self.assertEqual(self.opens, [])

    def test_refuses_additional_hard_link(self):
        os.link(self.root / MR94["TARGET"], self.inputs / "Other name.exe")
        self.assert_refused("Additional links")

    def test_refuses_additional_data_stream(self):
        stream = Path(f"{self.root / MR94['TARGET']}:inert")
        stream.write_bytes(b"Inert named stream\n")
        self.assert_refused("Unexpected data stream inventory")
        self.assertEqual(stream.read_bytes(), b"Inert named stream\n")

    def test_help_is_not_a_verification_result(self):
        code, stdout, stderr = self.run_cli("--help", help_only=True)
        self.assertNotEqual(code, 0)
        self.assertEqual((stdout, self.opens), ("", []))
        for text in ("--install-root", "--manifest", "--revision", "-I -S -B", "trusted", "stable",
                     "closed", "launch", "architecture", "origin"):
            self.assertIn(text, stderr)


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("Pass a new absolute scratch directory under TMPDIR as argv[1].")
    try:
        SCRATCH = MR94["new_scratch"](sys.argv.pop(1))
    except (OSError, KeyError, ValueError) as error:
        raise SystemExit(f"Cannot create private fixture root: {error}") from None
    unittest.main()
