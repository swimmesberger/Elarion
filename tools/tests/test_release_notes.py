"""The release notes `scripts/release.mjs notes` prints: GitHub refuses a release body over 125,000 characters."""
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent.parent
LIMIT = 125_000


@unittest.skipUnless(shutil.which("node"), "node is not installed")
class ReleaseNotes(unittest.TestCase):
    def notes(self, section):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "scripts").mkdir()
            shutil.copy(REPO / "scripts" / "release.mjs", root / "scripts")
            (root / "CHANGELOG.md").write_text(
                f"# Changelog\n\n## [Unreleased]\n\n## [1.2.0] - 2026-01-02\n\n{section}\n\n## [1.1.0] - 2026-01-01\n\nold\n\n"
                "[Unreleased]: https://github.com/owner/name/compare/v1.2.0...HEAD\n", encoding="utf-8")
            return subprocess.run(["node", "scripts/release.mjs", "notes", "1.2.0"], cwd=root, capture_output=True, text=True)

    def test_a_section_that_fits_is_printed_whole(self):
        section = "Read this first.\n\n### Added\n- one"
        self.assertEqual(self.notes(section).stdout, section + "\n")

    def test_a_section_over_the_limit_becomes_its_introduction_and_a_link(self):
        result = self.notes("Read this first.\n\n### Added\n" + "- an entry\n" * 20_000)

        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertLess(len(result.stdout), LIMIT)
        self.assertTrue(result.stdout.startswith("Read this first.\n\n"))
        self.assertIn("https://github.com/owner/name/blob/v1.2.0/CHANGELOG.md", result.stdout)
        self.assertNotIn("- an entry", result.stdout)

    def test_an_introduction_over_the_limit_is_an_error(self):
        result = self.notes("x" * LIMIT + "\n\n### Added\n- one")

        self.assertNotEqual(result.returncode, 0)
        self.assertIn("too long", result.stderr)


if __name__ == "__main__":
    unittest.main()
