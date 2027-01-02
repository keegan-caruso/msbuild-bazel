"""Verify paired JIT and VM products, including component-local installer dependencies."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild/source_native:coreclr.bzl", "coreclr_objects")
load("//msbuild/source_sdk:reassembly.bzl", "native_runtime_candidate")
load(":helpers.bzl", "action", "paths", "platform_config")

def _objects(env, targets, test, component):
    root = "tests/analysis/" + test + "_objects/"
    file = "libclrjit.so" if component == "jit" else "libcoreclr.so"
    parts = ["sources.tar", "runtime.tar"] + (["bootstrap.tar"] if component == "coreclr" else [])
    configure = action(targets.objects, "RuntimeNativeConfigure")
    env.expect.that_collection(paths(configure.inputs)).contains("msbuild/source_native/scratch.sh")
    env.expect.that_collection([p for p in paths(configure.inputs) if p.startswith("tests/analysis/sdk_native_prepare/")]).contains_exactly([
        "tests/analysis/sdk_native_prepare/" + name
        for name in parts
    ])
    env.expect.that_collection(paths(configure.inputs)).contains("tests/analysis/fake_controller.tools/SourceTools.dll")
    actions = targets.objects[TestingAspectInfo].actions
    links = {paths(a.outputs)[0]: a for a in actions if a.mnemonic == "RuntimeNativeLink"}
    refs = {paths(a.outputs)[0]: a for a in actions if a.mnemonic == "RuntimeNativeReference"}
    replacement = "tests/analysis/" + test + "/replacement.cpp"
    for kind in ["clean", "edit"]:
        path = root + kind + "/" + file
        deps = [p.removeprefix(root) for p in paths(links[path].inputs) if p.startswith(root)]
        env.expect.that_collection(deps).contains_exactly(["plan/link", "common/objects", kind + "/objects"])
        env.expect.that_collection(links[path].argv).contains("coreclr-plan")
        env.expect.that_collection(paths(links[path].inputs)).contains("tests/analysis/fake_controller.tools/SourceTools.dll")
        reference = refs[root + "reference_" + kind + "/" + file]
        env.expect.that_bool(replacement in paths(reference.inputs)).equals(kind == "edit")
        target = getattr(targets, kind)
        env.expect.that_collection(paths(getattr(target[OutputGroupInfo], component))).contains_exactly([path])
        env.expect.that_collection(paths(target[DefaultInfo].files)).contains_exactly([path])
        stage = action(targets.diagnostic, "SourceSdkNativeBase" if kind == "clean" else "SourceSdkNativeEdit")
        env.expect.that_collection([p for p in paths(stage.inputs) if p.startswith(root)]).contains_exactly([path])

def coreclr_object_tests(name):
    """Check direct library links and installer staging on each Debian worker.

    Args:
        name: Test target prefix.
    """
    for arch, suffix in [("arm64", ""), ("x64", "_x64")]:
        for component in ["jit", "coreclr"]:
            test = name + "_" + component + "_" + arch
            native.genrule(name = test + "_replacement", outs = [test + "/replacement.cpp"], cmd = "touch $@", tags = ["manual"])
            coreclr_objects(
                name = test,
                prepare = ":sdk_native_prepare",
                controller = ":fake_controller",
                replacement = ":" + test + "_replacement",
                rid = "linux-" + arch,
                component = component,
                tags = ["manual"],
            )
            native_runtime_candidate(
                name = test + "_runtime",
                sdk = ":sdk_native" + suffix + "_vmr",
                controller = ":fake_controller",
                rid = "linux-" + arch,
                component = component,
                baseline = ":" + test + "_clean",
                edit = ":" + test + "_edit",
                tags = ["manual"],
            )
            analysis_test(
                name = test,
                targets = {
                    "objects": ":" + test + "_objects",
                    "clean": ":" + test + "_clean",
                    "edit": ":" + test + "_edit",
                    "diagnostic": ":" + test + "_runtime_diagnostic",
                },
                config_settings = platform_config(":sdk_subset_linux" + suffix, "//msbuild/source_native:native_runtime" + suffix + "_platform"),
                impl = lambda env, targets, test = test, component = component: _objects(env, targets, test, component),
            )
