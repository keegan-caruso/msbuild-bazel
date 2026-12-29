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
        "_rules": attr.label(default = Label("//msbuild:sysroot_archive.bzl")),
        "urls": attr.string_list(mandatory = True, allow_empty = False),
        "sha256": attr.string(mandatory = True),
    },
)

# Keep declarations in the rules repository. Registering toolchains in
# downloaded archives would fetch all platforms during toolchain resolution.
