import hashlib
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("country_geoip", Path(__file__).parents[1] / "Prepare-CountryGeoIp.py")
country = importlib.util.module_from_spec(spec)
spec.loader.exec_module(country)


class CountryGeoIpTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        (self.root / "eng").mkdir()
        self.data = b"synthetic pinned country database"
        (self.root / "eng/country-geoip-version.json").write_text(json.dumps(dict(
            version="202612012205", sha256=hashlib.sha256(self.data).hexdigest(), url="https://example.test/geoip.dat")))

    def test_clean_checkout_downloads_and_valid_cache_needs_no_network(self):
        with patch.object(country.urllib.request, "urlopen", return_value=io.BytesIO(self.data)) as download:
            destination = country.prepare(self.root)
            self.assertEqual(self.data, destination.read_bytes())
            download.assert_called_once()
        with patch.object(country.urllib.request, "urlopen", side_effect=AssertionError("Unexpected download")):
            self.assertEqual(destination, country.prepare(self.root))

    def test_bad_cache_is_replaced_only_after_verified_download(self):
        with patch.object(country.urllib.request, "urlopen", return_value=io.BytesIO(self.data)):
            destination = country.prepare(self.root)
        destination.write_bytes(b"corrupt cache")
        with patch.object(country.urllib.request, "urlopen", return_value=io.BytesIO(b"invalid download")):
            with self.assertRaisesRegex(RuntimeError, "SHA-256 mismatch"):
                country.prepare(self.root)
        self.assertEqual(b"corrupt cache", destination.read_bytes())
        self.assertEqual([], list(destination.parent.glob("*.download")))
        with patch.object(country.urllib.request, "urlopen", return_value=io.BytesIO(self.data)):
            self.assertEqual(self.data, country.prepare(self.root).read_bytes())


if __name__ == "__main__":
    unittest.main()
