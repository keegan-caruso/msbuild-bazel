"""BUILD file generation using the declared .NET SDK and Bazel runfiles."""

load("@gazelle//:def.bzl", "gazelle")
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_inspect")

def msbuild_gazelle(name = "gazelle", sdk_packages = [], **kwargs):
    """Declare a Gazelle runner at the workspace root.

    Args:
      name: Runnable target name.
      sdk_packages: Offline SDK package labels for ProjectSync, such as Traversal.
      **kwargs: Common Bazel attributes for the Gazelle target.
    """
    if native.package_name():
        fail("Declare msbuild_gazelle in the root BUILD file")
    for attr in ("gazelle", "data", "env", "extra_args"):
        if attr in kwargs:
            fail("msbuild_gazelle sets %s internally" % attr)
    inspector = name + "_inspect"
    msbuild_inspect(
        name = inspector,
        sdk_packages = sdk_packages,
        tags = ["manual"],
        visibility = ["//visibility:private"],
    )
    gazelle(
        name = name,
        gazelle = Label("//:generator"),
        data = [":" + inspector],
        env = {"RULES_MSBUILD_INSPECT": "_main/" + inspector},
        extra_args = ["-strict", "-index=none"],
        **kwargs
    )
