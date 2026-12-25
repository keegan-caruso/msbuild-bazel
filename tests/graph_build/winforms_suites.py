"""Run pinned Windows x64 WinForms tests with upstream products and the source runtime pack."""
from desktop_suites import Suite, arguments, run
from winforms_compare import verified_runtime

PRIMITIVES = 'System.Windows.Forms.Primitives'
CORE = 'System.Private.Windows.Core'
# Source products copied to these test directories by the D02 solution build.
SUITES = {
    PRIMITIVES: [PRIMITIVES, CORE, 'Accessibility', 'System.Drawing.Common',
                 'System.Private.Windows.GdiPlus', 'System.Windows.Forms'],
    CORE: [CORE],
}
D02 = dict(total=1345, succeeded=1323, skipped=22, failed=0, unrun=0)


def suites(args):
    targets = verified_runtime(args.bin)
    pack = args.bin / 'forms_packs.runtime/runtimes/win-x64/lib/net11.0'
    for product, names in SUITES.items():
        source = args.upstream / (product + '.Tests') / 'Release/net11.0-windows7.0'
        owners = {name + '.dll': args.upstream / name / 'Release/net11.0' / (name + '.dll') for name in names}
        replacements = {path: (pack / path, sha) for path, sha in targets.items()
                        if path in owners or ('/' in path and (source / path).is_file())}
        yield Suite(product, source, names, owners, replacements, D02 if product == PRIMITIVES else None)


if __name__ == '__main__':
    args = arguments(__doc__)
    run(args, suites(args))
