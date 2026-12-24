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
    ctx.file("BUILD.bazel", """package(default_visibility = ["//visibility:public"])
filegroup(
    name = "files",
    srcs = glob(["root/**"], allow_empty = False),
)
""")
    return ctx.repo_metadata(reproducible = True)

native_toolchain_archive = repository_rule(
    implementation = _native_toolchain_archive_repo,
    attrs = {
        "urls": attr.string_list(mandatory = True, allow_empty = False),
        "sha256": attr.string(mandatory = True),
    },
)

# Keep declarations in the rules repository. Registering toolchains in
# downloaded archives would fetch all platforms during toolchain resolution.
