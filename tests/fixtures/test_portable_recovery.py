"""Exercise recovery of the same inert copy through three public CLI entry points."""

import json
import os
from pathlib import Path
import runpy
import stat
import sys
import unittest
from unittest.mock import patch
import zipfile


HERE = Path(__file__).resolve().parent
TOOLS = HERE.parents[1] / "tools"
INSTALL = runpy.run_path(str(HERE / "test_install_portable.py"))
DIST = INSTALL["MR94"]
inventory = runpy.run_path(str(HERE / "test_uninstall_portable.py"))["inventory"]
REVISION, MANIFEST, TARGET = (INSTALL[name] for name in ("REVISION", "MANIFEST", "TARGET"))
SCRATCH = None


def identity(info):
    return info.st_dev, info.st_ino


class PortableRecoveryTests(unittest.TestCase):
    def setUp(self):
        setup = self.installer = INSTALL["InstallPortableTests"]()
        with (
            patch.dict(setup.setUp.__globals__, SCRATCH=SCRATCH),
            patch.object(setup, "id", return_value=self.id()),
        ):
            setup.setUp()
        # One exclusively created archive per case; never rebuild it for recovery.
        setup.distribution(bom=True)
        self.neighbor = setup.directory / "neighbor.txt"
        with self.neighbor.open("xb") as stream:
            stream.write(b"Unrelated inert neighbor\n")
        self.root = setup.destination

    def run_cli(self, name, *arguments):
        cli = TOOLS / name
        capture = DIST["VerifyDistributionTests"]().run_cli
        with (
            patch.dict(capture.__globals__, CLI=cli),
            patch.object(sys, "stdin", INSTALL["UntouchableInput"]()),
            patch.object(os, "unlink", side_effect=AssertionError("unexpected unlink")) as unlink,
            patch.object(os, "remove", side_effect=AssertionError("unexpected remove")) as remove,
            patch.object(os, "rmdir", side_effect=AssertionError("unexpected rmdir")) as rmdir,
            patch.object(os, "replace", side_effect=AssertionError("unexpected replacement")) as replace,
        ):
            code, stdout, stderr = capture(self.installer.inputs, *arguments)
        print("CLI " + json.dumps({
            "case": self.id(), "argv": [str(cli), *arguments],
            "exit": code, "stdout": stdout, "stderr": stderr,
        }), flush=True)
        for operation in (unlink, remove, rmdir, replace):
            operation.assert_not_called()
        return code, stdout, stderr

    def assert_recovery(self, *, interrupt):
        setup = self.installer
        initial_inputs = inventory(setup.directory)
        before_publication = []
        at_publication = []
        rename = os.rename
        original = setup.files[TARGET]
        changed = None if interrupt else DIST["modified_payload"]()[TARGET]

        def publish(stage, destination):
            self.assertEqual(before_publication, [], "installation tried to publish more than once")
            self.assertEqual(destination, self.root)
            self.assertEqual(str(stage.parent), str(setup.directory))
            self.assertNotIn(stage, (setup.inputs, self.neighbor, self.root))
            self.assertRegex(stage.name, r"\Adi[0-9a-f]{6}\Z")
            self.assertEqual(
                {entry.name for entry in setup.directory.iterdir()},
                {setup.inputs.name, self.neighbor.name, stage.name},
            )
            self.assertFalse(self.root.exists())
            stage_info = stage.lstat()
            self.assertTrue(stat.S_ISDIR(stage_info.st_mode))
            self.assertFalse(
                stage_info.st_file_attributes & (stat.FILE_ATTRIBUTE_REPARSE_POINT | stat.FILE_ATTRIBUTE_DEVICE)
            )
            before_publication.append((identity(stage_info), inventory(stage)))
            rename(stage, destination)
            if changed is not None:
                # Mutate only this already-published, unaliased inert leaf, in place.
                target = self.root / TARGET
                info = target.lstat()
                self.assertTrue(stat.S_ISREG(info.st_mode))
                self.assertFalse(
                    info.st_file_attributes & (stat.FILE_ATTRIBUTE_REPARSE_POINT | stat.FILE_ATTRIBUTE_DEVICE)
                )
                self.assertEqual(info.st_nlink, 1)
                with target.open("r+b") as stream:
                    self.assertEqual(identity(os.fstat(stream.fileno())), identity(info))
                    self.assertEqual(stream.read(), original)
                    self.assertNotEqual(changed[:1], original[:1])
                    self.assertEqual(changed[1:], original[1:])
                    stream.seek(0)
                    self.assertEqual(stream.write(changed[:1]), 1)
            at_publication.append((identity(self.root.lstat()), inventory(self.root)))

        reason = "Interrupted" if interrupt else f"Staged file SHA256 mismatch: {TARGET}"
        targets = [self.root / name for name in (*DIST["PATHS"], MANIFEST, "Desktop", "Mcp", "")]
        expected_opens = set(targets) | {setup.manifest, *setup.manifest.parents, *self.root.parents}
        with (
            patch.object(os, "rename", side_effect=publish) as publication,
            setup.guard_final_verification(interrupt=interrupt) as opens,
        ):
            result = self.run_cli(
                "install_portable.py", "--verify-installed", "--archive", str(setup.archive),
                "--manifest", str(setup.manifest), "--revision", REVISION,
                "--destination", str(self.root),
            )
        setup.assert_post_publication_refusal(result, reason)
        publication.assert_called_once()
        self.assertCountEqual(opens, [self.root.anchor] if interrupt else map(str, expected_opens))
        setup.assert_installed_bytes(self.neighbor, changed_target=changed)
        (stage_id, staged), = before_publication
        (root_id, published), = at_publication
        self.assertNotEqual(root_id[1], 0)
        self.assertTrue(all(entry[0] for entry in published.values()))
        self.assertEqual(root_id, stage_id)
        if changed is not None:
            self.assertEqual(published[TARGET][:2], (staged[TARGET][0], changed))
            staged = {**staged, TARGET: published[TARGET]}
        self.assertEqual(published, staged, "publication changed more than the injected byte")
        self.assertEqual((identity(self.root.lstat()), inventory(self.root)), (root_id, published))

        retained = inventory(setup.directory)
        expected = {
            **initial_inputs, self.root.name: (root_id[1], None, None),
            **{f"{self.root.name}/{name}": entry for name, entry in published.items()},
        }
        self.assertEqual(retained, expected, "installer did not retain the exact fixture")
        parent_id = identity(setup.directory.lstat())
        print("RETAINED " + json.dumps({
            "case": self.id(), "root": str(self.root), "root_id": root_id,
            "target_inode": published[TARGET][0],
        }), flush=True)

        args = ("--install-root", str(self.root), "--manifest", str(setup.manifest), "--revision", REVISION)
        if interrupt:
            verification = (0, "INSTALLED_COPY_VERIFIED\n", "")
            preview = (0, "\n".join((
                f"Install root: {self.root}",
                f"Revision: {REVISION}",
                "Permanent removal, not Recycle Bin, in this order:",
                *(f"  Target: {path}" for path in targets),
                "Only the owner may proceed, with both applications closed and the private copy and its "
                "parent stable and exclusively controlled. Leave the installation out of use.",
                "Preview only unless you request --confirm and personally type the exact root and revision.",
                "",
            )), "")
        else:
            verification = (1, "", f"REJECTED: {reason}\n")
            preview = (1, "", f"Refused; no removal attempted: {reason}\n")

        for cli, outcome in (("verify_installation.py", verification), ("uninstall_portable.py", preview)):
            try:
                # The same read-only native guard rejects console access and any disposition,
                # including on the uninstall entry point; no confirmation option is passed.
                with (
                    setup.guard_final_verification() as opens,
                    patch.object(os, "rename", side_effect=AssertionError("unexpected rename")) as move,
                    patch.object(
                        zipfile.ZipFile, "__init__", side_effect=AssertionError("unexpected ZIP access"),
                    ) as zip_open,
                ):
                    result = self.run_cli(cli, *args)
                move.assert_not_called()
                zip_open.assert_not_called()
                self.assertEqual(result, outcome)
                self.assertCountEqual(opens, map(str, expected_opens))
            finally:
                self.assertEqual(inventory(setup.directory), retained, f"{cli} changed the retained fixture")
                self.assertEqual(identity(setup.directory.lstat()), parent_id)
                self.assertEqual(identity(self.root.lstat()), root_id)

    def test_interrupted_final_verification_recovers_exact_published_copy(self):
        self.assert_recovery(interrupt=True)

    def test_changed_published_byte_refuses_verification_and_preview(self):
        self.assert_recovery(interrupt=False)


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("Pass a new absolute scratch directory under TMPDIR as argv[1].")
    try:
        if len({os.environ[name] for name in ("TEMP", "TMP", "TMPDIR")}) != 1:
            raise ValueError("TEMP, TMP and TMPDIR must name the same private directory")
        SCRATCH = DIST["new_scratch"](sys.argv.pop(1))
    except (OSError, KeyError, ValueError) as error:
        raise SystemExit(f"Cannot create private fixture root: {error}") from None
    unittest.main(failfast=True)
