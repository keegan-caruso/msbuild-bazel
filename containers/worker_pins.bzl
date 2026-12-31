"""Declare the managed worker identity independently of image assembly."""

def _worker_pins(ctx):
    digest = ctx.read(Label(":debian-trixie.sha256")).strip()
    if len(digest) != 64 or digest.strip("0123456789abcdef"):
        fail("Expected a SHA-256 pin for the Debian worker")
    ctx.file("BUILD.bazel", "")
    ctx.file("lock.bzl", "LOCK_SHA256 = %s\n" % repr(digest))

worker_pins = repository_rule(implementation = _worker_pins)
