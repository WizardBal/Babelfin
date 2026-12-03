import json
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

ROOT = Path(__file__).resolve().parents[2]
with patch.object(sys, 'path', [str(ROOT / 'tools/rig'), *sys.path]):
    catalog = runpy.run_path(str(ROOT / 'tools/rig/catalog.py'))


class CatalogPackageTests(unittest.TestCase):
    def test_catalog_accepts_only_the_five_flat_release_members(self):
        meta = json.dumps({'version': '1.2.3.4', 'guid': catalog['GUID'], 'name': 'Babelfin'})
        original = {catalog['DLL']: b'dll fixture', 'LICENSE': b'license fixture',
                    'NOTICE': b'provenance fixture', 'logo.png': b'logo fixture', 'meta.json': meta}
        with tempfile.TemporaryDirectory(prefix='babelfin-catalog-package-') as folder:
            package = Path(folder) / 'release.zip'
            def write(files):
                with zipfile.ZipFile(package, 'w') as archive:
                    for name, contents in files.items():
                        archive.writestr(name, contents)
            write(original)
            self.assertEqual('1.2.3.4', catalog['load_package'](package)['version'])
            for changed in ({k: v for k, v in original.items() if k != 'NOTICE'},
                            {**original, 'extra.txt': b'no'},
                            {**original, 'NOTICE': b''}):
                with self.subTest(names=list(changed)):
                    write(changed)
                    with self.assertRaises(catalog['AcceptanceError']):
                        catalog['load_package'](package)

    def test_catalog_manifest_may_carry_older_releases_after_the_final_one(self):
        package = {'version': '1.2.3.4', 'md5': '0' * 32, 'meta': {'targetAbi': '12.0.0.0'}}
        def release(version, checksum):
            return {'version': version, 'checksum': checksum, 'targetAbi': '12.0.0.0',
                    'sourceUrl': f'https://example.invalid/Babelfin-{version}.zip'}
        with tempfile.TemporaryDirectory(prefix='babelfin-catalog-manifest-') as folder:
            path = Path(folder) / 'manifest.json'
            def write(versions):
                path.write_text(json.dumps([{'guid': catalog['GUID'], 'name': 'Babelfin', 'versions': versions}]),
                                encoding='utf-8')
            write([release('1.2.3.4', '0' * 32), release('1.0.0.0', '1' * 32)])
            manifest, _ = catalog['load_manifest'](path, package)
            self.assertEqual(['1.2.3.4', '1.0.0.0'], [r['version'] for r in manifest[0]['versions']])
            for versions in ([], [release('1.0.0.0', '1' * 32), release('1.2.3.4', '0' * 32)],
                             [release('1.2.3.4', '0' * 32), release('1.0.0.0', '1' * 32), release('1.0.0.0', '1' * 32)]):
                with self.subTest(versions=[r['version'] for r in versions]):
                    write(versions)
                    with self.assertRaises(catalog['AcceptanceError']):
                        catalog['load_manifest'](path, package)


if __name__ == '__main__':
    unittest.main()
