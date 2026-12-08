"""Create synthetic Assets snapshots and assert actual CLI results."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

CLI = sys.argv[1:]
if not CLI:
    raise SystemExit("Usage: python3 test_cli.py dotnet path/to/unity-meta-drift.dll")
sys.argv[1:] = []
A, B, C, D = ("ab" * 16, "bc" * 16, "cd" * 16, "de" * 16)


class MetaDriftTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        root = Path(self.temp.name)
        self.before = root / "Baseline Assets"
        self.after = root / "Candidate Assets"
        self.before.mkdir()
        self.after.mkdir()

    def asset(self, root, name, guid, folder=False):
        path = root / name
        if folder:
            path.mkdir(parents=True, exist_ok=True)
        else:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("synthetic", encoding="utf-8")
        if guid is not None:
            path.with_name(path.name + ".meta").write_text(
                f"fileFormatVersion: 2\nguid: {guid}\n", encoding="utf-8"
            )

    def run_cli(self, status, *flags):
        result = subprocess.run(
            [*CLI, "--json", *flags, str(self.before), str(self.after)],
            capture_output=True, encoding="utf-8", timeout=20,
        )
        self.assertEqual(result.returncode, status, result.stdout + result.stderr)
        if status == 2:
            self.assertEqual(result.stdout, "")
            self.assertTrue(result.stderr.startswith("unity-meta-drift:"))
            return result.stderr
        report = json.loads(result.stdout)
        self.assertEqual(report["schemaVersion"], 1)
        self.assertEqual(report["errors"], sum(f["severity"] == "error" for f in report["findings"]))
        return report["findings"]

    def test_identical_with_folder_and_uppercase_guid(self):
        for root in (self.before, self.after):
            self.asset(root, "Props", A, folder=True)
        self.asset(self.before, "Props/prefab.prefab", B)
        self.asset(self.after, "Props/prefab.prefab", B.upper())
        self.assertEqual(self.run_cli(0), [])

    def test_rename_preserves_file_and_folder_guid(self):
        for root, folder in ((self.before, "Old"), (self.after, "New")):
            self.asset(root, folder, A, folder=True)
            self.asset(root, folder + "/Box.prefab", B)
        findings = self.run_cli(0)
        self.assertEqual([(f["code"], f["beforePath"], f["afterPath"]) for f in findings],
                         [("guid-moved", "Old", "New"), ("guid-moved", "Old/Box.prefab", "New/Box.prefab")])

    def test_path_preserving_guid_drift(self):
        self.asset(self.before, "Box.prefab", A)
        self.asset(self.after, "Box.prefab", B)
        [f] = self.run_cli(1)
        self.assertEqual((f["code"], f["beforeGuid"], f["afterGuid"]), ("guid-changed", A, B))

    def test_same_guid_swaps_are_blocking_at_old_paths(self):
        for root, one, two in ((self.before, A, B), (self.after, B, A)):
            self.asset(root, "one.txt", one)
            self.asset(root, "two.txt", two)
        results = self.run_cli(1)
        self.assertEqual([f["code"] for f in results],
                         ["guid-changed", "guid-changed", "guid-moved", "guid-moved"])

    def test_removed_can_be_allowed_but_additions_are_info(self):
        self.asset(self.before, "Removed.txt", A)
        self.asset(self.after, "New.txt", B)
        self.assertEqual([f["code"] for f in self.run_cli(1)], ["identity-removed", "identity-added"])
        self.assertEqual([f["severity"] for f in self.run_cli(0, "--allow-removed")], ["info", "info"])

    def test_missing_orphan_and_invalid_even_when_removals_allowed(self):
        self.asset(self.after, "Missing.txt", None)
        self.asset(self.after, "Bad.txt", "garbage")
        (self.after / "Orphan.png.meta").write_text(f"guid: {C}\n", encoding="utf-8")
        findings = self.run_cli(1, "--allow-removed")
        self.assertEqual([f["code"] for f in findings], ["invalid-guid", "missing-meta", "orphan-meta"])

    def test_duplicate_guid_does_not_create_move(self):
        self.asset(self.before, "Old.txt", A)
        self.asset(self.after, "New.txt", A)
        self.asset(self.after, "Another.txt", A)
        [f] = self.run_cli(1)
        self.assertEqual((f["code"], f["paths"]), ("duplicate-guid", ["Another.txt", "New.txt"]))

    def test_nested_importer_guid_ignored(self):
        self.asset(self.before, "Valid.txt", A)
        self.asset(self.after, "Valid.txt", A)
        (self.after / "Valid.txt.meta").write_text(
            f"guid: {A.upper()} # comment\nImporter:\n  guid: {B}\n", encoding="utf-8-sig"
        )
        self.assertEqual(self.run_cli(0), [])

    def test_zero_and_repeated_top_level_guid_are_invalid(self):
        self.asset(self.after, "Zero.txt", "0" * 32)
        self.asset(self.after, "Repeated.txt", A)
        with (self.after / "Repeated.txt.meta").open("a", encoding="utf-8") as meta:
            meta.write(f"guid: {B}\n")
        self.assertEqual([f["code"] for f in self.run_cli(1)], ["invalid-guid", "invalid-guid"])

    def test_file_to_folder_is_blocking(self):
        self.asset(self.before, "Same", A)
        self.asset(self.after, "Same", A, folder=True)
        [f] = self.run_cli(1)
        self.assertEqual(f["code"], "kind-changed")

    def test_baseline_corruption_is_blocking(self):
        self.asset(self.before, "Box.txt", None)
        self.asset(self.after, "Box.txt", D)
        [f] = self.run_cli(1)
        self.assertEqual((f["tree"], f["code"]), ("baseline", "missing-meta"))

    def test_case_collisions_detected_on_case_sensitive_host(self):
        self.asset(self.after, "Prop.txt", A)
        if (self.after / "prop.txt").exists():
            self.skipTest("case-insensitive filesystem cannot create fixture")
        self.asset(self.after, "prop.txt", B)
        errors = [f for f in self.run_cli(1) if f["severity"] == "error"]
        self.assertEqual([(f["code"], f["paths"]) for f in errors],
                         [("case-collision", ["Prop.txt", "prop.txt"])])

    def test_ignored_names_do_not_create_findings(self):
        (self.after / ".cache").mkdir()
        (self.after / "HiddenFolder~").mkdir()
        (self.after / "CVS").mkdir()
        (self.after / ".cache" / "noise.txt").write_text("synthetic")
        self.assertEqual(self.run_cli(0), [])

    def test_reparse_output_is_an_error_not_a_clean_partial_scan(self):
        try:
            os.symlink(self.before, self.after / "Link", target_is_directory=True)
        except (OSError, NotImplementedError):
            self.skipTest("symlinks unavailable")
        self.assertIn("link or reparse point", self.run_cli(2))

    def test_nonexistent_root_is_usage_failure(self):
        self.after.rmdir()
        self.assertIn("candidate root", self.run_cli(2))


if __name__ == "__main__":
    unittest.main(verbosity=2)
