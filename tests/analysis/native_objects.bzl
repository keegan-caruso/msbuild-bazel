"""Check System.Native object sharing and library boundaries on both native workers."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:util.bzl", "TestingAspectInfo")
load("//msbuild/source_native:system_native.bzl", "system_native_objects")
load("//msbuild/source_sdk:reassembly.bzl", "native_runtime_candidate")
load("//msbuild/source_sdk:runtime_views.bzl", "native_runtime_views")
load(":helpers.bzl", "action", "failure_test", "paths", "platform_config")

def _objects(env, targets, name):
    root = "tests/analysis/" + name + "_objects/"
    prep = "tests/analysis/sdk_native_prepare/"
    configure = action(targets.objects, "RuntimeNativeConfigure")
    env.expect.that_collection([p for p in paths(configure.inputs) if p.startswith(prep)]).contains_exactly([prep + "sources.tar", prep + "runtime.tar"])
    env.expect.that_collection(paths(configure.inputs)).contains("tests/analysis/fake_controller.tools/SourceTools.dll")
    env.expect.that_str(" ".join(configure.argv)).contains('"$driver" "$runner" native-plan project')
    actions = targets.objects[TestingAspectInfo].actions
    links = {paths(a.outputs)[0]: a for a in actions if a.mnemonic in ["RuntimeNativeLink", "RuntimeNativeArchive"]}

    def check_link(output, expected):
        inputs = paths(links[root + output].inputs)
        env.expect.that_collection([p.removeprefix(root) for p in inputs if p.startswith(root)]).contains_exactly(expected)
        env.expect.that_collection(inputs).contains("tests/analysis/fake_controller.tools/SourceTools.dll")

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

        stage = action(targets.diagnostic, "SourceSdkNativeBase" if kind == "clean" else "SourceSdkNativeEdit")
        env.expect.that_collection([p for p in paths(stage.inputs) if p.startswith(root)]).contains_exactly([root + shared, root + static])

    parts = action(targets.diagnostic, "SourceRuntimeParts")
    env.expect.that_collection(paths(parts.inputs)).contains_exactly([f.short_path for f in targets.sdk[DefaultInfo].files.to_list() if f.basename == "shared"])
    files = {f.basename: f for f in parts.outputs.to_list()}
    base = {f.basename: f for f in action(targets.diagnostic, "SourceSdkNativeBase").outputs.to_list()}
    edited = targets.edit[OutputGroupInfo].system_native.to_list()[0]
    core = [base["dotnet"], base["host"], files["core"], files["libclrjit.so"], edited]
    for target, expected in [(targets.core, core), (targets.web, core + [files["web"]])]:
        env.expect.that_collection(action(target, "SourceRuntimeFramework").inputs.to_list()).contains_exactly(expected)
    env.expect.that_collection(action(targets.library, "Symlink").inputs.to_list()).contains_exactly([edited])
    env.expect.that_collection(action(targets.jit, "Symlink").inputs.to_list()).contains_exactly([files["libclrjit.so"]])

def native_object_tests(name):
    """Use the same verified-source fixtures as the coarse native producer.

    Args:
        name: Test name prefix.
    """
    native_runtime_views(
        name = "missing_parts",
        layout = ":runtime_views_input",
        rid = "linux-arm64",
        tags = ["manual"],
    )
    failure_test(name + "_require_parts", ":missing_parts_core_layout", "NativeRuntimeInfo", platform_config(":sdk_subset_linux"))
    native_runtime_views(
        name = "missing_library",
        layout = ":native_objects_arm64_runtime",
        rid = "linux-arm64",
        native_libraries = ["libhostfxr.so"],
        tags = ["manual"],
    )
    failure_test(name + "_require_library", ":missing_library_libhostfxr.so", "Missing declared native runtime library", platform_config(":sdk_subset_linux", "//msbuild/source_native:native_runtime_platform"))
    for arch, suffix in [("arm64", ""), ("x64", "_x64")]:
        test = name + "_" + arch
        system_native_objects(
            name = test,
            prepare = ":sdk_native_prepare",
            controller = ":fake_controller",
            pal_time = ":sdk_native_prepare_pal_time",
            rid = "linux-" + arch,
            tags = ["manual"],
        )
        native_runtime_candidate(
            name = test + "_runtime",
            sdk = ":sdk_native" + suffix + "_vmr",
            controller = ":fake_controller",
            rid = "linux-" + arch,
            component = "system_native",
            baseline = ":" + test + "_clean",
            edit = ":" + test + "_edit",
            tags = ["manual"],
        )
        native_runtime_views(
            name = test,
            layout = ":" + test + "_runtime",
            rid = "linux-" + arch,
            native_libraries = ["libSystem.Native.so", "libclrjit.so"],
            tags = ["manual"],
        )
        analysis_test(
            name = test,
            targets = {
                "objects": ":" + test + "_objects",
                "clean": ":" + test + "_clean",
                "edit": ":" + test + "_edit",
                "diagnostic": ":" + test + "_runtime_diagnostic",
                "web": ":" + test + "_aspnetcore_layout",
                "core": ":" + test + "_core_layout",
                "sdk": ":sdk_native" + suffix + "_vmr",
                "jit": ":" + test + "_libclrjit.so",
                "library": ":" + test + "_libSystem.Native.so",
            },
            config_settings = platform_config(":sdk_subset_linux" + suffix, "//msbuild/source_native:native_runtime" + suffix + "_platform"),
            impl = lambda env, targets, test = test: _objects(env, targets, test),
        )
