#!/usr/bin/env python3
"""Verify sealed prepublication inputs or their signed, payload-identical public form."""
import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import subprocess
import urllib.request
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[1]
PRIVATE_FEED = 'https://nuget.pkg.github.com/boutquin/index.json'


def candidate_feed():
    value = os.environ.get('BOUTQUIN_PREPARED_FEED')
    return Path(value).resolve() if value else None


def source(item):
    feed = candidate_feed()
    return str(feed) if feed else item['packageSource']


def is_sealed(item):
    """Private inputs carry no nuget.org signature; their exact archive hash is the check."""
    return candidate_feed() is not None or item.get('packageSource') == PRIVATE_FEED


def verify(item, path):
    content = path.read_bytes()
    digest = hashlib.sha256(content).hexdigest()
    if is_sealed(item):
        if digest != item['sha256']:
            raise ValueError('Prepared archive bytes changed: ' + item['id'])
    else:
        # Repository signing changes the ZIP, but must leave every original entry intact.
        subprocess.run(['dotnet', 'nuget', 'verify', str(path), '--all'], check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.STDOUT)
        with zipfile.ZipFile(path) as archive:
            names = archive.namelist()
            if len(names) != len(set(names)) or '.signature.p7s' not in names:
                raise ValueError('Invalid signed archive inventory')
            actual = {n: hashlib.sha256(archive.read(n)).hexdigest()
                      for n in names if n != '.signature.p7s'}
            if actual != item['payloadSha256']:
                raise ValueError('Signed package payload differs from sealed input: ' + item['id'])
    return content


def write_config(path, items):
    feed = candidate_feed()
    if feed is None:
        raise ValueError('Set BOUTQUIN_PREPARED_FEED for private qualification')
    for item in items:
        verify(item, feed / item['file'])
    root = ET.Element('configuration')
    sources = ET.SubElement(root, 'packageSources')
    ET.SubElement(sources, 'clear')
    ET.SubElement(sources, 'add', key='prepared', value=str(feed))
    ET.SubElement(sources, 'add', key='nuget.org', value='https://api.nuget.org/v3/index.json')
    mappings = ET.SubElement(root, 'packageSourceMapping')
    prepared = ET.SubElement(mappings, 'packageSource', key='prepared')
    for item in items:
        ET.SubElement(prepared, 'package', pattern=item['id'])
    public = ET.SubElement(mappings, 'packageSource', key='nuget.org')
    ET.SubElement(public, 'package', pattern='*')
    with path.open('xb') as stream:
        ET.ElementTree(root).write(stream, encoding='utf-8', xml_declaration=True)


def download(item):
    """Read one locked archive from the private feed with the restore credentials."""
    fields = dict(part.split('=', 1) for part in os.environ['NuGetPackageSourceCredentials_github'].split(';'))
    basic = base64.b64encode(f"{fields['Username']}:{fields['Password']}".encode()).decode()
    request = urllib.request.Request(f"{PRIVATE_FEED.removesuffix('/index.json')}/download/{item['id']}/{item['version']}/{item['file']}")
    # Never forward the credential to the storage host behind the redirect.
    request.add_unredirected_header('Authorization', 'Basic ' + basic)
    with urllib.request.urlopen(request) as response:
        return response.read()


def configure_ci(path, lock):
    """The committed CI configuration already names every source; refuse inputs from anywhere else."""
    if any(item['packageSource'] != PRIVATE_FEED for item in lock.get('preparedPackages', [])):
        raise ValueError('Prepared packages must come from the private feed')
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open('xb') as stream:
        stream.write((ROOT / 'nuget.ci.config').read_bytes())


if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__)
    modes = p.add_mutually_exclusive_group(required=True)
    modes.add_argument('--config', type=Path)
    modes.add_argument('--ci-config', type=Path)
    a = p.parse_args()
    lock = json.loads((ROOT / 'dependency-source.json').read_text())
    if a.ci_config:
        configure_ci(a.ci_config, lock)
    else:
        write_config(a.config, lock['preparedPackages'])
    print('PASS: dependency source configuration prepared')
