import hashlib
import importlib.util
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET
import zipfile

spec = importlib.util.spec_from_file_location('prepared', Path(__file__).parents[1] / 'prepared-dependencies.py')
check = importlib.util.module_from_spec(spec)
spec.loader.exec_module(check)


class PreparedDependenciesTests(unittest.TestCase):
    def test_frozen_input_and_exact_mappings(self):
        with tempfile.TemporaryDirectory() as d, patch.dict(os.environ, {'BOUTQUIN_PREPARED_FEED': d}):
            feed = Path(d)
            archive = feed / 'package.nupkg'
            archive.write_bytes(b'original')
            item = {'id': 'Boutquin.MarketData.Abstractions', 'file': archive.name,
                    'sha256': hashlib.sha256(archive.read_bytes()).hexdigest()}
            config = feed / 'nuget.config'
            check.write_config(config, [item])
            xml = ET.parse(config)
            mappings = {s.get('key'): [p.get('pattern') for p in s] for s in xml.findall('.//packageSource')}
            self.assertEqual({'prepared': [item['id']], 'nuget.org': ['*']}, mappings)
            self.assertEqual(str(feed.resolve()), check.source(item))
            archive.write_bytes(b'substituted')
            with self.assertRaisesRegex(ValueError, 'Prepared archive bytes changed'):
                check.verify(item, archive)

    def test_public_signing_requires_verifier_and_exact_payload(self):
        with tempfile.TemporaryDirectory() as d, patch.dict(os.environ, {}, clear=True):
            path = Path(d) / 'package.nupkg'
            item = {'id': 'example', 'sha256': '0' * 64,
                    'payloadSha256': {'payload': hashlib.sha256(b'original').hexdigest()}}
            for signed, payload in ((False, b'original'), (True, b'changed'), (True, b'original')):
                with zipfile.ZipFile(path, 'w') as archive:
                    archive.writestr('payload', payload)
                    if signed:
                        archive.writestr('.signature.p7s', b'test-signature')
                with patch.object(check.subprocess, 'run') as verifier:
                    if signed and payload == b'original':
                        self.assertEqual(path.read_bytes(), check.verify(item, path))
                    else:
                        with self.assertRaises(ValueError):
                            check.verify(item, path)
                    verifier.assert_called_once()
                with patch.object(check.subprocess, 'run', side_effect=subprocess.CalledProcessError(1, 'verify')):
                    with self.assertRaises(subprocess.CalledProcessError):
                        check.verify(item, path)

    def test_private_feed_archive_is_bound_to_its_locked_bytes(self):
        with tempfile.TemporaryDirectory() as d, patch.dict(os.environ, {}, clear=True):
            path = Path(d) / 'package.nupkg'
            path.write_bytes(b'original')
            item = {'id': 'example', 'packageSource': check.PRIVATE_FEED, 'sha256': hashlib.sha256(b'original').hexdigest()}
            self.assertEqual(b'original', check.verify(item, path))
            path.write_bytes(b'substituted')
            with self.assertRaisesRegex(ValueError, 'archive bytes changed'):
                check.verify(item, path)

    def test_ci_configuration_refuses_inputs_from_another_source(self):
        with tempfile.TemporaryDirectory() as d:
            lock = {'preparedPackages': [{'packageSource': check.PRIVATE_FEED}]}
            check.configure_ci(Path(d) / 'accepted.config', lock)
            self.assertEqual((check.ROOT / 'nuget.ci.config').read_bytes(), (Path(d) / 'accepted.config').read_bytes())
            lock['preparedPackages'].append({'packageSource': '/Users/someone/feed'})
            with self.assertRaisesRegex(ValueError, 'private feed'):
                check.configure_ci(Path(d) / 'refused.config', lock)

    def test_download_does_not_forward_the_credential(self):
        env = {'NuGetPackageSourceCredentials_github': 'Username=user;Password=secret=='}
        with patch.dict(os.environ, env), patch.object(check.urllib.request, 'urlopen') as opened:
            check.download({'id': 'A', 'version': '1.0.0-rc.1', 'file': 'A.1.0.0-rc.1.nupkg'})
        request = opened.call_args.args[0]
        self.assertNotIn('Authorization', request.headers)
        self.assertIn('Authorization', request.unredirected_hdrs)
