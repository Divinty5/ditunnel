from pathlib import Path
import shutil
import subprocess
import sys
import unittest

sys.path.insert(0, str(Path(__file__).parents[1]))
from linux_package_version import debian_version


class LinuxPackageVersionTests(unittest.TestCase):
    def test_release_labels(self):
        self.assertEqual("0.7.6", debian_version("0.7.6"))
        self.assertEqual("0.7.6-wi-fi.2-1", debian_version("0.7.6-wi-fi.2"))
        self.assertEqual("0.7.6-crash.10-1", debian_version("0.7.6-crash.10"))

    def test_invalid_labels(self):
        for label in ("", "0.7.6-", "0.7.6-wi-fi..2", "0.7.6-../x", "0.7.6;echo", "0.7.6-rc.1\n"):
            with self.subTest(label=label), self.assertRaises(ValueError):
                debian_version(label)

    @unittest.skipUnless(shutil.which("dpkg"), "dpkg is required")
    def test_package_manager_accepts_upgrade_order(self):
        versions = ("0.7.5", "0.7.5-wi-fi.2", "0.7.6", "0.7.6-crash.4", "0.7.6-crash.10", "0.7.7")
        for older, newer in zip(versions, versions[1:]):
            with self.subTest(older=older, newer=newer):
                subprocess.run(["dpkg", "--compare-versions", debian_version(older), "lt", debian_version(newer)], check=True)
