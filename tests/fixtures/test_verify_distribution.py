"""Offline CLI tests. Pass a new absolute scratch directory under TMPDIR as argv[1].

The runner creates that directory once and leaves the inert fixtures there for
inspection. It does not import the verifier or run it in a child process.
"""

import codecs
import contextlib
import hashlib
import io
import os
from pathlib import Path
import runpy
import stat
import sys
import unittest
from unittest.mock import patch
import warnings
import zipfile


ROOT = Path(__file__).resolve().parents[2]
CLI = ROOT / "tools" / "verify_distribution.py"
REVISION = "0123456789abcdef0123456789abcdef01234567"
OTHER_REVISION = "fedcba9876543210fedcba9876543210fedcba98"
EMBEDDED = "build.manifest"
TARGET = "Desktop/DevAICleaner.Desktop.exe"
SCRATCH = None

# The MR40 file list is fixed independently of both the CLI and the ZIP.
PATHS = (
    "Desktop/CommunityToolkit.Mvvm.dll",
    "Desktop/DevAICleaner.Core.dll",
    "Desktop/DevAICleaner.Desktop.deps.json",
    "Desktop/DevAICleaner.Desktop.dll",
    TARGET,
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


def payload():
    return {name: f"Synthetic text for {name}\n".encode("ascii") for name in PATHS}


def modified_payload():
    files = payload()
    files[TARGET] = b"X" + files[TARGET][1:]
    return files


def inventory(files, *, bom=False, newline=b"\n"):
    lines = ["DesktopMcpPayload: 1", f"SourceRevision: {REVISION}", "Configuration: Release"]
    for name in sorted(files):
        body = files[name]
        lines.append(f"{len(body)}\t{hashlib.sha256(body).hexdigest().upper()}\t{name}")
    text = newline.join(line.encode("ascii") for line in lines) + newline
    return codecs.BOM_UTF8 + text if bom else text


def write_zip(path, entries, *, dos=False, attributes=None):
    with zipfile.ZipFile(path, "x") as archive, warnings.catch_warnings():
        # zipfile warns on the deliberately duplicated entries; write them anyway.
        warnings.filterwarnings("ignore", message=r"^Duplicate name:", category=UserWarning)
        for name, body in entries:
            member = zipfile.ZipInfo(name)
            member.create_system = 0 if dos else 3
            member.external_attr = 0x20 if dos else (stat.S_IFREG | 0o600) << 16
            if attributes and name in attributes:
                member.external_attr = attributes[name]
            method = zipfile.ZIP_DEFLATED if dos else zipfile.ZIP_STORED
            archive.writestr(member, body, compress_type=method)


def snapshot(directory):
    return {
        path.name: (path.read_bytes(), path.stat().st_mtime_ns) if path.is_file() else None
        for path in directory.iterdir()
    }


class VerifyDistributionTests(unittest.TestCase):
    def setUp(self):
        self.assertIsNotNone(SCRATCH, "Run this file with a new scratch path as argv[1]")
        self.directory = SCRATCH / self.id().rsplit(".", 1)[-1]
        self.directory.mkdir(mode=0o700)

    def fixture(self, label, *, files=None, trusted=None, embedded=None,
                entries=None, dos=False, attributes=None):
        directory = self.directory / label
        directory.mkdir(mode=0o700)
        archive = directory / "synthetic release.zip"
        manifest = directory / "trusted inventory.txt"
        files = payload() if files is None else files
        trusted = inventory(files) if trusted is None else trusted
        embedded = trusted if embedded is None else embedded
        members = [*files.items(), (EMBEDDED, embedded)] if entries is None else entries
        manifest.write_bytes(trusted)
        write_zip(archive, members, dos=dos, attributes=attributes)
        return archive, manifest

    def run_cli(self, directory, *arguments):
        # In phase 1 the positive test reaches this check only after validating
        # the synthetic inputs independently. A missing CLI is an explicit RED.
        self.assertTrue(CLI.is_file(), f"CLI missing: {CLI}")
        before = snapshot(directory)
        stdout, stderr = io.StringIO(), io.StringIO()
        original_dir = Path.cwd()
        try:
            os.chdir(directory)
            with (
                patch.object(sys, "argv", [str(CLI), *arguments]),
                contextlib.redirect_stdout(stdout),
                contextlib.redirect_stderr(stderr),
                patch.object(zipfile.ZipFile, "extract", side_effect=AssertionError("extraction")),
                patch.object(zipfile.ZipFile, "extractall", side_effect=AssertionError("extraction")),
            ):
                code = 0
                try:
                    runpy.run_path(str(CLI), run_name="__main__")
                except SystemExit as error:
                    if isinstance(error.code, int):
                        code = error.code
                    elif error.code is not None:
                        print(error.code, file=sys.stderr)
                        code = 1
        finally:
            os.chdir(original_dir)
            self.assertEqual(snapshot(directory), before, "CLI changed the fixture directory")
        return code, stdout.getvalue(), stderr.getvalue()

    def verify(self, archive, manifest, revision=REVISION):
        return self.run_cli(
            archive.parent, "--archive", str(archive), "--manifest", str(manifest),
            "--revision", revision,
        )

    def assert_rejected(self, archive, manifest, revision=REVISION):
        code, stdout, stderr = self.verify(archive, manifest, revision)
        self.assertNotEqual(code, 0, (stdout, stderr))
        self.assertNotIn("VERIFIED", stdout.splitlines())
        self.assertTrue(stderr.strip(), "rejection needs a diagnostic on stderr")

    def test_accepts_valid_distribution_without_changing_inputs(self):
        files = payload()
        self.assertEqual(PATHS, tuple(sorted(files)))
        self.assertEqual(sum(name.startswith("Desktop/") for name in files), 8)
        self.assertEqual(sum(name.startswith("Mcp/") for name in files), 9)
        archive, manifest = self.fixture("plain", files=files)
        raw_inventory = manifest.read_bytes()
        with zipfile.ZipFile(archive) as zipped:
            self.assertEqual(zipped.namelist(), [*PATHS, EMBEDDED])
            self.assertEqual(zipped.read(EMBEDDED), raw_inventory)
            self.assertIsNone(zipped.testzip())
            expected_rows = []
            for name in PATHS:
                data = zipped.read(name)
                self.assertEqual(data, files[name])
                expected_rows.append(
                    [str(len(data)), hashlib.sha256(data).hexdigest().upper(), name]
                )
        lines = raw_inventory.decode("utf-8").splitlines()
        self.assertEqual(lines[:3], [
            "DesktopMcpPayload: 1", f"SourceRevision: {REVISION}", "Configuration: Release",
        ])
        self.assertEqual([row.split("\t") for row in lines[3:]], expected_rows)
        self.assertEqual(self.verify(archive, manifest), (0, "VERIFIED\n", ""))

    def test_accepts_byte_identical_bom_with_crlf_and_dos_regular_members(self):
        raw = inventory(payload(), bom=True, newline=b"\r\n")
        archive, manifest = self.fixture("bom", trusted=raw, dos=True)
        self.assertEqual(self.verify(archive, manifest), (0, "VERIFIED\n", ""))

    def test_rejects_same_length_mutation_even_with_valid_zip_crc(self):
        original, changed = payload(), modified_payload()
        self.assertNotEqual(changed[TARGET], original[TARGET])
        self.assertEqual(len(changed[TARGET]), len(original[TARGET]))
        archive, manifest = self.fixture("mutation", files=changed, trusted=inventory(original))
        with zipfile.ZipFile(archive) as zipped:
            self.assertIsNone(zipped.testzip())
        self.assert_rejected(archive, manifest)

    def test_rejects_length_mismatch_with_the_correct_digest(self):
        files = payload()
        length = str(len(files[TARGET])).encode("ascii") + b"\t"
        digest = hashlib.sha256(files[TARGET]).hexdigest().upper().encode("ascii")
        row = length + digest + b"\t" + TARGET.encode("ascii")
        wrong_size = str(len(files[TARGET]) + 1).encode("ascii") + b"\t"
        raw = inventory(files).replace(row, wrong_size + row[len(length):], 1)
        self.assert_rejected(*self.fixture("length", trusted=raw))

    def test_rejects_self_consistent_changed_archive_against_trusted_inventory(self):
        changed = modified_payload()
        original_inventory, changed_inventory = inventory(payload()), inventory(changed)
        self.assertNotEqual(original_inventory, changed_inventory)
        archive, manifest = self.fixture(
            "resealed", files=changed, trusted=original_inventory, embedded=changed_inventory,
        )
        matching = manifest.with_name("counterfactual inventory.txt")
        matching.write_bytes(changed_inventory)
        self.assertEqual(self.verify(archive, matching), (0, "VERIFIED\n", ""))
        self.assert_rejected(archive, manifest)

    def test_rejects_equivalent_but_not_identical_embedded_manifest(self):
        raw = inventory(payload(), bom=True)
        self.assert_rejected(*self.fixture("lost-bom", trusted=raw, embedded=raw[len(codecs.BOM_UTF8):]))

    def test_rejects_wrong_or_noncanonical_independently_supplied_revision(self):
        archive, manifest = self.fixture("release")
        for revision in (OTHER_REVISION, REVISION[:12], REVISION.upper()):
            with self.subTest(revision=revision):
                self.assert_rejected(archive, manifest, revision)

    def test_rejects_wrong_member_multiplicity(self):
        files = payload()
        valid = [*files.items(), (EMBEDDED, inventory(files))]
        for label, entries in (
            ("extra", valid + [("Desktop/extra.dll", b"inert extra text")]),
            ("directory-entry", valid + [("Desktop/", b"")]),
            ("duplicate-payload", valid + [(TARGET, files[TARGET])]),
            ("duplicate-manifest", valid + [valid[-1]]),
            ("missing-payload", [(name, data) for name, data in valid if name != TARGET]),
            ("missing-manifest", valid[:-1]),
        ):
            with self.subTest(label=label):
                self.assert_rejected(*self.fixture(label, entries=entries))

    def test_rejects_renamed_member_without_normalizing_its_path(self):
        files = payload()
        for label, alternate in (
            ("different-case", TARGET.lower()),
            ("dot-component", TARGET.replace("/", "/./", 1)),
        ):
            with self.subTest(label=label):
                members = [(alternate if name == TARGET else name, data) for name, data in files.items()]
                members.append((EMBEDDED, inventory(files)))
                self.assert_rejected(*self.fixture(label, entries=members))

    def test_rejects_self_consistent_inventory_outside_fixed_layout(self):
        files = payload()
        files["Desktop/Substitute.exe"] = files.pop(TARGET)
        self.assert_rejected(*self.fixture("substitute", files=dict(sorted(files.items()))))

    def test_rejects_nonregular_members_even_with_matching_bytes(self):
        for label, attributes, dos in (
            ("payload-symlink", {TARGET: (stat.S_IFLNK | 0o777) << 16}, False),
            ("manifest-fifo", {EMBEDDED: (stat.S_IFIFO | 0o600) << 16}, False),
            ("dos-dir-bit", {TARGET: 0x10}, True),
        ):
            with self.subTest(label=label):
                self.assert_rejected(*self.fixture(label, attributes=attributes, dos=dos))

    def test_rejects_nonordinal_inventory_despite_matching_embedded_bytes(self):
        lines = inventory(payload()).splitlines(keepends=True)
        lines[3], lines[4] = lines[4], lines[3]
        self.assert_rejected(*self.fixture("unsorted", trusted=b"".join(lines)))

    def test_rejects_malformed_inventory_even_when_both_copies_agree(self):
        raw = inventory(payload())
        lines = raw.splitlines(keepends=True)
        length, digest, path = lines[3].split(b"\t")
        lowercase_row = b"\t".join((length, digest.lower(), path))
        for label, broken in (
            ("invalid-utf8", raw + b"\xff\n"),
            ("wrong-schema", raw.replace(b"DesktopMcpPayload: 1", b"DesktopMcpPayload: 2", 1)),
            ("debug", raw.replace(b"Configuration: Release", b"Configuration: Debug", 1)),
            ("lowercase-digest", b"".join([*lines[:3], lowercase_row, *lines[4:]])),
            ("duplicate-row", b"".join([*lines[:4], *lines[3:]])),
            ("empty", b""),
        ):
            with self.subTest(label=label):
                self.assert_rejected(*self.fixture(label, trusted=broken))

    def test_rejects_malformed_zip_and_bad_member_crc(self):
        archive, manifest = self.fixture("not-zip")
        archive.write_bytes(b"synthetic text, not a zip\n")
        self.assert_rejected(archive, manifest)

        archive, manifest = self.fixture("crc")
        raw = archive.read_bytes()
        original = payload()[TARGET]
        self.assertEqual(raw.count(original), 1)
        archive.write_bytes(raw.replace(original, modified_payload()[TARGET], 1))
        self.assert_rejected(archive, manifest)

    def test_rejects_unreadable_inputs(self):
        archive, manifest = self.fixture("missing-paths")
        for absent in ("archive", "manifest"):
            with self.subTest(absent=absent):
                self.assert_rejected(
                    archive.with_name("absent.zip") if absent == "archive" else archive,
                    manifest.with_name("absent.txt") if absent == "manifest" else manifest,
                )

    def test_help_names_inputs_and_explains_trust(self):
        code, stdout, stderr = self.run_cli(self.directory, "--help")
        self.assertEqual((code, stderr), (0, ""))
        for text in ("--archive", "--manifest", "--revision", "trusted", "stable", "provenance"):
            with self.subTest(text=text):
                self.assertIn(text, stdout.lower())


def new_scratch(argument):
    parent = Path(os.environ["TMPDIR"]).resolve(strict=True)
    requested = Path(argument)
    if not requested.is_absolute() or requested.name in ("", ".", ".."):
        raise ValueError("scratch must be a new absolute directory under TMPDIR")
    if requested.parent.resolve(strict=True) != parent or parent == ROOT or ROOT in parent.parents:
        raise ValueError("scratch must be a direct child of TMPDIR, outside the worktree")
    if os.name == "nt" and parent.drive.casefold() == os.environ["SystemDrive"].casefold():
        raise ValueError("scratch must not be on the system drive")
    directory = parent / requested.name
    directory.mkdir(mode=0o700)
    print(f"FIXTURE_ROOT {directory}", flush=True)
    return directory


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("Pass a new absolute scratch directory under TMPDIR as argv[1].")
    try:
        SCRATCH = new_scratch(sys.argv.pop(1))
    except (OSError, KeyError, ValueError) as error:
        raise SystemExit(f"Cannot create private fixture root: {error}") from None
    unittest.main()
