"""Exercise SDK pack artifact declarations and the actual extraction command."""
import json
import sys
from pathlib import Path
from types import SimpleNamespace

from starlark_fixture import Args, File, capture, load_function


def layout(root, packs, native_aot, split_frameworks=False, sdk_version="", sdk_files=None,
           sdk_directories=None, managed_only=False, keep_dotnet_tools=False, lean=(), archive="sdk.tar.gz", compressor=None):
    """Run the Starlark implementation's Python-compatible body with action capture."""
    rules = Path(__file__).parents[2]
    namespace = dict(SHELL_TOOLCHAIN="@rules_shell//shell:toolchain_type", depset=list, DefaultInfo=lambda **kw: kw, OutputGroupInfo=lambda **kw: kw,
                     MSBuildSdkLayoutInfo=SimpleNamespace,
                     fail=lambda message: (_ for _ in ()).throw(ValueError(message)))
    load_function(rules / 'msbuild/private/sdk_layout_files.bzl', 'sdk_prefix', namespace)
    load_function(rules / 'msbuild/private/sdk_layout_files.bzl', 'sdk_layout_info', namespace)
    load_function(rules / 'msbuild/source_sdk/source_action.bzl', '_sdk_layout', namespace)
    calls = []
    def declare(name):
        return File(root / name)
    ctx = SimpleNamespace(label=SimpleNamespace(name='layout'),
                          attr=SimpleNamespace(lean_format_exclusions=list(lean), managed_only=managed_only, keep_dotnet_tools=keep_dotnet_tools,
                                               pack_names=packs, native_aot_packs=native_aot,
                                               split_frameworks=split_frameworks, packages={},
                                               sdk_version=sdk_version, sdk_files=sdk_files or [],
                                               sdk_directories=sdk_directories or []),
                          file=SimpleNamespace(archive=declare(archive)),
                          executable=SimpleNamespace(compressor=declare(compressor) if compressor else None),
                          files=SimpleNamespace(packages=[]),
                          actions=SimpleNamespace(args=Args, declare_file=declare,
                                                  declare_directory=lambda name: File(root / name, directory=True),
                                                  run_shell=lambda **kw: capture(calls, **kw)))
    groups = namespace['_sdk_layout'](ctx)
    # Full, split, managed and lean gzip layouts all work without host Python.
    calls[0]['command'] = 'python3() { return 99; }\n' + calls[0]['command']
    return groups, calls[0]


if __name__ == '__main__':
    root = Path(sys.argv[1])
    try:
        groups, action = layout(root, **json.loads(sys.argv[2]))
    except ValueError as error:
        print(json.dumps(dict(error=str(error))))
    else:
        def names(items):
            return [str(Path(item.path).relative_to(root / 'layout')) for item in items]
        print(json.dumps(dict(files=names(groups[0]['files']), managed=names(groups[1]['managed']),
                              core=names(groups[1].get('core_runtime', [])), outputs=len(action['outputs']),
                              command=action['command'], arguments=action['arguments'], env=action['env'])))
