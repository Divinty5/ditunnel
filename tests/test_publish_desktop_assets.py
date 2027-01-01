import copy
import hashlib
import importlib.util
import pathlib
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('desktop_assets', pathlib.Path(__file__).resolve().parents[1] / 'scripts' / 'Publish-DesktopAssets.py')
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
TAG = 'v0.7.7-compat.2'
COMMIT = 'a' * 40


class DesktopAssetTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = pathlib.Path(self.temp.name)
        for artifact, suffixes in module.ARTIFACTS.items():
            directory = self.root / artifact
            directory.mkdir()
            (directory / 'source-commit.txt').write_text(COMMIT)
            for suffix in suffixes:
                name = f'Di-Tunnel-{TAG[1:]}-{suffix}'
                file = directory / name
                file.write_bytes(suffix.encode())
                (directory / (name + '.sha256')).write_text(f'{hashlib.sha256(file.read_bytes()).hexdigest()}  {name}\n')

    def test_exact_files(self):
        files = module.validate_artifacts(self.root, TAG, COMMIT)
        self.assertEqual(len(files), 10)
        self.assertTrue(all('apk' not in name for name in files))

    def test_reject_wrong_commit(self):
        (self.root / 'windows-package' / 'source-commit.txt').write_text('b' * 40)
        with self.assertRaises(ValueError):
            module.validate_artifacts(self.root, TAG, COMMIT)

    def test_reject_bad_checksum(self):
        (self.root / 'windows-package' / f'Di-Tunnel-{TAG[1:]}-Setup-x64.exe').write_bytes(b'tampered')
        with self.assertRaises(ValueError):
            module.validate_artifacts(self.root, TAG, COMMIT)

    def test_draft_and_existing_assets(self):
        files = module.validate_artifacts(self.root, TAG, COMMIT)
        release = {'id': 42, 'tag_name': TAG, 'draft': True, 'prerelease': True, 'assets': []}
        self.assertEqual(module.verify_existing(release, TAG, '42', files), set())
        name, (_, size, digest) = next(iter(files.items()))
        release['assets'] = [{'name': name, 'size': size, 'state': 'uploaded', 'digest': 'sha256:' + digest}]
        self.assertEqual(module.verify_existing(release, TAG, '42', files), {name})
        for changed in ('id', 'tag_name', 'draft', 'digest'):
            mutated = copy.deepcopy(release)
            if changed == 'digest':
                mutated['assets'][0]['digest'] = 'sha256:' + '0' * 64
            else:
                mutated[changed] = {'id': 43, 'tag_name': 'v0.7.8', 'draft': False}[changed]
            with self.assertRaises(ValueError):
                module.verify_existing(mutated, TAG, '42', files)


if __name__ == '__main__':
    unittest.main()
