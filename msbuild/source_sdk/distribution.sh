#!/usr/bin/env bash
# Stage the complete installer and its consumer pin for an authenticated CI upload.
set -euo pipefail
if [[ $# != 6 ]]; then
    echo 'Usage: bazelisk run @candidate//:distribution -- BASE_URL NEW_DIRECTORY' >&2
    exit 2
fi
archive=$1 rid=$2 sdk=$3 runtime=$4 base=${5%/} out=$6
# Never copy userinfo, signed query strings or fragments into a checked-in pin.
if ! [[ $base =~ ^(https://[A-Za-z0-9.-]+|http://127\.0\.0\.1)(:[0-9]+)?(/[A-Za-z0-9._~/-]*)?$ ]]; then
    echo 'Expected an HTTPS artifact URL without credentials, or HTTP on 127.0.0.1 for local testing' >&2
    exit 2
fi
if [[ $out != /* ]]; then out=${BUILD_WORKING_DIRECTORY:-$PWD}/$out; fi
name=dotnet-sdk-$sdk-$rid.tar.gz
mkdir "$out"
cp "$archive" "$out/$name"
if command -v sha512sum >/dev/null; then
    digest=$(sha512sum < "$out/$name")
else
    digest=$(shasum -a 512 < "$out/$name")
fi
cat > "$out/releases.json" <<EOF
{
  "releases": [{
    "sdk": {
      "version": "$sdk",
      "runtime-version": "$runtime",
      "files": [{
        "rid": "$rid",
        "name": "$name",
        "url": "$base/$name",
        "hash": "${digest%% *}"
      }]
    }
  }]
}
EOF
