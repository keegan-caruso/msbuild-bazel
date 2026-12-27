"""Exercise SDK pack artifact declarations and the actual extraction command."""
import ast
import json
import sys
from pathlib import Path
from types import SimpleNamespace


def layout(root, packs, native_aot, split_frameworks=False, sdk_version="", sdk_files=None,
           sdk_directories=None, managed_only=False, keep_dotnet_tools=False, lean=()):
    """Run the Starlark implementation's Python-compatible body with action capture."""
    source = (Path(__file__).parents[2] / 'msbuild/source_sdk/source_action.bzl').read_text()
    node = next(node for node in ast.parse(source).body
                if isinstance(node, ast.FunctionDef) and node.name == '_sdk_layout')
    namespace = dict(depset=list, DefaultInfo=lambda **kw: kw, OutputGroupInfo=lambda **kw: kw,
                     fail=lambda message: (_ for _ in ()).throw(ValueError(message)))
    exec(compile(ast.Module(body=[node], type_ignores=[]), 'source_action.bzl', 'exec'), namespace)
    calls = []
    def declare(name):
        path = root / name
        return SimpleNamespace(path=str(path), dirname=str(path.parent))
    ctx = SimpleNamespace(label=SimpleNamespace(name='layout'),
                          attr=SimpleNamespace(lean_format_exclusions=list(lean), managed_only=managed_only, keep_dotnet_tools=keep_dotnet_tools,
                                               pack_names=packs, native_aot_packs=native_aot,
                                               split_frameworks=split_frameworks, packages={},
                                               sdk_version=sdk_version, sdk_files=sdk_files or [],
                                               sdk_directories=sdk_directories or []),
                          file=SimpleNamespace(archive=declare('sdk.tar.gz')),
                          files=SimpleNamespace(packages=[]),
                          actions=SimpleNamespace(declare_file=declare, declare_directory=declare,
                                                  run_shell=lambda **kw: calls.append(kw)))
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
