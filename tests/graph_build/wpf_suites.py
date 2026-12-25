"""Compare WPF .NET 11 x64 unit tests with upstream products and the graph's runtime pack."""
import json
from pathlib import Path

from desktop_suites import Suite, arguments, run
from winforms_source import digest

# Exact managed owner sets copied into the three test directories in run 50565416811.
COMMON = ['DirectWriteForwarder', 'PresentationCore', 'System.Windows.Primitives', 'System.Xaml', 'WindowsBase']
SUITES = {
    'System.Xaml': ['System.Xaml'],
    'WindowsBase': COMMON + ['PresentationFramework', 'UIAutomationTypes'],
    'PresentationCore': COMMON + ['PresentationFramework-SystemDrawing'],
}
D02 = {
    'System.Xaml': dict(total=2394, succeeded=2394, skipped=0, failed=0, unrun=0),
    'WindowsBase': dict(total=21016, succeeded=21014, skipped=2, failed=0, unrun=0),
}


def members(product, contract):
    for name in SUITES[product]:
        prefix = name + '/x64/Release/net11.0/'
        yield name + '.dll', [prefix + name + '.dll']
        if name in contract['satellites']:
            for culture in contract['cultures']:
                file = culture + '/' + name + '.resources.dll'
                yield file, [prefix + file]
    for file, paths in contract['native'].items():
        if file != 'Ijwhost.dll' or 'DirectWriteForwarder' in SUITES[product]:
            yield file, paths


def suite(upstream, output, product, contract, manifest):
    tfm = 'net11.0' if product == 'System.Xaml' else 'net11.0-windows'
    source = upstream / (product + '.Tests') / 'x64/Release' / tfm
    graph = output / 'graph.graph/workspace/artifacts/bin'
    owners, replacements = {}, {}
    for file, paths in members(product, contract):
        role = 'native/' if file in contract['native'] else 'lib/net11.0/'
        key = 'runtimes/win-x64/' + role + file
        item = manifest.get(key, {})
        if item.get('paths') != paths or item.get('sha256') in contract['excludedCycles']:
            raise ValueError('Unexpected WPF pack owner: ' + key)
        if any(digest(graph / path) != item.get('sha256') for path in paths):
            raise ValueError('WPF owner differs from graph: ' + key)
        owners[file] = upstream / paths[0]
        replacements[file] = (output / 'wpf_packs.runtime' / key, item['sha256'])
    return Suite(product, source, SUITES[product], owners, replacements, D02.get(product))


if __name__ == '__main__':
    args = arguments(__doc__)
    contract = json.loads((Path(__file__).resolve().parents[1] / 'desktop/packs/wpf.json').read_text(encoding='utf-8'))
    manifest = json.loads((args.bin / 'wpf_packs.manifest.json').read_text(encoding='utf-8'))
    run(args, [suite(args.upstream, args.bin, product, contract, manifest) for product in SUITES])
