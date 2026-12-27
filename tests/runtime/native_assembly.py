"""Share native tool pins, compiler checks and sandbox policy with the managed driver."""
import json
from pathlib import Path
import sys

from native_environment import build_prefix, load_catalog, sdk_account_check
from system_bwrap import select_sandbox


if __name__ == '__main__':
    command, *args = sys.argv[1:]
    if command == 'sandbox':
        print(select_sandbox(Path(args[0]), system_bwrap=True))
    elif command == 'inputs':
        sys.path.insert(0, str(Path(__file__).absolute().parents[2] / 'scripts'))
        from source_runtime.recipes import deb_http_file_stanzas

        arch, kind = args
        sdk = kind == 'sdk'
        catalog = load_catalog(arch, sdk=sdk)
        stanzas, packages = deb_http_file_stanzas(catalog['packages'], 'native_', arch)
        print(json.dumps(dict(catalog=json.dumps(catalog, indent=2), count=len(catalog['packages']),
                              stanzas=stanzas, packages=json.dumps(packages), prefix=build_prefix(arch),
                              accounts=sdk_account_check() if sdk else '')))
    else:
        raise ValueError('Expected inputs or sandbox')
