"""Execution constraints for pinned source-build workers."""

MANAGED_WORKER = [
    str(Label("@platforms//os:linux")),
    str(Label("@platforms//cpu:aarch64")),
    str(Label("//msbuild:debian13_managed_graph")),
]

MANAGED_TEST_WORKER = MANAGED_WORKER + [
    str(Label("//msbuild:debian13_managed_test")),
]

NATIVE_WORKER = MANAGED_TEST_WORKER + [
    str(Label("//msbuild:debian13_native_runtime")),
]

SOURCE_WORKER = NATIVE_WORKER + [
    str(Label("//msbuild:debian13_source_build")),
]

def _worker_lock(ctx):
    digest = ctx.read(Label("//msbuild:debian-trixie.sha256")).strip()
    if len(digest) != 64 or digest.strip("0123456789abcdef"):
        fail("Expected a SHA-256 pin for the Debian worker")
    ctx.file("BUILD.bazel", "")
    ctx.file("lock.bzl", "LOCK_SHA256 = %s\n" % repr(digest))

worker_lock = repository_rule(implementation = _worker_lock)
