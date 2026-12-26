"""Give each test a physical, writable copy of just its declared fixture files."""
import argparse
import os
from pathlib import Path
import runpy
import shutil
import sys
import unittest


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--source', required=True)
    parser.add_argument('--unittest', action='store_true')
    parser.add_argument('--dotnet', type=Path)
    parser.add_argument('--tool', nargs=2, action='append', default=[])
    parser.add_argument('files', nargs='+', type=Path)
    args = parser.parse_args()
    tmp = Path(os.environ['TEST_TMPDIR']).resolve()
    # Child scripts import their own siblings and use the declared interpreter.
    os.environ.pop('PYTHONSAFEPATH', None)
    commands = tmp / 'commands'
    commands.mkdir()
    (commands / 'python3').symlink_to(sys.executable)
    os.environ['PATH'] = str(commands) + os.pathsep + os.environ['PATH']
    root = tmp / 'fixture'
    for source in args.files:
        if source.is_absolute() or '..' in source.parts:
            raise ValueError(f'Expected a workspace-relative input: {source}')
        target = root / source
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, target)
        shutil.copymode(source, target)
    if args.dotnet:
        sdk = str(args.dotnet.resolve(strict=True).parent)
        os.environ.update(DOTNET_ROOT=sdk, RULES_MSBUILD_DOTNET_ROOT=sdk,
                          DOTNET_CLI_HOME=str(tmp), NUGET_PACKAGES=str(tmp / 'packages'),
                          DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_NOLOGO='1',
                          DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1', MSBUILDUSESERVER='0',
                          DOTNET_CLI_USE_MSBUILD_SERVER='false')
    for name, directory in args.tool:
        dll = Path(directory, name + '.dll').resolve(strict=True)
        os.environ['RULES_MSBUILD_' + name.upper()] = str(dll)
    os.environ.update(HOME=str(tmp), TMPDIR=str(tmp), TMP=str(tmp), TEMP=str(tmp))
    os.chdir(root)
    script = root / args.source
    sys.path[:0] = [str(script.parent), str(root)]
    sys.argv = [str(script)]
    if args.unittest:
        suite = unittest.defaultTestLoader.discover(str(script.parent), pattern=script.name)
        if not suite.countTestCases():
            raise SystemExit(f'No tests in {script.name}')
        result = unittest.TextTestRunner(verbosity=2).run(suite)
        raise SystemExit(0 if result.wasSuccessful() else 1)
    runpy.run_path(str(script), run_name='__main__')


if __name__ == '__main__':
    main()
