"""Download SDKs and generate bootstrap and platform toolchain targets."""

load(":paths.bzl", "quote")

visibility(["//msbuild", "//msbuild/testing"])

SDK_PLATFORMS = {
    os + "-" + cpu: [Label("@platforms//os:" + system), Label("@platforms//cpu:" + arch)]
    for os, system in [("linux", "linux"), ("osx", "osx"), ("win", "windows")]
    for cpu, arch in [("arm64", "aarch64"), ("x64", "x86_64")]
}

def reserve_repository(names, name):
    """Reject duplicate repository names across SDK and runtime declarations."""
    if name in names:
        fail("Duplicate SDK/runtime repository name: " + name)
    names[name] = True

def sdk_constraint_names(platform):
    """Return canonical labels for generated BUILD files."""
    return [str(label) for label in SDK_PLATFORMS[platform]]

def _sdk_archive(ctx):
    if not ctx.attr.integrity:
        fail("SDK archives require integrity")

    # Authenticated artifact stores can serve content-addressed URLs without
    # a filename. The release metadata already selected a ZIP or tarball.
    ctx.download_and_extract(
        url = ctx.attr.urls,
        integrity = ctx.attr.integrity,
        type = "zip" if ctx.attr.platform.startswith("win-") else "tar.gz",
        output = "sdk",
        canonical_id = ctx.attr.integrity,
    )
    dotnet = "dotnet.exe" if ctx.attr.platform.startswith("win-") else "dotnet"
    for path in [dotnet, "sdk/" + ctx.attr.version, "shared/Microsoft.NETCore.App/" + ctx.attr.runtime_version]:
        if not ctx.path("sdk/" + path).exists:
            fail("SDK archive is missing declared layout component: " + path)
    frameworks = ["Microsoft.NETCore.App"]
    if ctx.path("sdk/shared/Microsoft.AspNetCore.App/" + ctx.attr.runtime_version).exists:
        frameworks.append("Microsoft.AspNetCore.App")
    rid = ctx.attr.platform
    template = "sdk/packs/Microsoft.NETCore.App.Host.%s/%s/runtimes/%s/native/apphost" % (rid, ctx.attr.runtime_version, rid)
    ctx.file("BUILD.bazel", """load(%s, "msbuild_sdk")
load(%s, "sdk_apphost", "sdk_declared_layout")
package(default_visibility = ["//visibility:public"])
_build_files = ["sdk/**/BUILD", "sdk/**/BUILD.bazel"]
filegroup(name = "host_runtime_files", srcs = [%s] + glob(["sdk/host/**", "sdk/shared/**"], exclude = _build_files, allow_empty = True))
filegroup(name = "pack_compiler_files", srcs = [":host_runtime_files"] + glob(["sdk/sdk/**"], exclude = _build_files, allow_empty = True))
filegroup(name = "aspnet_ref_files", srcs = glob(["sdk/packs/Microsoft.AspNetCore.App.Ref/**"], exclude = _build_files, allow_empty = True))
filegroup(name = "license_files", srcs = glob(["sdk/LICENSE.txt", "sdk/ThirdPartyNotices.txt"], allow_empty = True))
filegroup(name = "runtime_layout_files", srcs = [":host_runtime_files", ":license_files"])
filegroup(name = "all_sdk_files", srcs = [":pack_compiler_files", ":aspnet_ref_files", ":license_files"] + glob(["sdk/**"], exclude = _build_files + [%s, "sdk/host/**", "sdk/shared/**", "sdk/sdk/**", "sdk/packs/Microsoft.AspNetCore.App.Ref/**", "sdk/LICENSE.txt", "sdk/ThirdPartyNotices.txt"], allow_empty = True))
sdk_declared_layout(
    name = "files",
    dotnet = %s,
    srcs = [":all_sdk_files"],
    pack_compiler = [":pack_compiler_files"],
    aspnet_ref = [":aspnet_ref_files"],
    runtime = [":runtime_layout_files"],
    host_runtime = [":host_runtime_files"],
)
sdk_apphost(name = "sdk_apphost", template = %s, runtime_identifier = %s, sdk_version = %s)
msbuild_sdk(name = "sdk", integrity = %s, frameworks = %s, dotnet = %s, files = [":files"], declared_layout = True, sdk_version = %s, runtime_identifier = %s, runtime_version = %s)
""" % (
        json.encode(str(ctx.attr._declarations)),
        json.encode(str(ctx.attr._layout_files)),
        json.encode("sdk/" + dotnet),
        json.encode("sdk/" + dotnet),
        json.encode("sdk/" + dotnet),
        json.encode(template) if ctx.path(template).exists else "None",
        json.encode(rid),
        json.encode(ctx.attr.version),
        json.encode(ctx.attr.integrity),
        json.encode(frameworks),
        json.encode("sdk/" + dotnet),
        json.encode(ctx.attr.version),
        json.encode(rid),
        json.encode(ctx.attr.runtime_version),
    ))
    return ctx.repo_metadata(reproducible = True)

sdk_archive = repository_rule(
    implementation = _sdk_archive,
    attrs = {
        "urls": attr.string_list(mandatory = True),
        "integrity": attr.string(mandatory = True),
        "version": attr.string(mandatory = True),
        "runtime_version": attr.string(mandatory = True),
        "_declarations": attr.label(default = Label("//msbuild:defs.bzl")),
        "_layout_files": attr.label(default = Label("//msbuild:extension_api.bzl")),
        "platform": attr.string(mandatory = True),
    },
)

SH_BINARY_LOAD = 'load(%s, "sh_binary")\n' % json.encode(str(Label("@rules_shell//shell:sh_binary.bzl")))

def sdk_doctor_script(ctx, version, runtime, platforms, selection):
    """Return shared host checks and the declared SDK settings.

    Args:
        ctx: SDK repository context.
        version: Selected SDK version.
        runtime: Selected runtime version.
        platforms: Supported host identifiers.
        selection: SDK configuration displayed to the user.

    Returns:
        Shell functions and variables for the repository's doctor command.
    """
    return "\n".join([
        ctx.read(Label("//msbuild:sdk-doctor.sh")),
        "doctor=true",
        "sdk=" + quote(version),
        "runtime=" + quote(runtime),
        "platforms=" + quote(" ".join(platforms)),
        "selection=" + quote(selection),
    ])

def _registrations(repo, platform, prefix = "", native_runtime = False):
    constraints = json.encode(sdk_constraint_names(platform))
    suffix = platform.replace("-", "_")
    sdk_type = json.encode(str(Label("//msbuild:toolchain_type")))
    runtime_type = json.encode(str(Label("//msbuild:runtime_toolchain_type")))
    base = "@" + repo + "//:sdk_"
    rows = [
        "toolchain(name=%s, toolchain=%s, toolchain_type=%s, exec_compatible_with=%s)" % (json.encode(prefix + "sdk_" + suffix), json.encode(base + "toolchain"), sdk_type, constraints),
        "toolchain(name=%s, toolchain=%s, toolchain_type=%s, target_compatible_with=%s)" % (json.encode(prefix + "runtime_" + suffix), json.encode(base + "runtime_toolchain"), runtime_type, constraints),
    ]
    if native_runtime:
        rows.append("toolchain(name=%s, toolchain=%s, toolchain_type=%s, exec_compatible_with=%s, target_compatible_with=%s)" % (json.encode(prefix + "native_runtime_" + suffix), json.encode(base + "native_runtime_toolchain"), runtime_type, constraints, constraints))
    elif platform.startswith(("osx-", "linux-")):
        # Keep this optional toolchain equally available to all workers.
        # Constraining execution here can bias Bazel toward a foreign worker.
        rows.append("toolchain(name=%s, toolchain=%s, toolchain_type=%s, target_compatible_with=%s)" % (
            json.encode(prefix + "apphost_" + suffix),
            json.encode(base + "apphost"),
            json.encode(str(Label("//msbuild:apphost_toolchain_type"))),
            constraints,
        ))
    return rows

def _sdk_toolchain_hub(ctx):
    rows = ['package(default_visibility = ["//visibility:public"])']

    # :all registers in lexical order. Keep declaration priority even when a
    # dependency names its SDK before the root SDK alphabetically.
    for index, (name, platforms) in enumerate(ctx.attr.sdks.items()):
        prefix = "sdk_" + ("00000000" + str(index))[-8:] + "_"

        # Direct SDK repositories expose both portable and native runtime toolchains.
        direct = name in ctx.attr.direct
        for platform in platforms:
            repo = name if direct else name + "_" + platform.replace("-", "_")
            rows.extend(_registrations(repo, platform, prefix, native_runtime = direct))
    ctx.file("BUILD.bazel", "\n".join(rows) + "\n")
    return ctx.repo_metadata(reproducible = True)

sdk_toolchain_hub = repository_rule(
    implementation = _sdk_toolchain_hub,
    attrs = {"sdks": attr.string_list_dict(), "direct": attr.string_list()},
)

def _sdk_toolchains(ctx):
    script = sdk_doctor_script(ctx, ctx.attr.version, ctx.attr.runtime_version, ctx.attr.repositories.keys(), "downloaded")
    ctx.file("doctor.sh", script + '\nsdk_host\nsdk_storage "$@"\n', executable = True)
    rows = [SH_BINARY_LOAD, 'package(default_visibility = ["//visibility:public"])']
    rows.append('sh_binary(name="doctor", srcs=["doctor.sh"])')
    if ctx.attr.update_name:
        ctx.template("update.sh", ctx.attr._update, {"@@SDK_NAME@@": quote(ctx.attr.update_name)}, executable = True)
        rows.append('sh_binary(name="update", srcs=["update.sh"])')
    choices = {}
    sdk_hosts = {}
    sdk_files = {}
    sdk_toolchains = {}
    executables = {}
    for platform, repo in ctx.attr.repositories.items():
        constraints = json.encode(sdk_constraint_names(platform))
        name = platform.replace("-", "_")
        rows.extend(_registrations(repo, platform))
        rows.append("config_setting(name=%s, constraint_values=%s)" % (json.encode(name), constraints))
        choices[":" + name] = "@" + repo + "//:sdk_runtime"
        sdk_hosts[":" + name] = "@" + repo + "//:sdk_host"
        sdk_files[":" + name] = "@" + repo + "//:files"
        sdk_toolchains[":" + name] = "@" + repo + "//:sdk_toolchain"
        executables[":" + name] = "@" + repo + "//:sdk/" + ("dotnet.exe" if platform.startswith("win-") else "dotnet")
    rows.append("alias(name=\"runtime\", actual=select(%s, no_match_error=\"No SDK runtime for the target platform\"))" % json.encode(choices))
    rows.append("alias(name=\"sdk_host\", actual=select(%s, no_match_error=\"No SDK host for the target platform\"))" % json.encode(sdk_hosts))
    rows.append("alias(name=\"files\", actual=select(%s))" % json.encode(sdk_files))
    rows.append("alias(name=\"sdk_toolchain\", actual=select(%s))" % json.encode(sdk_toolchains))
    rows.append("alias(name=\"dotnet\", actual=select(%s))" % json.encode(executables))
    ctx.file("BUILD.bazel", "\n".join(rows) + "\n")
    return ctx.repo_metadata(reproducible = True)

sdk_toolchains = repository_rule(
    implementation = _sdk_toolchains,
    attrs = {
        "repositories": attr.string_dict(),
        "update_name": attr.string(),
        "version": attr.string(mandatory = True),
        "runtime_version": attr.string(mandatory = True),
        "_update": attr.label(default = Label("//msbuild/private:sdk-update.sh")),
    },
)
