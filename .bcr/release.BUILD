load("//msbuild:sync.bzl", "msbuild_init")

msbuild_init(
    name = "init",
    visibility = ["//visibility:public"],
)

exports_files([
    ".editorconfig",
    "LICENSE",
    "MODULE.bazel",
    "THIRD_PARTY_NOTICES.md",
    "global.json",
])

# Only the native build driver and package catalogs are shipped under tests/.
exports_files(glob(["tests/**"]))
