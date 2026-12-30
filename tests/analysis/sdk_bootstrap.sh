#!/usr/bin/env bash
# Execute real emitted commands against a recording shell host, without .NET.
set -euo pipefail
commands="$PWD/$1"
source "$commands"
for file in graph_execution sdk_bootstrap sync_preparation; do
    grep -F 'DOTNET_ISOLATED_ENV' "msbuild/private/$file.bzl" >/dev/null
    grep -F 'shell_env_exports' "msbuild/private/$file.bzl" >/dev/null
done
grep -F 'PROGRAMFILES(X86)=' msbuild/private/defaults.bzl >/dev/null
grep -F 'windows_dotnet_shell_prelude' msbuild/private/graph_execution.bzl >/dev/null
grep -F 'args.set_param_file_format("multiline")' msbuild/private/sdk_bootstrap.bzl >/dev/null
grep -F 'args.use_param_file("%s", use_always = True)' msbuild/private/sdk_bootstrap.bzl >/dev/null
folder="$(mktemp -d "$TEST_TMPDIR/sdk-bootstrap.XXXXXX")"
trap 'rm -rf "$folder"' EXIT
export commands
for platform in posix windows; do
    for mapped in private mapped; do
        work="$folder/$platform-$mapped"
        mkdir -p "$work/SDK with spaces"
        cat > "$work/SDK with spaces/dotnet.exe" <<'HOST'
#!/usr/bin/env bash
set -euo pipefail
source "$commands"
check_environment
args=("$@")
test "${args[0]}" = build
test "${args[1]}" = "$native_prefix$work/repository with spaces/tools/Tool/Tool.csproj"
test "$DOTNET_ROOT" = "$native_prefix$work/SDK with spaces"
scratch="$DOTNET_CLI_HOME"
test "$scratch" = "$native_prefix$work/output with spaces/.bootstrap"
has_arg() { local arg; for arg in "$@"; do test "$arg" != "$expected" || return 0; done; return 1; }
for expected in "-p:Deterministic=true" "-p:BaseIntermediateOutputPath=$scratch/obj/" "-p:RestoreSources=$scratch/empty" "-p:RestoreConfigFile=$scratch/NuGet.Config"; do
    has_arg "${args[@]}"
done
expected=-o
has_arg "${args[@]}"
for ((i=0; i<${#args[@]}; ++i)); do
    if test "${args[i]}" = -o; then test "${args[i+1]}" = "$native_prefix$work/output with spaces"; fi
done
config="${scratch#C:/mapped}/NuGet.Config"
test "$(cat "$config")" = '<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>'
if test "$platform" = windows; then
    test "$MSYS2_ARG_CONV_EXCL" = '*'
    test "$USERPROFILE" = "$scratch"
    test "$APPDATA" = "$scratch/appdata"
    test "$LOCALAPPDATA" = "$scratch/localappdata"
    test "$PROGRAMFILES" = "$scratch/programfiles"
    test "$(printenv 'PROGRAMFILES(X86)')" = "$scratch/programfiles-x86"
    test "$NUGET_PACKAGES" = "$scratch/packages"
    test "$TEMP" = "$scratch"
    test "$TMP" = "$scratch"
    test "$SystemTemp" = "$scratch"
fi
if test "$mapped" = mapped; then
    expected="-p:PathMap=$scratch=/_/bootstrap%2C$native_prefix$work/repository with spaces=/_/rules_msbuild"
    has_arg "${args[@]}"
else
    test "$HOME" = "$scratch"
    test "$NUGET_PACKAGES" = "$scratch/packages"
fi
: > "$work/host-executed"
HOST
        chmod +x "$work/SDK with spaces/dotnet.exe"
        (
            cd "$work"
            native_prefix=''
            prefix=''
            if test "$platform" = windows; then
                native_prefix='C:/mapped'
                prefix=windows_
            fi
            # Exercise conversion while preserving executable paths for the shim.
            cygpath() { test "$1" = -am; printf 'C:/mapped%s\n' "$2"; }
            export -f cygpath
            export work platform mapped native_prefix
            unset MSYS2_ARG_CONV_EXCL
            env 'PROGRAMFILES(X86)=/ambient/programfiles-x86' bash -c 'source "$commands"; "fixture_$1" "SDK with spaces/dotnet.exe" "repository with spaces/tools/Tool/Tool.csproj" "output with spaces"' -- "$prefix${mapped}_bootstrap"
            test -f host-executed
            test ! -e "output with spaces/.bootstrap"
        )
    done
done
for newline in lf crlf; do
    work="$folder/$newline"
    mkdir -p "$work/SDK with spaces/sdk/11.0.101/space directory"
    (
        cd "$work"
        files=('SDK with spaces/dotnet.exe' 'SDK with spaces/sdk/11.0.101/space directory/reference file.dll')
        for file in "${files[@]}"; do printf '%s' "$file" > "$file"; done
        ending='\n'
        test "$newline" != crlf || ending='\r\n'
        printf "%s$ending" 'SDK with spaces' host.runtime "${files[@]}" > 'copy response file.params'
        fixture_runtime 'copy response file.params'
        printf "%s$ending" . root.runtime "./${files[0]}" > root.params
        fixture_runtime root.params
        cmp "${files[0]}" "root.runtime/${files[0]}"
        for file in "${files[@]}"; do cmp "$file" "host.runtime/${file#SDK with spaces/}"; done
    )
done

# Exercise the SDK's declared bootstrap RID and the portable apphost together.
base="$folder/pack compiler"
props="$base/sdk/11.0.101/Microsoft.NETCoreSdk.BundledVersions.props"
portable=11.0.1/runtimes/linux-arm64/native/apphost
mkdir -p "${props%/*}" "$base"/{host,shared,packs/Microsoft.AspNetCore.App.Ref}
mkdir -p "$folder"/{ref,runtime} "$folder/host/${portable%/*}"
touch "$base/dotnet"
echo apphost > "$folder/host/$portable"
chmod +x "$folder/host/$portable"
for rid in linux-arm64 debian.13-arm64 ubuntu.26.04-arm64 debian.13-x64 ../bad-arm64 missing duplicate; do
    output="$folder/packs-${rid##*/}"
    mkdir -p "$output"
    printf '  <NETCoreSdkRuntimeIdentifier>%s</NETCoreSdkRuntimeIdentifier>\r\n' "$rid" > "$props"
    case "$rid" in
        missing) : > "$props" ;;
        duplicate) printf '  <NETCoreSdkRuntimeIdentifier>%s</NETCoreSdkRuntimeIdentifier>\n' linux-arm64 debian.13-arm64 > "$props" ;;
    esac
    args=("$base" "$output" "$folder/ref" "$folder/runtime" "$folder/host")
    case "$rid" in
        linux-arm64|debian.13-arm64|ubuntu.26.04-arm64)
            fixture_packs "${args[@]}"
            pack="$output/packs/Microsoft.NETCore.App.Host"
            cmp "$folder/host/$portable" "$pack.linux-arm64/$portable"
            cmp "$folder/host/$portable" "$pack.$rid/11.0.1/runtimes/$rid/native/apphost"
            test -x "$pack.$rid/11.0.1/runtimes/$rid/native/apphost"
            ;;
        *)
            if fixture_packs "${args[@]}" 2>"$output/error"; then exit 1; fi
            grep -Fq NETCoreSdkRuntimeIdentifier "$output/error"
            ;;
    esac
done
