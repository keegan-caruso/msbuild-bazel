"""SDK source producer shared by the public toolchain and qualification workspaces."""

load("@rules_msbuild//msbuild:defs.bzl", "MSBuildRuntimeInfo")
load("@rules_msbuild//msbuild/private:sdk_bootstrap.bzl", "NATIVE_TOOLS", "bootstrap_project", "build_launcher")
load("@rules_msbuild//msbuild/private:sdk_layout_files.bzl", "sdk_layout_info")

NativeDriverInfo = provider("Compiled qualification driver and its execution SDK.", fields = ["runtime", "directory"])

def _native_driver(ctx):
    bootstrap = ctx.attr.driver_sdk[MSBuildRuntimeInfo]
    direct = getattr(bootstrap, "runfiles_host", None)
    if not direct:
        fail("driver_sdk must expose runfiles_host for in-place driver bootstrap")
    driver = ctx.actions.declare_directory(ctx.label.name + ".driver")
    bootstrap_project(
        ctx,
        direct.dotnet,
        ctx.file.driver_project,
        depset([ctx.file.driver_project, ctx.file.driver_source]),
        [driver],
        "SourceSdkDriver",
        path_map = True,
        launcher = build_launcher(ctx),
        sdk_files = direct.files,
    )
    return [DefaultInfo(files = depset([driver])), NativeDriverInfo(runtime = bootstrap, directory = driver)]

native_driver = rule(
    implementation = _native_driver,
    toolchains = [NATIVE_TOOLS],
    attrs = {
        "driver_sdk": attr.label(providers = [MSBuildRuntimeInfo], mandatory = True, cfg = "exec"),
        "driver_project": attr.label(allow_single_file = True, mandatory = True),
        "driver_source": attr.label(allow_single_file = True, mandatory = True),
    },
)

def _vmr_action(ctx, bootstrap, driver, report, outputs, mnemonic, message, stage = None, previous = []):
    inputs = [ctx.file.sources, ctx.file.bootstrap]
    tools = [driver, ctx.file.sandbox, ctx.file.native_tools]
    args = ctx.actions.args()
    args.add_all([driver], format_each = "%s/Driver.dll", expand_directories = False)
    args.add_all([ctx.file.sandbox, ctx.file.native_tools, ctx.file.sources, "/source/build-native.sh", report], expand_directories = False)
    args.add_all(outputs, expand_directories = False)
    args.add_all([ctx.file.bootstrap], before_each = "--bootstrap", expand_directories = False)
    if stage:
        inputs += previous
        tools.append(stage)
        args.add("--sdk-stage", stage)
        args.add_all(previous, before_each = "--sdk-input", expand_directories = False)
    if ctx.attr.direct_layout:
        args.add("--sdk-product")
    if ctx.attr.system_bwrap:
        args.add("--system-bwrap")
    direct = getattr(bootstrap, "runfiles_host", None)
    ctx.actions.run(
        executable = direct.dotnet if direct else bootstrap.directory.path + "/dotnet",
        arguments = [args],
        inputs = inputs,
        tools = depset(tools, transitive = [direct.files if direct else bootstrap.files]),
        outputs = outputs + [report],
        mnemonic = mnemonic,
        progress_message = message,
        execution_requirements = {"no-sandbox": "1", "no-remote-exec": "1", "block-network": "1"},
        env = {"LANG": "C.UTF-8"},
    )

def _source_sdk(ctx):
    driver_info = ctx.attr.driver[NativeDriverInfo]
    bootstrap = driver_info.runtime
    driver = driver_info.directory
    if ctx.attr.direct_layout:
        root = ctx.label.name + "/"
        products = [ctx.actions.declare_file(root + file) for file in ["dotnet", "dnx", "LICENSE.txt", "ThirdPartyNotices.txt"]]
        products += [ctx.actions.declare_directory(root + directory) for directory in ["host", "shared", "sdk", "packs", "sdk-manifests", "templates", "library-packs", "metadata"]]
        modes = ctx.actions.declare_file(ctx.label.name + ".generated/sdk.modes")
        outputs = products + [modes]
    else:
        products = [ctx.actions.declare_file(ctx.label.name + ".generated/sdk.tar.gz")]
        outputs = products
    previous = []
    reports = []
    if ctx.files.stages and (not ctx.attr.direct_layout or len(ctx.files.stages) != 2):
        fail("The staged SDK requires runtime and compiler scripts and a direct layout")
    stages = [(f.basename.removesuffix(".sh"), f) for f in ctx.files.stages]
    assemble = ctx.files.stages[-1] if stages else None
    if ctx.attr.split_fsharp:
        if len(stages) != 2:
            fail("split_fsharp requires the staged SDK")
        stages = stages[:1]
        for name in ["compiler", "fsharp"]:
            script = ctx.actions.declare_file(ctx.label.name + ".stages/" + name + ".sh")
            ctx.actions.expand_template(template = assemble, output = script, substitutions = {"component=all": "component=" + name})
            stages.append((name, script))

    for name, stage in stages:
        root = ctx.label.name + ".stages/" + name + "/"
        component = ctx.actions.declare_directory(root + name)
        report = ctx.actions.declare_file(root + "report.tar")
        _vmr_action(
            ctx,
            bootstrap,
            driver,
            report,
            [component],
            "SourceSdkComponent" + name.capitalize(),
            "Building VMR " + name + " dependencies",
            stage,
            # Both compiler branches require the runtime handoff only.
            previous[:1],
        )
        previous.append(component)
        reports.append(report)
    evidence = ctx.actions.declare_file(ctx.label.name + ".generated/result.tar")
    _vmr_action(
        ctx,
        bootstrap,
        driver,
        evidence,
        outputs,
        "SourceSdkAssemble" if previous else "SourceSdkBuild",
        "Building the SDK from VMR components" if previous else "Building the .NET SDK and runtime from source locally (one long action)",
        assemble,
        previous,
    )
    groups = {"evidence": depset([evidence]), "driver": depset([driver])}
    if previous:
        groups.update(components = depset(previous), profile = depset(reports + [evidence]))
    if ctx.attr.direct_layout:
        groups.update(dotnet = depset([products[0]]), modes = depset([outputs[-1]]))
    return [DefaultInfo(files = depset(products)), OutputGroupInfo(**groups)] + ([sdk_layout_info(products[0], products)] if ctx.attr.direct_layout else [])

_source_sdk_rule = rule(
    implementation = _source_sdk,
    attrs = {
        "direct_layout": attr.bool(),
        "split_fsharp": attr.bool(),
        "stages": attr.label_list(allow_files = [".sh"]),
        "system_bwrap": attr.bool(doc = "Verify and use root-owned packaged /usr/bin/bwrap; no fallback."),
        "driver": attr.label(providers = [NativeDriverInfo], mandatory = True, cfg = "exec"),
        "sandbox": attr.label(allow_single_file = True, mandatory = True, cfg = "exec"),
        "native_tools": attr.label(allow_single_file = True, mandatory = True, cfg = "exec"),
        "sources": attr.label(allow_single_file = True, mandatory = True),
        "bootstrap": attr.label(allow_single_file = True, mandatory = True),
    },
)

def source_sdk(name, driver = None, driver_sdk = None, driver_project = None, driver_source = None, exec_compatible_with = None, **kwargs):
    """Build a source-built .NET SDK using a compiled native_driver target.

    Args:
        name: Source SDK target name.
        driver: Optional pre-declared native_driver label.
        driver_sdk: Controller SDK runtime host when declaring an implicit driver.
        driver_project: Driver .csproj file when declaring an implicit driver.
        driver_source: Driver .cs file when declaring an implicit driver.
        exec_compatible_with: Execution platform constraints shared by the driver and SDK action.
        **kwargs: Remaining attributes forwarded to the underlying source SDK rule.
    """
    if driver == None:
        if not (driver_sdk and driver_project and driver_source):
            fail("source_sdk requires either driver or driver_sdk, driver_project, and driver_source")
        native_driver(
            name = name + "_driver",
            driver_sdk = driver_sdk,
            driver_project = driver_project,
            driver_source = driver_source,
            exec_compatible_with = exec_compatible_with,
            tags = ["manual"],
            visibility = ["//visibility:private"],
        )
        driver = ":" + name + "_driver"
    elif driver_sdk != None or driver_project != None or driver_source != None:
        fail("Pass either driver or driver_sdk/driver_project/driver_source, not both")
    _source_sdk_rule(name = name, driver = driver, exec_compatible_with = exec_compatible_with, **kwargs)

def _sdk_zstd(ctx):
    archive = ctx.actions.declare_file(ctx.label.name + ".tar.zst")
    provenance = ctx.actions.declare_file(ctx.label.name + ".provenance.json")
    ctx.actions.run(
        executable = ctx.executable.compressor,
        inputs = [ctx.file.archive],
        outputs = [archive, provenance],
        arguments = [ctx.file.archive.path, archive.path, provenance.path],
        execution_requirements = {"block-network": "1"},
        mnemonic = "SourceSdkZstd",
    )
    return [DefaultInfo(files = depset([archive])), OutputGroupInfo(provenance = depset([provenance]))]

sdk_zstd = rule(
    implementation = _sdk_zstd,
    attrs = {
        "archive": attr.label(allow_single_file = [".tar.gz"], mandatory = True),
        "compressor": attr.label(executable = True, cfg = "exec", mandatory = True),
    },
)

def _sdk_layout(ctx):
    dotnet = ctx.actions.declare_file(ctx.label.name + "/dotnet")
    files = [dotnet] + [ctx.actions.declare_file(ctx.label.name + "/" + name) for name in ["dnx", "LICENSE.txt", "ThirdPartyNotices.txt"]]
    sdk_version = ctx.attr.sdk_version
    sdk_files = ctx.attr.sdk_files
    sdk_directories = ctx.attr.sdk_directories
    if bool(sdk_version) != bool(sdk_files or sdk_directories):
        fail("sdk_version and exact sdk_files/sdk_directories inventory must be supplied together")
    sdk_names = sdk_files + sdk_directories
    pack_names = ctx.attr.pack_names
    lean = ctx.attr.lean_format_exclusions
    for name in pack_names + sdk_names + lean + ([sdk_version] if sdk_version else []):
        if not name or name in [".", ".."]:
            fail("Expected a single SDK layout path component: " + name)
        for index in range(len(name)):
            if name[index] not in "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-":
                fail("Invalid SDK layout path component: " + name)
    if len(sdk_names) != len({name: True for name in sdk_names}):
        fail("SDK inventory names must be unique")
    if sdk_version:
        for name in ["DotnetTools", "FSharp"]:
            if name not in sdk_directories:
                fail("Split SDK inventory must include directory " + name)
        files += [ctx.actions.declare_file(ctx.label.name + "/sdk/" + sdk_version + "/" + name) for name in sdk_files]
    if len(pack_names) != len({name: True for name in pack_names}):
        fail("Pack names must be unique")
    for name in ctx.attr.native_aot_packs:
        if name not in pack_names:
            fail("NativeAOT packs must be declared in pack_names: " + name)
    shared = ["shared/Microsoft.NETCore.App", "shared/Microsoft.AspNetCore.App"] if ctx.attr.split_frameworks else ["shared"]
    sdk_root = "sdk/" + sdk_version + "/"
    sdk_paths = [sdk_root + name for name in sdk_directories] if sdk_version else ["sdk"]
    pack_paths = ["packs/" + name for name in pack_names] if pack_names else ["packs"]
    directory_names = ["host"] + shared + sdk_paths + ["sdk-manifests", "templates", "library-packs", "metadata"] + pack_paths
    directories = [ctx.actions.declare_directory(ctx.label.name + "/" + name) for name in directory_names]
    omitted = ["packs/" + name for name in ctx.attr.native_aot_packs]
    if sdk_version:
        omitted.append(sdk_root + "FSharp")
        if not ctx.attr.keep_dotnet_tools:
            omitted.append(sdk_root + "DotnetTools")

    # The managed output group alone still makes tar expand every directory.
    # Exclude contents only, keeping the original top-level inventory checks.
    exclusions = []
    if ctx.attr.managed_only:
        if not sdk_version:
            fail("managed_only requires the pinned SDK inventory")
        exclusions = ["--exclude=" + path + "/?*" for path in omitted]
    if lean:
        if not (ctx.attr.managed_only and ctx.attr.split_frameworks and ctx.attr.keep_dotnet_tools and pack_names):
            fail("Lean extraction requires a split managed SDK with DotnetTools")
        tools = sdk_root + "DotnetTools/"
        exclusions += [
            "--exclude=*.resources.dll",
            "--exclude=packs/Microsoft.NETCore.App.Ref/*/ref/*/*.xml",
            "--exclude=packs/Microsoft.AspNetCore.App.Ref/*/ref/*/*.xml",
            "--exclude=shared/Microsoft.AspNetCore.App/?*",
            "--exclude=templates/?*",
            "--exclude=" + tools + "aspnetcoretools",
            "--exclude=" + tools + "dotnet-watch",
        ] + ["--exclude=" + tools + "dotnet-format/" + name for name in lean]
    managed_directories = [directory for name, directory in zip(directory_names, directories) if name not in omitted]
    host = directories[0]
    frameworks = directories[1:1 + len(shared)]
    args = ctx.actions.args()
    args.add_all([ctx.file.archive, dotnet.dirname, "split" if ctx.attr.split_frameworks else "full"], expand_directories = False)
    args.add_joined(pack_names, join_with = " ", omit_if_empty = False)
    args.add(sdk_version)
    args.add_joined(sdk_files, join_with = " ", omit_if_empty = False)
    args.add_joined(sdk_directories, join_with = " ", omit_if_empty = False)
    args.add_joined(exclusions, join_with = " ", omit_if_empty = False)
    args.add(ctx.file._zipper if ctx.attr.packages else "")
    packages = []
    for target, destination in ctx.attr.packages.items():
        package = target[DefaultInfo].files.to_list()
        if len(package) != 1 or package[0].is_directory:
            fail("SDK overlay packages require one archive per label")
        packages.append(package[0])
        args.add_all([package[0], destination], expand_directories = False)
    layout_tools = [ctx.file._zipper] if ctx.attr.packages else []
    env = {"CHECK_SDK_LINKS": "1"} if lean else {}
    if ctx.file.archive.basename.endswith(".tar.zst"):
        if not ctx.executable.compressor:
            fail("A .tar.zst SDK requires a declared compressor")
        layout_tools.append(ctx.executable.compressor)
        env["SDK_ZSTD"] = ctx.executable.compressor.path
    ctx.actions.run_shell(
        inputs = [ctx.file.archive] + packages,
        tools = layout_tools,
        outputs = files + directories,
        env = env,
        execution_requirements = {"block-network": "1"},
        arguments = [args],
        command = """set -euo pipefail
archive="$1"; root="$2"; framework_mode="$3"; declared_packs="$4"; sdk_version="$5"; sdk_files="$6"; sdk_directories="$7"; shift 7
# Only validated path components occur in these patterns. Never glob them in the shell.
read -r -a tar_options <<< "--no-same-owner $1"
zipper="$2"; shift 2
mkdir -p "$root"
case "$archive" in
    *.tar.zst) "$SDK_ZSTD" --decompress "$archive" | tar "${tar_options[@]}" -xf - -C "$root" ;;
    *) tar "${tar_options[@]}" -xzf "$archive" -C "$root" ;;
esac
for directory in host shared sdk packs sdk-manifests templates library-packs metadata; do mkdir -p "$root/$directory"; done
while test "$#" -gt 0; do
    package="$1"; destination="$2"; shift 2
    mkdir -p "$root/$destination"
    "$zipper" x "$package" -d "$root/$destination"
done
# Compare the names returned by the directory itself, even on case-insensitive
# filesystems. Analysis guarantees unique, space-free names in both lists.
shopt -s dotglob nullglob
check_inventory() {
    local dir="$root/$1" entry name
    local entries=("$dir"/*) expected=($2 $3)
    if [[ -L "$dir" || ! -d "$dir" || ${#entries[@]} -ne ${#expected[@]} ]]; then
        echo "Unexpected SDK inventory in $dir" >&2
        exit 1
    fi
    for entry in "${entries[@]}"; do
        name="${entry##*/}"
        if [[ ! -L "$entry" && "$name" != *" "* ]]; then
            [[ -f "$entry" && " $2 " == *" $name "* ]] && continue
            [[ -d "$entry" && " $3 " == *" $name "* ]] && continue
        fi
        echo "Unexpected SDK entry: $entry" >&2
        exit 1
    done
}
if [[ "$framework_mode" == split ]]; then check_inventory shared "" "Microsoft.NETCore.App Microsoft.AspNetCore.App"; fi
if [[ -n "$declared_packs" ]]; then check_inventory packs "" "$declared_packs"; fi
if [[ -n "$sdk_version" ]]; then
    check_inventory sdk "" "$sdk_version"
    check_inventory "sdk/$sdk_version" "$sdk_files" "$sdk_directories"
fi
if [[ -n "${CHECK_SDK_LINKS:-}" ]]; then
    find "$root" -type l -print0 | while IFS= read -r -d '' link; do
        [[ -e "$link" ]] || { echo "Broken SDK link: $link" >&2; exit 1; }
    done
fi
""",
        mnemonic = "SourceSdkLayout",
        progress_message = "Extracting the source-built .NET SDK for %{label}",
    )
    groups = {"dotnet": depset([dotnet]), "managed": depset(files + managed_directories)}
    if ctx.attr.split_frameworks:
        groups["core_runtime"] = depset([dotnet, host, frameworks[0]])
        if sdk_version and pack_names:
            # A dedicated .NETCore.App toolchain can omit whole framework
            # trees. Restore still probes the ASP.NET reference pack.
            excluded = omitted + ["shared/Microsoft.AspNetCore.App", "templates"]
            core = [d for name, d in zip(directory_names, directories) if name not in excluded]
            groups["core"] = depset(files + core)
    return [DefaultInfo(files = depset(files + directories)), OutputGroupInfo(**groups), sdk_layout_info(dotnet, files + directories)]

sdk_layout = rule(
    implementation = _sdk_layout,
    attrs = {
        "archive": attr.label(allow_single_file = [".tar.gz", ".tar.zst"], mandatory = True, cfg = "exec"),
        "compressor": attr.label(executable = True, cfg = "exec"),
        "packages": attr.label_keyed_string_dict(allow_files = [".nupkg"]),
        "_zipper": attr.label(default = Label("@bazel_tools//tools/zip:zipper"), allow_single_file = True, cfg = "exec"),
        "split_frameworks": attr.bool(),
        "pack_names": attr.string_list(doc = "Exact pack directory inventory. Empty preserves the complete packs tree."),
        "native_aot_packs": attr.string_list(doc = "Pack directories omitted from the managed output group."),
        "keep_dotnet_tools": attr.bool(doc = "Retain DotnetTools for archives with Roslyn or SDK links into it."),
        "lean_format_exclusions": attr.string_list(doc = "Pinned dotnet-format entries to skip in the English-only console layout."),
        "managed_only": attr.bool(doc = "Skip optional compiler and NativeAOT payloads during extraction."),
        "sdk_version": attr.string(doc = "Version directory for the pinned SDK inventory."),
        "sdk_files": attr.string_list(doc = "Regular files directly under the SDK version directory."),
        "sdk_directories": attr.string_list(doc = "Directories directly under the SDK version directory."),
    },
)
