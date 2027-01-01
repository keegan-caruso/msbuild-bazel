"""Check System.Native object sharing and library boundaries on both native workers."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild/source_native:system_native.bzl", "system_native_objects")
load(":helpers.bzl", "action", "paths", "platform_config")

def _objects(env, targets, name):
    root = "tests/analysis/" + name + "_objects/"
    prep = "tests/analysis/sdk_native_prepare/"
    configure = action(targets.objects, "RuntimeNativeConfigure")
    env.expect.that_collection([p for p in paths(configure.inputs) if p.startswith(prep)]).contains_exactly([prep + "sources.tar", prep + "runtime.tar"])
    actions = targets.objects[TestingAspectInfo].actions
    links = {paths(a.outputs)[0]: a for a in actions if a.mnemonic in ["RuntimeNativeLink", "RuntimeNativeArchive"]}

    def check_link(output, expected):
        inputs = paths(links[root + output].inputs)
        env.expect.that_collection([p.removeprefix(root) for p in inputs if p.startswith("tests/analysis/")]).contains_exactly(expected)

    check_link("libminipal.a", ["plan/minipal", "objects/minipal"])
    for kind in ["clean", "edit"]:
        target = getattr(targets, kind)
        shared = kind + "/libSystem.Native.so"
        static = kind + "/libSystem.Native.a"
        check_link(shared, ["plan/shared", "objects/shared", kind + "/objects/shared", "libminipal.a"])
        check_link(static, ["plan/static", "objects/static", kind + "/objects/static"])
        env.expect.that_collection(paths(target[DefaultInfo].files)).contains_exactly([root + shared, root + static])
        env.expect.that_collection(paths(target[OutputGroupInfo].system_native)).contains_exactly([root + shared])
        env.expect.that_collection(paths(target[OutputGroupInfo].system_native_static)).contains_exactly([root + static])

def native_object_tests(name):
    """Use the same verified-source fixtures as the coarse native producer.

    Args:
        name: Test name prefix.
    """
    for arch, suffix in [("arm64", ""), ("x64", "_x64")]:
        test = name + "_" + arch
        system_native_objects(
            name = test,
            prepare = ":sdk_native_prepare",
            pal_time = ":sdk_native_prepare_pal_time",
            rid = "linux-" + arch,
            tags = ["manual"],
        )
        analysis_test(
            name = test,
            targets = {key: ":" + test + "_" + key for key in ["objects", "clean", "edit"]},
            config_settings = platform_config(":sdk_subset_linux" + suffix, "//msbuild/source_native:native_runtime" + suffix + "_platform"),
            impl = lambda env, targets, test = test: _objects(env, targets, test),
        )
