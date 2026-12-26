"""Pinned source-runtime inputs and their Bazel repository declarations."""
import json

from .common import ROOT

RECIPE = ROOT / 'examples/source-runtime-app/source.json'
UBUNTU_ARCHIVE_PREFIX = 'https://archive.ubuntu.com/ubuntu/'
UBUNTU_SNAPSHOT_PREFIX = 'https://snapshot.ubuntu.com/ubuntu/20261115T000000Z/'


def read_recipe(architecture='arm64'):
    if architecture not in ('arm64', 'x64'):
        raise ValueError('Unsupported source-runtime architecture: ' + architecture)
    recipe = RECIPE if architecture == 'arm64' else RECIPE.with_name('source-x64.json')
    value = json.loads(recipe.read_text())
    if value['schemaVersion'] != 1 or value['platform'] != 'linux-' + architecture or value['sdk']['platform'] != value['platform']:
        raise ValueError('Unsupported source-runtime recipe')
    if value['sdk']['version'] != json.loads((ROOT / 'global.json').read_text())['sdk']['version']:
        raise ValueError('Source-runtime bootstrap SDK differs from the repository pin')
    return value


def deb_http_file_stanzas(items, repo_prefix, architecture):
    stanzas = []
    packages = {}
    for item in items:
        name = repo_prefix + item['name'].replace('-', '_').replace('+', 'p')
        # Ubuntu removes superseded builds from the live pool. The snapshot
        # matches the ARM64 catalog and Bazel checks the same digest for both.
        urls = [item['url']]
        if architecture == 'arm64' and item['url'].startswith(UBUNTU_ARCHIVE_PREFIX):
            urls.append(UBUNTU_SNAPSHOT_PREFIX + item['url'][len(UBUNTU_ARCHIVE_PREFIX):])
        stanzas.append('http_file(name=%s,urls=%s,sha256=%s,downloaded_file_path=%s)' % (
            json.dumps(name), json.dumps(urls), json.dumps(item['sha256']), json.dumps(item['name'] + '.deb')))
        packages['@' + name + '//file'] = item['sha256']
    return stanzas, packages
