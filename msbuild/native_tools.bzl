"""Prebuilt Native AOT tools for actions and target launchers."""

load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS")

def _tools(ctx):
    return [platform_common.ToolchainInfo(
        rid = ctx.attr.rid,
        artifact_tools = ctx.executable.artifact_tools,
        launcher = ctx.executable.build_launcher,
        unified = ctx.attr.unified,
    )]

def _tools_rule(configuration):
    return rule(
        implementation = _tools,
        attrs = {
            "rid": attr.string(mandatory = True),
            "artifact_tools": attr.label(allow_single_file = True, executable = True, mandatory = True, cfg = configuration),
            "build_launcher": attr.label(allow_single_file = True, executable = True, mandatory = True, cfg = configuration),
            "unified": attr.bool(default = False),
        },
    )

_tools_impl = _tools_rule("exec")
_target_tools_impl = _tools_rule("target")

def msbuild_native_tools(name, runtime_identifier, artifact_tools, build_launcher = None, unified = None):
    """Declare a toolchain for register_toolchains in MODULE.bazel.

    Args:
        name: Register <name> for actions and <name>_target for launchers.
        runtime_identifier: Binary OS and CPU, e.g. osx-arm64.
        artifact_tools: Executable ArtifactTools file.
        build_launcher: Optional executable BuildLauncher file. Omit to use a unified ArtifactTools binary.
        unified: Whether ArtifactTools provides unified launcher, diagnostic, and contract selection commands.
    """
    if build_launcher == None:
        build_launcher = artifact_tools
        if unified == None:
            unified = True
    elif unified == None:
        unified = build_launcher == artifact_tools
    attrs = dict(
        rid = runtime_identifier,
        artifact_tools = artifact_tools,
        build_launcher = build_launcher,
        unified = unified,
    )
    _tools_impl(name = name + "_impl", **attrs)
    _target_tools_impl(name = name + "_target_impl", **attrs)
    native.toolchain(
        name = name + "_target",
        toolchain = ":" + name + "_target_impl",
        toolchain_type = Label("//msbuild:target_native_tools_type"),
        target_compatible_with = SDK_PLATFORMS[runtime_identifier],
    )
    native.toolchain(
        name = name,
        toolchain = ":" + name + "_impl",
        toolchain_type = Label("//msbuild:native_tools_type"),
        exec_compatible_with = SDK_PLATFORMS[runtime_identifier],
    )

def _native_tools_archive(ctx):
    rid = ctx.attr.runtime_identifier
    if not ctx.attr.sha256:
        fail("Native tools require a SHA-256 pin")
    ctx.download_and_extract(
        url = ctx.attr.urls,
        sha256 = ctx.attr.sha256,
        canonical_id = ctx.attr.sha256,
        type = "tar.gz",
    )
    if ctx.read("RID").strip() != rid:
        fail("Native tools archive does not match " + rid)
    suffix = ".exe" if rid.startswith("win-") else ""
    if not ctx.path("ArtifactTools" + suffix).exists:
        fail("Native tools archive is missing ArtifactTools" + suffix)
    exports = ["SHA256SUMS"]
    if ctx.path("Tooling" + suffix).exists:
        exports.append("Tooling" + suffix)
    launcher_line = '    build_launcher = "BuildLauncher%s",\n    unified = False,\n' % suffix if ctx.path("BuildLauncher" + suffix).exists else ""
    ctx.file("BUILD.bazel", """load(%s, "msbuild_native_tools")
package(default_visibility = ["//visibility:public"])
exports_files(%s)
msbuild_native_tools(
    name = "tools",
    runtime_identifier = %s,
    artifact_tools = "ArtifactTools%s",
%s)
""" % (json.encode(str(ctx.attr._rules)), json.encode(exports), json.encode(rid), suffix, launcher_line))
    return ctx.repo_metadata(reproducible = True)

native_tools_archive = repository_rule(
    implementation = _native_tools_archive,
    attrs = {
        "runtime_identifier": attr.string(mandatory = True, values = SDK_PLATFORMS.keys()),
        "urls": attr.string_list(mandatory = True, allow_empty = False),
        "sha256": attr.string(mandatory = True),
        "_rules": attr.label(default = Label("//msbuild:native_tools.bzl")),
    },
)

def _native_toolchain_archive_repo(ctx):
    if not ctx.attr.sha256:
        fail("Native toolchain archives require a SHA-256 pin")
    ctx.download_and_extract(
        url = ctx.attr.urls,
        sha256 = ctx.attr.sha256,
        canonical_id = ctx.attr.sha256,
        output = "root",
        type = "tar.gz",
    )
    for directory in ["usr", "etc"]:
        path = ctx.path("root/" + directory)
        if not path.exists or not path.is_dir or path.realpath != path:
            fail("Native toolchain archive must contain usr and etc directories")
    ctx.file("BUILD.bazel", """load(%s, "native_archive_files")
native_archive_files(name = "files")
""" % json.encode(str(ctx.attr._rules)))
    return ctx.repo_metadata(reproducible = True)

def native_archive_files(name):
    """Expose an extracted sysroot without silently omitting nested packages."""
    if native.subpackages(include = ["root/**"], allow_empty = True):
        fail("Native toolchain archive contains nested Bazel packages")
    native.filegroup(
        name = name,
        srcs = native.glob(["root/**"], allow_empty = False),
        visibility = ["//visibility:public"],
    )

native_toolchain_archive = repository_rule(
    implementation = _native_toolchain_archive_repo,
    attrs = {
        "_rules": attr.label(default = Label("//msbuild:native_tools.bzl")),
        "urls": attr.string_list(mandatory = True, allow_empty = False),
        "sha256": attr.string(mandatory = True),
    },
)

# Keep declarations in the rules repository. Registering toolchains in
# downloaded archives would fetch all platforms during toolchain resolution.
_RELEASES = {
    "linux-arm64": "f4fafa7dbe5748e4ae12a1f205a56b439060ca2d93719754de35a59d23265eec",
    "linux-x64": "141b70e580625c6bd229f65cb3d6a4bec9c9dacd943ea73bbc52329823819c4e",
    "osx-arm64": "848bc58bbb5cce1fd75a54c1eeaa0631ad41a9c61a7e4086c8362fb3bfb68e67",
    "win-x64": "dc69980e38c836d0ef79ac541ea4bb35b7063643a779bd047b3189335d54b236",
}

def _release_repositories(ctx):
    for rid, digest in _RELEASES.items():
        native_tools_archive(
            name = "msbuild_tools_" + rid.replace("-", "_"),
            runtime_identifier = rid,
            sha256 = digest,
            urls = ["https://github.com/keegan-caruso/msbuild-bazel/releases/download/native-v0.1.1/rules-msbuild-tools-%s.tar.gz?download=1" % rid],
        )
    return ctx.extension_metadata(
        reproducible = True,
        root_module_direct_deps = "all" if ctx.root_module_has_non_dev_dependency else [],
        root_module_direct_dev_deps = "all" if ctx.modules[0].is_root and not ctx.root_module_has_non_dev_dependency else [],
    )

released_tools = module_extension(implementation = _release_repositories)

def _enabled_impl(_ctx):
    return []

_enabled = rule(
    implementation = _enabled_impl,
    attrs = {"scope": attr.string(default = "universal")},
    build_setting = config.bool(flag = True),
)

def released_toolchains(name):
    """Register lazy execution and target bindings for published helpers.

    Args:
        name: Name of the boolean flag controlling the release bindings.
    """
    _enabled(name = name, build_setting_default = True)
    native.config_setting(name = "use_" + name, flag_values = {":" + name: "true"})
    for rid in _RELEASES:
        native.toolchain(
            name = "released_target_" + rid,
            toolchain_type = Label(":target_native_tools_type"),
            target_compatible_with = SDK_PLATFORMS[rid],
            target_settings = [":use_" + name],
            toolchain = Label("@msbuild_tools_" + rid.replace("-", "_") + "//:tools_target_impl"),
        )
        native.toolchain(
            name = "released_" + rid,
            toolchain_type = Label(":native_tools_type"),
            exec_compatible_with = SDK_PLATFORMS[rid],
            target_settings = [":use_" + name],
            toolchain = Label("@msbuild_tools_" + rid.replace("-", "_") + "//:tools_impl"),
        )
