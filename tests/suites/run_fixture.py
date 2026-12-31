"""Give each Python test a physical, writable copy of just its declared fixture files."""
import os
from pathlib import Path
import shutil
import sys
import unittest


def main():
    script, *files = sys.argv[1:]
    tmp = Path(os.environ['TEST_TMPDIR']).resolve()
    root = tmp / 'fixture'
    for source in map(Path, files):
        if source.is_absolute() or '..' in source.parts:
            raise ValueError(f'Expected a workspace-relative input: {source}')
        target = root / source
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, target)
        shutil.copymode(source, target)
    os.environ.update(HOME=str(tmp), TMPDIR=str(tmp), TMP=str(tmp), TEMP=str(tmp))
    os.chdir(root)
    script = root / script
    sys.path[:0] = [str(script.parent), str(root)]
    sys.argv = [str(script)]
    suite = unittest.defaultTestLoader.discover(str(script.parent), pattern=script.name)
    if not suite.countTestCases():
        raise SystemExit(f'No tests in {script.name}')
    result = unittest.TextTestRunner(verbosity=2).run(suite)
    raise SystemExit(0 if result.wasSuccessful() else 1)


if __name__ == '__main__':
    main()
