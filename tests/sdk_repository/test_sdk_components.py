"""Exercise the Starlark classifier with archive files and generated trees."""
from pathlib import Path
from types import SimpleNamespace
import unittest


def components(paths):
    namespace = dict(struct=SimpleNamespace,
                     depset=lambda items=(), transitive=(): list(items) + [i for group in transitive for i in group])
    source = Path(__file__).resolve().parents[2] / 'msbuild/private/sdk_components.bzl'
    exec(compile(source.read_text(), str(source), 'exec'), namespace)
    host = SimpleNamespace(path='layout/dotnet', dirname='layout')
    files = [host] + [SimpleNamespace(path='layout/' + p) for p in paths]
    return namespace['sdk_components'](host, files, '11.0.100')


class SdkComponents(unittest.TestCase):
    def test_archive_files(self):
        sdk = 'sdk/11.0.100/'
        normal = ['host/fxr', 'shared/Microsoft.NETCore.App/core.dll', sdk + 'NuGet.Build.Tasks.dll',
                  sdk + 'Sdks/a.targets', 'packs/Microsoft.NETCore.App.Ref/ref.dll', sdk + 'DotnetTools/link-target']
        compiler = sdk + 'Roslyn/bincore/csc.dll'
        optional = ['templates/app.nupkg', sdk + 'FSharp/fsc.dll', 'packs/Microsoft.DotNet.ILCompiler/tool']
        sets = components(normal + [compiler] + optional)
        paths = lambda files: {f.path.removeprefix('layout/') for f in files}
        self.assertEqual(paths(sets.runtime), {'dotnet', *normal[:2]})
        self.assertEqual(paths(sets.restore), {'dotnet', *normal})
        self.assertEqual(paths(sets.managed), {'dotnet', *normal, compiler})
        self.assertEqual(paths(sets.parts.optional), set(optional))

    def test_opaque_layout(self):
        for path in ('sdk', 'sdk/11.0.100/Roslyn', 'shared', 'packs', 'unrecognized'):
            sets = components([path])
            self.assertEqual(len(sets.restore), 2)
            self.assertEqual(sets.restore, sets.managed)
