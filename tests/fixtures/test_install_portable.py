"""Offline portable-install CLI tests, with only inert ZIP entries and no child process."""

import contextlib
import ctypes
from ctypes import wintypes
import io
import os
from pathlib import Path
import runpy
import sys
import unittest
from unittest.mock import Mock, patch
import zipfile


ROOT = Path(__file__).resolve().parents[2]
CLI = ROOT / "tools" / "install_portable.py"
MR94 = runpy.run_path(str(Path(__file__).with_name("test_verify_distribution.py")))
REVISION = MR94["REVISION"]
MANIFEST = MR94["EMBEDDED"]
TARGET = MR94["TARGET"]
SCRATCH = None
CORE_RUNTIME = b"Microsoft.NETCore.App 10.0.4 [R:\\fixture\\shared\\Microsoft.NETCore.App]\r\n"
DESKTOP_RUNTIME = (
    b"Microsoft.WindowsDesktop.App 10.0.2 [R:\\fixture\\shared\\Microsoft.WindowsDesktop.App]\r\n"
)
RUNTIME_INVENTORY = CORE_RUNTIME + DESKTOP_RUNTIME


class InventoryInput:
    def __init__(self, data, *, interactive=False):
        self.buffer = io.BytesIO(data)
        self.interactive = interactive

    def isatty(self):
        return self.interactive


class UntouchableInput:
    def __getattribute__(self, name):
        raise AssertionError(f"Unexpected stdin access: {name}")


class InstallPortableTests(unittest.TestCase):
    def setUp(self):
        self.directory = SCRATCH / self.id().rsplit(".", 1)[-1]
        self.directory.mkdir(mode=0o700)
        self.inputs = self.directory / "inputs"
        self.inputs.mkdir(mode=0o700)
        self.destination = self.directory / "Installed Portable"

    def distribution(self, *, changed=False, extra=False, bom=False):
        self.files = MR94["payload"]()
        trusted = MR94["inventory"](self.files, bom=bom, newline=b"\r\n")
        self.manifest = self.inputs / "trusted inventory.txt"
        self.manifest.write_bytes(trusted)
        self.archive = self.inputs / "synthetic release.zip"
        zipped = MR94["modified_payload"]() if changed else self.files
        entries = [*zipped.items(), (MANIFEST, trusted)]
        if extra:
            entries.append(("Desktop/unexpected.dll", b"inert extra text"))
        MR94["write_zip"](self.archive, entries, dos=bom)

    def run_cli(self, *arguments):
        self.assertTrue(CLI.is_file(), f"CLI missing: {CLI}")
        # Use MR94's native-equivalent in-process capture and extraction guards.
        with patch.dict(MR94["VerifyDistributionTests"].run_cli.__globals__, CLI=CLI):
            return MR94["VerifyDistributionTests"]().run_cli(self.inputs, *arguments)

    def install(self, destination=None, *, revision=REVISION, archive=None, manifest=None,
                require_runtimes=False, verify_installed=False):
        return self.run_cli(
            "--archive", str(self.archive if archive is None else archive),
            "--manifest", str(self.manifest if manifest is None else manifest),
            "--revision", revision,
            "--destination", str(self.destination if destination is None else destination),
            *(("--require-runtime-inventory",) if require_runtimes else ()),
            *(("--verify-installed",) if verify_installed else ()),
        )

    def assert_rejection(self, result):
        code, stdout, stderr = result
        self.assertNotEqual(code, 0, (stdout, stderr))
        self.assertEqual(stdout, "")
        self.assertTrue(stderr.strip())
        return stderr

    def assert_no_stage(self, *existing):
        self.assertEqual(set(self.directory.iterdir()), {self.inputs, *existing})

    def stage(self):
        stage, = set(self.directory.iterdir()) - {self.inputs, self.destination}
        self.assertTrue(stage.is_dir())
        return stage

    def assert_installed_bytes(self, *neighbors, changed_target=None):
        self.assert_no_stage(self.destination, *neighbors)
        expected = {*self.files, MANIFEST, "Desktop", "Mcp"}
        self.assertEqual(
            {path.relative_to(self.destination).as_posix()
             for path in self.destination.rglob("*")}, expected,
        )
        for name, body in {**self.files, MANIFEST: self.manifest.read_bytes()}.items():
            with self.subTest(name=name):
                if name == TARGET and changed_target is not None:
                    body = changed_target
                self.assertEqual((self.destination / name).read_bytes(), body)

    @contextlib.contextmanager
    def guard_final_verification(self, *, interrupt=False):
        original_dll = ctypes.WinDLL
        opens = []
        disposition_guard = Mock(side_effect=AssertionError("unexpected disposition"))
        console_guard = Mock(side_effect=AssertionError("unexpected console access"))

        def guarded_dll(name, **kwargs):
            dll = original_dll(name, **kwargs)
            if name.lower() != "kernel32.dll":
                return dll
            create_file = dll.CreateFileW
            w = wintypes
            create_file.argtypes = [w.LPCWSTR, w.DWORD, w.DWORD, ctypes.c_void_p, w.DWORD, w.DWORD, w.HANDLE]
            create_file.restype = w.HANDLE

            def open_read_only(path, access, share, security, disposition, flags, template):
                opens.append(path)
                self.assertTrue(self.destination.is_dir(), "verification started before publication")
                # Same read-only access/share/disposition contract as the MR109 fixture.
                self.assertEqual((access, share, security, disposition, flags, template),
                                 (0x81, 1, None, 3, 0x02200000, None))
                if interrupt:
                    raise KeyboardInterrupt
                return create_file(path, access, share, security, disposition, flags, template)

            dll.CreateFileW = open_read_only
            dll.SetFileInformationByHandle = disposition_guard
            dll.GetConsoleMode = console_guard
            return dll

        with (
            patch.object(ctypes, "WinDLL", side_effect=guarded_dll),
            patch("builtins.input", side_effect=AssertionError("unexpected input")) as prompt,
        ):
            yield opens
        disposition_guard.assert_not_called()
        console_guard.assert_not_called()
        prompt.assert_not_called()

    def test_installs_exact_verified_bytes_with_inputs_unchanged(self):
        self.distribution(bom=True)
        self.assertEqual(
            MR94["VerifyDistributionTests"]().verify(self.archive, self.manifest),
            (0, "VERIFIED\n", ""),
        )
        # A same-named CWD module must never substitute for the adjacent verifier.
        (self.inputs / "verify_distribution.py").write_text(
            "raise AssertionError('loaded verifier from CWD')\n", encoding="ascii",
        )
        self.assertEqual(self.install(), (0, "INSTALLED\n", ""))
        self.assert_installed_bytes()

    def test_install_with_runtime_inventory(self):
        self.distribution(bom=True)
        (self.inputs / "check_portable_runtimes.py").write_text(
            "raise AssertionError('loaded runtime checker from CWD')\n", encoding="ascii",
        )
        with patch.object(sys, "stdin", InventoryInput(b"\xef\xbb\xbf" + RUNTIME_INVENTORY)):
            self.assertEqual(self.install(require_runtimes=True), (0, "INSTALLED\n", ""))
        self.assert_installed_bytes()

    def test_verify_installed(self):
        self.distribution(bom=True)
        for sibling in ("verify_installation.py", "uninstall_portable.py"):
            (self.inputs / sibling).write_text(
                "raise AssertionError('loaded source from CWD')\n", encoding="ascii",
            )
        with patch.object(sys, "stdin", UntouchableInput()), self.guard_final_verification() as opens:
            self.assertEqual(self.install(verify_installed=True), (0, "INSTALLED_COPY_VERIFIED\n", ""))
        expected = {
            self.destination, *self.destination.parents, self.manifest, *self.manifest.parents,
            *(self.destination / name for name in (*self.files, MANIFEST, "Desktop", "Mcp")),
        }
        self.assertCountEqual(opens, map(str, expected))
        self.assert_installed_bytes()

    def test_verify_installed_with_runtime_inventory(self):
        self.distribution()
        with patch.object(sys, "stdin", InventoryInput(RUNTIME_INVENTORY)):
            result = self.install(require_runtimes=True, verify_installed=True)
        self.assertEqual(result, (0, "INSTALLED_COPY_VERIFIED\n", ""))
        self.assert_installed_bytes()

    def test_verify_installed_requires_adjacent_sources_before_installing(self):
        self.distribution()
        read_bytes = Path.read_bytes
        for sibling in ("verify_installation.py", "uninstall_portable.py", "verify_distribution.py"):
            adjacent = CLI.with_name(sibling)
            (self.inputs / sibling).write_bytes(b"raise AssertionError('loaded source from CWD')\n")

            def missing_source(path):
                if path == adjacent:
                    raise FileNotFoundError(f"Synthetic missing source: {path.name}")
                return read_bytes(path)

            with (
                self.subTest(sibling=sibling),
                patch.object(Path, "read_bytes", missing_source),
                patch.object(zipfile.ZipFile, "__init__", side_effect=AssertionError("opened ZIP")) as opened,
            ):
                code, stdout, stderr = self.install(verify_installed=True)
                self.assertEqual((code, stdout), (1, ""))
                self.assertEqual(stderr, f"REJECTED: Synthetic missing source: {sibling}\n")
                opened.assert_not_called()
                self.assert_no_stage()

    def test_verify_installed_does_not_verify_a_failed_install(self):
        self.distribution(changed=True)
        with self.guard_final_verification() as opens:
            code, stdout, stderr = self.install(verify_installed=True)
        self.assertEqual((code, stdout, opens), (1, "", []))
        self.assertEqual(stderr, f"REJECTED: SHA256 mismatch: {TARGET}\n")
        self.assert_no_stage()

    def assert_post_publication_refusal(self, result, reason):
        self.assertEqual(result, (
            1, "",
            f"INSTALLED_BUT_UNVERIFIED: {self.destination}: {reason}. "
            "Do not launch Desktop or MCP. Inspect with python -I -S -B tools/verify_installation.py "
            "using the same destination (--install-root), manifest and revision.\n",
        ))

    def test_verify_installed_refuses_a_changed_published_byte_and_leaves_files(self):
        self.distribution()
        neighbor = self.directory / "neighbor.txt"
        neighbor.write_bytes(b"Unrelated inert neighbor\n")
        original_rename = os.rename
        changed = MR94["modified_payload"]()[TARGET]
        published = []

        def change_published_byte(stage, destination):
            original_rename(stage, destination)
            self.assertEqual(destination, self.destination)
            target = destination / TARGET
            self.assertEqual(target.read_bytes(), self.files[TARGET])
            target.write_bytes(changed)
            published.append((destination.stat().st_ino, target.stat().st_ino))

        with (
            patch.object(os, "rename", side_effect=change_published_byte),
            self.guard_final_verification() as opens,
        ):
            result = self.install(verify_installed=True)
        self.assert_post_publication_refusal(result, f"Staged file SHA256 mismatch: {TARGET}")
        self.assertEqual(opens.count(str(self.manifest)), 1, "verification retried or skipped the manifest")
        self.assertEqual(published, [(self.destination.stat().st_ino, (self.destination / TARGET).stat().st_ino)])
        self.assertEqual(neighbor.read_bytes(), b"Unrelated inert neighbor\n")
        self.assert_installed_bytes(neighbor, changed_target=changed)

    def test_verify_installed_reports_interruption_after_publication(self):
        self.distribution()
        with self.guard_final_verification(interrupt=True) as opens:
            result = self.install(verify_installed=True)
        self.assert_post_publication_refusal(result, "Interrupted")
        self.assertEqual(opens, [self.destination.anchor])
        self.assert_installed_bytes()

    def test_verify_installed_does_not_bypass_runtime_inventory_refusal(self):
        self.distribution()
        self.assert_inventory_refusal(InventoryInput(CORE_RUNTIME), "missing Microsoft.WindowsDesktop.App 10.0.x",
                                      verify_installed=True)

    def assert_inventory_refusal(self, stream, reason, *, verify_installed=False):
        with (
            patch.object(sys, "stdin", stream),
            patch.object(zipfile.ZipFile, "__init__", side_effect=AssertionError("opened ZIP")),
        ):
            result = self.install(require_runtimes=True, verify_installed=verify_installed)
        stderr = self.assert_rejection(result)
        self.assertEqual(result[0], 1)
        self.assertTrue(stderr.startswith("REJECTED: "), stderr)
        self.assertIn(reason, stderr)
        self.assert_no_stage()

    def test_runtime_inventory_refuses_missing_or_split_prerequisites(self):
        self.distribution()
        for inventory, reason in (
            (CORE_RUNTIME, "missing Microsoft.WindowsDesktop.App 10.0.x"),
            (DESKTOP_RUNTIME, "MCP: missing Microsoft.NETCore.App 10.0.x"),
            (CORE_RUNTIME + DESKTOP_RUNTIME.replace(b"R:", b"S:"), "different shared roots"),
        ):
            with self.subTest(reason=reason):
                self.assert_inventory_refusal(InventoryInput(inventory), reason)

    def test_runtime_inventory_refuses_empty_missing_or_malformed_input(self):
        self.distribution()
        for stream, reason in (
            (InventoryInput(b""), "Inventory is empty"),
            (None, "No stdin"),
            (InventoryInput(RUNTIME_INVENTORY + b"not a runtime record\r\n"), "Malformed inventory at line 3"),
            (InventoryInput(RUNTIME_INVENTORY + b"\xff"), "Inventory must be UTF-8"),
        ):
            with self.subTest(reason=reason):
                self.assert_inventory_refusal(stream, reason)

    def test_runtime_inventory_never_reads_interactive_input(self):
        self.distribution()
        stream = InventoryInput(RUNTIME_INVENTORY, interactive=True)
        with patch.object(stream.buffer, "read", side_effect=AssertionError("read interactive stdin")) as read:
            self.assert_inventory_refusal(stream, "interactive input is not read")
        read.assert_not_called()

    def test_runtime_inventory_refuses_unreadable_input(self):
        self.distribution()
        stream = InventoryInput(RUNTIME_INVENTORY)
        with patch.object(stream.buffer, "read", side_effect=OSError("synthetic read failure")):
            self.assert_inventory_refusal(stream, "synthetic read failure")

    def test_no_flag_does_not_read_inventory_or_load_optional_checkers(self):
        self.distribution()
        read_bytes = Path.read_bytes

        def without_checker(path):
            if path.name in ("check_portable_runtimes.py", "verify_installation.py", "uninstall_portable.py"):
                raise AssertionError(f"read optional sibling without its flag: {path}")
            return read_bytes(path)

        with patch.object(sys, "stdin", UntouchableInput()), patch.object(Path, "read_bytes", without_checker):
            self.assertEqual(self.install(), (0, "INSTALLED\n", ""))
        self.assert_installed_bytes()

    def test_valid_runtime_inventory_does_not_override_install_checks(self):
        self.distribution(changed=True)
        for arguments, reason in (
            ({"revision": MR94["OTHER_REVISION"]}, "Wrong manifest version, source revision or Release configuration"),
            ({}, TARGET),
        ):
            with self.subTest(reason=reason), patch.object(sys, "stdin", InventoryInput(RUNTIME_INVENTORY)):
                self.assertIn(reason, self.assert_rejection(self.install(require_runtimes=True, **arguments)))
                self.assert_no_stage()

    def test_valid_runtime_inventory_preserves_occupied_destination(self):
        self.distribution()
        self.destination.write_bytes(b"existing file")
        with patch.object(sys, "stdin", InventoryInput(RUNTIME_INVENTORY)):
            stderr = self.assert_rejection(self.install(require_runtimes=True))
        self.assertIn("Destination already exists", stderr)
        self.assertEqual(self.destination.read_bytes(), b"existing file")
        self.assert_no_stage(self.destination)

    def test_refuses_wrong_revision_or_external_inventory_before_staging(self):
        self.distribution()
        self.assert_rejection(self.install(revision=MR94["OTHER_REVISION"]))
        wrong = self.inputs / "wrong inventory.txt"
        wrong.write_bytes(MR94["inventory"](MR94["modified_payload"](), newline=b"\r\n"))
        self.assert_rejection(self.install(manifest=wrong))
        self.assert_no_stage()

    def test_refuses_same_length_changed_payload_before_staging(self):
        self.distribution(changed=True)
        self.assert_rejection(self.install())
        self.assert_no_stage()

    def test_refuses_unexpected_zip_member_before_staging(self):
        self.distribution(extra=True)
        self.assert_rejection(self.install())
        self.assert_no_stage()

    def test_refuses_occupied_destination_without_changing_it(self):
        self.distribution()
        self.destination.write_bytes(b"existing file")
        self.assert_rejection(self.install())
        self.assertEqual(self.destination.read_bytes(), b"existing file")
        self.destination.unlink()
        self.destination.mkdir(mode=0o700)
        self.assert_rejection(self.install())
        self.assertEqual(list(self.destination.iterdir()), [])
        self.assert_no_stage(self.destination)

    def test_refuses_destination_with_ambiguous_spelling(self):
        self.distribution()
        parent = str(self.directory)
        for candidate in (
            "relative", r"\root-relative", self.directory.drive + "drive-relative",
            r"\\?\{}".format(self.destination), r"\\.\{}".format(self.destination),
            r"\\invalid-host\share\never-open", parent + r"\..\other",
            parent + r"\.\new", parent + r"\\new", parent + "\\new\\",
            parent + r"\new:stream", parent + r"\NUL.txt",
            parent + "\\new.", parent + "\\new ",
        ):
            with self.subTest(candidate=candidate):
                self.assert_rejection(self.install(candidate))
                self.assert_no_stage()

    def test_refuses_missing_parent_and_does_not_create_it(self):
        self.distribution()
        self.assert_rejection(self.install(self.directory / "absent parent" / "new"))
        self.assert_no_stage()

    def test_refuses_ambiguous_input_path(self):
        self.distribution()
        candidate = str(self.inputs) + "\\.\\" + self.archive.name
        self.assert_rejection(self.install(archive=candidate))
        self.assert_no_stage()

    def test_interrupted_copy_never_publishes_partial_destination(self):
        self.distribution()
        original_open = zipfile.ZipFile.open
        touched = []

        def interrupt_after_copy_started(archive, member, *args, **kwargs):
            name = member.filename if isinstance(member, zipfile.ZipInfo) else member
            if name == TARGET and len(list(self.directory.iterdir())) > 1:
                root = self.stage()
                first = next(iter(self.files))
                self.assertEqual((root / first).read_bytes(), self.files[first])
                touched.append(root)
                raise KeyboardInterrupt
            return original_open(archive, member, *args, **kwargs)

        with patch.object(zipfile.ZipFile, "open", interrupt_after_copy_started):
            stderr = self.assert_rejection(self.install())
        self.assertFalse(self.destination.exists())
        self.assertEqual(len(touched), 1)
        if touched[0].exists():
            self.assertIn(str(touched[0]), stderr)
        else:
            self.assert_no_stage()

    def test_rechecks_staged_inventory_and_bytes_before_publish(self):
        self.distribution()
        original_open = zipfile.ZipFile.open
        touched = []

        def alter_earlier_copy(archive, member, *args, **kwargs):
            name = member.filename if isinstance(member, zipfile.ZipInfo) else member
            if name == TARGET and len(list(self.directory.iterdir())) > 1:
                root = self.stage()
                first = next(iter(self.files))
                original = self.files[first]
                self.assertEqual((root / first).read_bytes(), original)
                (root / first).write_bytes(b"X" + original[1:])
                touched.append(root)
            return original_open(archive, member, *args, **kwargs)

        with patch.object(zipfile.ZipFile, "open", alter_earlier_copy):
            stderr = self.assert_rejection(self.install())
        self.assertFalse(self.destination.exists())
        self.assertEqual(len(touched), 1)
        if touched[0].exists():
            self.assertIn(str(touched[0]), stderr)
        else:
            self.assert_no_stage()

    def test_native_publish_does_not_replace_late_occupied_directory(self):
        self.distribution()
        original_rename = os.rename
        occupied = []

        def claim_destination(source, target, *args, **kwargs):
            self.assertEqual(Path(target), self.destination)
            self.assertTrue(Path(source).is_dir())
            self.destination.mkdir(mode=0o700)
            occupied.append(self.destination.stat().st_ino)
            return original_rename(source, target, *args, **kwargs)

        with patch.object(os, "rename", claim_destination):
            self.assert_rejection(self.install())
        self.assertEqual(occupied, [self.destination.stat().st_ino])
        self.assertEqual(list(self.destination.iterdir()), [])

    def test_help_names_inputs_runtime_and_trust_limits(self):
        with patch.object(sys, "stdin", UntouchableInput()):
            code, stdout, stderr = self.run_cli("--require-runtime-inventory", "--help")
        self.assertEqual((code, stderr), (0, ""))
        for text in ("--archive", "--manifest", "--revision", "--destination",
                     "windows", "stable", "private", "trusted", ".net", "provenance",
                     "--require-runtime-inventory", "stdin", "utf-8", "--list-runtimes",
                     "not prove", "--verify-installed", "verify_installation.py",
                     "uninstall_portable.py", "verify_distribution.py",
                     "installed_copy_verified", "installed_but_unverified", "do not launch"):
            with self.subTest(text=text):
                self.assertIn(text, stdout.lower())


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("Pass a new absolute scratch directory under TMPDIR as argv[1].")
    try:
        SCRATCH = MR94["new_scratch"](sys.argv.pop(1))
    except (OSError, KeyError, ValueError) as error:
        raise SystemExit(f"Cannot create private fixture root: {error}") from None
    unittest.main()
