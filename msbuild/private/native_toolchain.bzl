"""Assemble and bind a declared native compiler tree for MSBuild actions."""

load("//msbuild/private:native_tools.bzl", "ARTIFACT_TOOLCHAINS", "artifact_action")

def _native_toolchain_archive(ctx):
    root = ctx.actions.declare_directory(ctx.label.name + ".root")
    request = ctx.actions.declare_file(ctx.label.name + ".json")
    ctx.actions.write(request, json.encode({
        "archive": ctx.file.archive.path,
        "archiveSha256": ctx.attr.archive_sha256,
        "output": root.path,
    }))
    artifact_action(
        ctx,
        arguments = ["native-toolchain", request.path],
        inputs = [ctx.file.archive, request],
        outputs = [root],
        mnemonic = "MSBuildNativeToolchainExtract",
        env = {"LANG": "en_US.UTF-8"},
        execution_requirements = {"block-network": "1"},
    )
    return [DefaultInfo(files = depset([root]))]

msbuild_native_toolchain_archive = rule(
    implementation = _native_toolchain_archive,
    attrs = {
        "archive": attr.label(allow_single_file = [".tar.gz"], mandatory = True),
        "archive_sha256": attr.string(mandatory = True),
    },
    toolchains = ARTIFACT_TOOLCHAINS,
)

SEALED_TOOLCHAIN_SYMLINKS = {
    "etc/localtime": "usr/share/zoneinfo/Etc/UTC",
    "usr/bin/sh": "usr/bin/bash",
    "usr/bin/cc": "usr/bin/gcc",
    "usr/bin/c++": "usr/bin/g++",
    "usr/bin/awk": "usr/bin/mawk",
    "usr/bin/clang": "usr/bin/clang-18",
    "usr/bin/clang++": "usr/bin/clang++-18",
    "usr/bin/clang-cpp": "usr/bin/clang-cpp-18",
    "usr/bin/lld": "usr/bin/lld-18",
    "usr/bin/ld.lld": "usr/bin/ld.lld-18",
    "usr/bin/llvm-ar": "usr/bin/llvm-ar-18",
    "usr/bin/llvm-nm": "usr/bin/llvm-nm-18",
    "usr/bin/llvm-objcopy": "usr/bin/llvm-objcopy-18",
    "usr/bin/llvm-objdump": "usr/bin/llvm-objdump-18",
    "usr/bin/llvm-ranlib": "usr/bin/llvm-ranlib-18",
    "usr/bin/llvm-readelf": "usr/bin/llvm-readelf-18",
    "usr/bin/llvm-strip": "usr/bin/llvm-strip-18",
    "usr/bin/llvm-config": "usr/bin/llvm-config-18",
    "usr/bin/llvm-profdata": "usr/bin/llvm-profdata-18",
    "usr/sbin/rmt": "usr/sbin/rmt-tar",
}

SEALED_TOOLCHAIN_EXCLUDE_PREFIXES = [
    "usr/share/locale",
    "usr/share/man",
    "usr/share/info",
    "usr/share/doc",
]

SEALED_SDK_ACCOUNT_FILES = {
    "etc/passwd": "root:x:0:0:root:/tmp:/bin/bash\nbuilder:x:1000:1000:Build user:/tmp:/bin/bash\n",
    "etc/group": "root:x:0:\nbuilder:x:1000:\n",
    "etc/nsswitch.conf": "passwd: files\ngroup: files\nhosts: files dns\n",
}

def _package_name(package):
    return package["name"]

def _native_toolchain_packages(ctx):
    root = ctx.actions.declare_directory(ctx.label.name + ".root")
    bundle = ctx.actions.declare_file(ctx.label.name + ".tar") if ctx.attr.archive else None
    bwrap = ctx.actions.declare_file(ctx.label.name + ".bwrap") if ctx.attr.export_bwrap else None
    request = ctx.actions.declare_file(ctx.label.name + ".json")
    packages = []
    archives = []
    for target, digest in ctx.attr.packages.items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1 or not files[0].basename.endswith(".deb"):
            fail("Each native toolchain package must provide one .deb file")
        archive = files[0]
        name = archive.basename[:-4]
        packages.append({
            "name": name,
            "archive": archive.path,
            "sha256": digest,
            "licensePath": "usr/share/doc/" + name + "/copyright",
        })
        archives.append(archive)
    packages = sorted(packages, key = _package_name)
    symlinks = dict(SEALED_TOOLCHAIN_SYMLINKS) if ctx.attr.sealed_defaults else {}
    symlinks.update(ctx.attr.symlinks)
    exclude_prefixes = (list(SEALED_TOOLCHAIN_EXCLUDE_PREFIXES) if ctx.attr.sealed_defaults else []) + list(ctx.attr.exclude_prefixes)
    payload = {
        "packages": packages,
        "manifest": ctx.file.manifest.path if ctx.file.manifest else None,
        "symlinks": symlinks,
        "excludePrefixes": exclude_prefixes,
        "archive": bundle.path if bundle else None,
        "output": root.path,
    }
    if ctx.attr.archive_symlinks:
        payload["archiveSymlinks"] = ctx.attr.archive_symlinks
    if ctx.attr.archive_empty_dirs:
        payload["archiveEmptyDirs"] = ctx.attr.archive_empty_dirs
    if ctx.attr.archive_files:
        payload["archiveFiles"] = ctx.attr.archive_files
    if ctx.attr.ca_certificates_bundle:
        payload["caCertificatesBundle"] = ctx.attr.ca_certificates_bundle
    if bwrap:
        payload["exportFiles"] = {"usr/bin/bwrap": bwrap.path}
    controller = getattr(ctx.attr, "controller", None)
    needs_archive_features = bwrap or ctx.attr.archive_symlinks or ctx.attr.archive_empty_dirs or ctx.attr.archive_files or ctx.attr.ca_certificates_bundle
    ctx.actions.write(request, json.encode(payload))
    artifact_action(
        ctx,
        arguments = ["native-toolchain-packages", request.path],
        inputs = archives + ctx.files.manifest + [request],
        # Released v0.1.1 silently ignores archive extras and file exports.
        mode = "unified" if needs_archive_features else "artifact_tools",
        controller = controller[platform_common.ToolchainInfo] if controller else None,
        outputs = [root] + ([bundle] if bundle else []) + ([bwrap] if bwrap else []),
        mnemonic = "MSBuildNativeToolchainPackages",
        env = {"LANG": "en_US.UTF-8"},
        # dpkg-deb comes from the qualified Ubuntu build image, not a declared tool.
        # Disk cache recovery can drop empty directories referenced by package
        # symlinks. Reassemble the link-preserving bundle before using the SDK.
        execution_requirements = {"block-network": "1", "no-remote": "1"} | ({"no-cache": "1"} if bundle else {}),
    )
    groups = {"archive": depset([bundle] if bundle else [])}
    if bwrap:
        groups["bwrap"] = depset([bwrap])
    return [DefaultInfo(files = depset([root])), OutputGroupInfo(**groups)]

_PACKAGE_ATTRS = {
    "packages": attr.label_keyed_string_dict(allow_files = [".deb"], mandatory = True),
    "manifest": attr.label(allow_single_file = True, doc = "Optional sorted file selection. Omit to retain all package files under usr and etc."),
    "symlinks": attr.string_dict(doc = "Explicit post-install aliases, with both paths relative to the toolchain root."),
    "exclude_prefixes": attr.string_list(doc = "Directories omitted from complete-package assembly; incompatible with manifest."),
    "sealed_defaults": attr.bool(doc = "Apply the standard sealed Ubuntu 26.04 toolchain symlinks and documentation exclusions."),
    "archive": attr.bool(doc = "Also expose a deterministic, link-preserving tar in the archive output group."),
    "archive_symlinks": attr.string_dict(doc = "Extra symlinks emitted only into the tar archive stream (never into the extracted root)."),
    "archive_empty_dirs": attr.string_list(doc = "Empty mount directories emitted only into the tar archive stream."),
    "archive_files": attr.string_dict(doc = "Synthesized UTF-8 text files emitted only into the tar archive stream."),
    "ca_certificates_bundle": attr.string(doc = "Optional tar archive path for the sorted concatenation of usr/share/ca-certificates/**/*.crt."),
    "export_bwrap": attr.bool(doc = "Also export standalone usr/bin/bwrap in the bwrap output group."),
}

msbuild_native_toolchain_packages = rule(
    implementation = _native_toolchain_packages,
    attrs = _PACKAGE_ATTRS,
    toolchains = ARTIFACT_TOOLCHAINS,
)

# The source SDK depends on this action. Use its downloaded controller as
# an explicit input to avoid selecting the SDK that is still being built.
bootstrap_native_packages = rule(
    implementation = _native_toolchain_packages,
    attrs = _PACKAGE_ATTRS | {
        "controller": attr.label(providers = [platform_common.ToolchainInfo], cfg = "exec", mandatory = True),
    },
)

def _native_toolchain(ctx):
    if not ctx.file.root.is_directory:
        fail("Native toolchain root must be a single tree artifact")
    return [platform_common.ToolchainInfo(root = ctx.file.root)]

msbuild_native_toolchain = rule(
    implementation = _native_toolchain,
    attrs = {"root": attr.label(allow_single_file = True, cfg = "exec", mandatory = True)},
)
