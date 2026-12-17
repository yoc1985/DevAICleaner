"""Exercise the CLI with synthetic stdin, without running a runtime host."""

import contextlib
import io
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import patch


TOOL = Path(__file__).resolve().parents[2] / "tools" / "check_portable_runtimes.py"
CORE = "Microsoft.NETCore.App"
DESKTOP = "Microsoft.WindowsDesktop.App"
ROOT = r"Q:\Synthetic Program Files\dotnet\shared"
OTHER_ROOT = r"Z:\Other Synthetic Folder\dotnet\shared"
MCP_LISTED = f"MCP: listed ({CORE} 10.0.x)\n"
DESKTOP_LISTED = f"Desktop: listed ({CORE} and {DESKTOP} 10.0.x in the same shared root)\n"
MCP_MISSING = f"MCP: missing {CORE} 10.0.x\n"
ROOT_MISMATCH = "Desktop: required runtimes are listed under different shared roots\n"


def row(name, version="10.0.2", root=ROOT):
    return f"{name} {version} [{root}\\{name}]"


def inventory(*rows):
    return ("\r\n".join(rows) + "\r\n").encode("utf-8")


class InteractiveInput:
    def isatty(self):
        return True

    @property
    def buffer(self):
        raise AssertionError("Interactive stdin must not be read")


class UnreadableInput(io.BytesIO):
    def read(self, size=-1):
        raise OSError("synthetic read failure")


class TestPortableRuntimes(unittest.TestCase):
    def run_cli(self, data, *args):
        self.assertTrue(TOOL.is_file(), f"Missing CLI: {TOOL.name}")
        if isinstance(data, bytes):
            data = io.TextIOWrapper(io.BytesIO(data), encoding="utf-8")
            self.addCleanup(data.close)
        out, err = io.StringIO(), io.StringIO()
        with tempfile.TemporaryDirectory(delete=False) as fixture, contextlib.chdir(fixture):
            before = list(Path.cwd().iterdir())
            with (
                patch.object(sys, "argv", [str(TOOL), *args]),
                patch.object(sys, "stdin", data),
                contextlib.redirect_stdout(out),
                contextlib.redirect_stderr(err),
                self.assertRaises(SystemExit) as result,
            ):
                runpy.run_path(str(TOOL), run_name="__main__")
            self.assertEqual(list(Path.cwd().iterdir()), before, "CLI wrote to its working directory")
        return result.exception.code, out.getvalue(), err.getvalue()

    def assert_invalid(self, data, diagnostic, *args):
        code, out, err = self.run_cli(data, *args)
        self.assertEqual(code, 2)
        self.assertEqual(out, "")
        self.assertIn(diagnostic, err)
        self.assertNotIn("Synthetic", err, "Do not disclose inventory paths")
        self.assertNotIn("Traceback", err)

    def test_both_listed(self):
        data = inventory(row(CORE), row(DESKTOP))
        self.assertEqual(self.run_cli(data), (0, MCP_LISTED + DESKTOP_LISTED, ""))

    def test_mcp_listed_when_desktop_is_missing(self):
        self.assertEqual(
            self.run_cli(inventory(row(CORE))),
            (1, MCP_LISTED + f"Desktop: missing {DESKTOP} 10.0.x\n", ""),
        )

    def test_desktop_framework_alone_is_not_enough(self):
        self.assertEqual(
            self.run_cli(inventory(row(DESKTOP))),
            (1, MCP_MISSING + f"Desktop: missing {CORE} 10.0.x\n", ""),
        )

    def test_both_missing_in_a_valid_inventory(self):
        self.assertEqual(
            self.run_cli(inventory(row("Microsoft.AspNetCore.App"))),
            (1, MCP_MISSING + f"Desktop: missing {CORE} 10.0.x and {DESKTOP} 10.0.x\n", ""),
        )

    def test_split_roots_do_not_count_for_desktop(self):
        data = inventory(row(CORE), row(DESKTOP, root=OTHER_ROOT))
        self.assertEqual(self.run_cli(data), (1, MCP_LISTED + ROOT_MISMATCH, ""))

    def test_root_comparison_does_not_assume_case_aliases(self):
        data = inventory(row(CORE), row(DESKTOP, root=ROOT.lower()))
        self.assertEqual(self.run_cli(data), (1, MCP_LISTED + ROOT_MISMATCH, ""))

    def test_duplicates_mixed_patches_and_multiple_roots(self):
        data = inventory(
            row(CORE, "9.0.8"), row(DESKTOP, "10.0.15", OTHER_ROOT),
            row("Fabrikam.Sample-Runtime", "8.0.12"), row(CORE), row(CORE),
            row(CORE, "10.0.10", OTHER_ROOT), row(DESKTOP, "10.0.15", OTHER_ROOT),
        )
        self.assertEqual(self.run_cli(data), (0, MCP_LISTED + DESKTOP_LISTED, ""))

    def test_nonmatching_versions_are_not_stable_10_0_x_evidence(self):
        for version in ("10.0.0-preview.1", "10.0.1-rc.2.123", "10.0.2+local", "110.0.9", "10.1.0", "9.0.10"):
            with self.subTest(version=version):
                data = inventory(row(CORE, version), row(DESKTOP, version), row(DESKTOP))
                self.assertEqual(self.run_cli(data), (1, MCP_MISSING + f"Desktop: missing {CORE} 10.0.x\n", ""))

    def test_framework_name_is_exact(self):
        data = inventory(row("Fake." + CORE), row(CORE + ".Extra"), row(CORE.lower()), row(DESKTOP))
        self.assertEqual(self.run_cli(data), (1, MCP_MISSING + f"Desktop: missing {CORE} 10.0.x\n", ""))

    def test_utf8_bom_unicode_paths_and_no_final_newline(self):
        data = ("\ufeff\n" + row(CORE, root=ROOT + "\\Étage [1]") + "\n"
                + row(DESKTOP, root=ROOT + "\\Étage [1]")).encode("utf-8")
        self.assertEqual(self.run_cli(data), (0, MCP_LISTED + DESKTOP_LISTED, ""))

    def test_empty_and_blank_input(self):
        for data in (b"", b"\r\n \t \r\n", b"\xef\xbb\xbf"):
            with self.subTest(data=data):
                self.assert_invalid(data, "empty")

    def test_interactive_input_never_reads(self):
        self.assert_invalid(InteractiveInput(), "Pipe")

    def test_invalid_encoding(self):
        self.assert_invalid(inventory(row(CORE)) + b"\xff", "UTF-8")

    def test_missing_or_unreadable_input(self):
        self.assert_invalid(None, "stdin")
        data = io.TextIOWrapper(UnreadableInput(), encoding="utf-8")
        self.addCleanup(data.close)
        self.assert_invalid(data, "stdin")

    def test_malformed_record_invalidates_the_whole_inventory(self):
        valid = [row(CORE), row(DESKTOP)]
        for bad in (
            "upstream diagnostic", row(CORE) + " trailing text",
            row(CORE, "10.0"), row(CORE, "10.0.01"), row(CORE, "10.0.1-preview..1"),
            row(CORE).replace(" [", " "), row(CORE, root="relative"),
            row(CORE, root=ROOT + "\\.."), row(CORE).replace(f"\\{CORE}]", "\\Other.Framework]"),
            row(CORE, root=ROOT + "\\bad\x1bname"),
        ):
            with self.subTest(record=bad):
                self.assert_invalid(inventory(*valid, bad), "Malformed inventory at line 3")

    def test_input_byte_limit(self):
        good = inventory(row(CORE), row(DESKTOP))
        at_limit = good + b" " * (65536 - len(good))
        self.assertEqual(self.run_cli(at_limit), (0, MCP_LISTED + DESKTOP_LISTED, ""))
        self.assert_invalid(at_limit + b" ", "65536-byte limit")

    def test_bad_arguments_do_not_read(self):
        self.assert_invalid(InteractiveInput(), "unrecognized arguments", "--inventory")

    def test_help_does_not_read_and_explains_the_boundary(self):
        code, out, err = self.run_cli(InteractiveInput(), "--help")
        self.assertEqual((code, err), (0, ""))
        plain = " ".join(out.split())
        for text in (
            "PowerShell", "--list-runtimes", "trusted", "matching", "$LASTEXITCODE",
            "architecture", "provenance", "launch", "Windows Desktop Runtime",
            ".NET Runtime", "INSTALACION-PORTATIL.md", "65536",
        ):
            self.assertIn(text, plain)


if __name__ == "__main__":
    unittest.main()
