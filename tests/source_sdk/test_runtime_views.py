"""Reject accidental execution, cache hits or wider rebuilds in the Linux probe."""

from types import SimpleNamespace
import unittest

from qualify_runtime_views import AFFECTED, TESTS, check_inputs, check_spawns, options


CORE = "app.runfiles/view_core_layout/shared/Microsoft.NETCore.App/System.Runtime.dll"
WEB = "app.runfiles/view_aspnetcore_layout/shared/Microsoft.AspNetCore.App/Html.dll"
NATIVE = "app.runfiles/native_probe/view_libSystem.Native.so/libSystem.Native.so"
RUNFILES = {
    "core": [CORE], "web": [CORE, WEB], "stable": ["app.runfiles/host/dotnet"],
    "native_test": [NATIVE], "control": ["app.runfiles/native_probe/view_libclrjit.so/libclrjit.so"],
}


def trace(phase, runner):
    edited = phase == "edit"
    kinds = ["SourceRuntimeFramework"] * 2
    if edited:
        kinds += ["RuntimeNativeCompile"] * 2 + ["RuntimeNativeLink", "RuntimeNativeArchive"]
    else:
        kinds += ["MSBuildGraph", "SourceRuntimeParts"]
    fields = dict(runner=runner, cacheHit=phase == "recover")
    reference = {"path": "sdk/packs/Microsoft.NETCore.App.Ref/ref/net11.0/System.Runtime.dll"}
    return ([dict(fields, mnemonic=kind, inputs=[reference], targetLabel="//native_probe:graph") for kind in kinds] +
            [dict(fields, mnemonic="TestRunner", targetLabel="//native_probe:" + name,
                  inputs=[{"path": path} for path in RUNFILES[name]])
             for name in (AFFECTED if edited else TESTS)])


class RuntimeViewsTests(unittest.TestCase):
    def test_runfiles_do_not_leak(self):
        for name, files in [("control", [NATIVE]), ("stable", [NATIVE]), ("native_test", []),
                            ("core", [CORE, WEB]), ("web", [CORE]), ("core", [CORE, "a/sdk/targets"])]:
            with self.assertRaises(ValueError):
                check_inputs(name, files)

    def test_execution_strip_is_selective_and_never_stages_symbols(self):
        for phase, count in [("clean", 6), ("edit", 1), ("recover", 6)]:
            rows = trace(phase, "remote cache hit" if phase == "recover" else "remote")
            strip = rows[0] | dict(mnemonic="SourceSdkStripRuntime")
            stripped = rows + [strip] * count
            check_spawns(stripped, phase, True, stripped=True, verbose=False)
            for invalid in (rows, stripped + [strip], stripped + [strip | dict(mnemonic="SourceSdkRuntimeSymbols")]):
                with self.assertRaises(ValueError):
                    check_spawns(invalid, phase, True, stripped=True, verbose=False)
            with self.assertRaises(ValueError):
                check_spawns(stripped, phase, True, verbose=False)
        with self.assertRaisesRegex(ValueError, "debugger"):
            check_inputs("core", [CORE, "app.runfiles/libSystem.Native.so.dbg"])

    def test_remote_requires_actual_worker_execution(self):
        args = SimpleNamespace(cache="grpc://cache", executor="grpc://worker", repository_cache=None,
                               jobs=4, lockfile_mode="update", remote_download_regex=None)
        flags = options(args, "edit")
        self.assertTrue({"--jobs=4", "--lockfile_mode=update", "--spawn_strategy=remote",
                         "--remote_executor=grpc://worker", "--noremote_local_fallback",
                         "--noremote_accept_cached"} <= set(flags))
        self.assertFalse(any(flag.startswith("--remote_download_regex=") for flag in flags))
        args.remote_download_regex = ".*/baseline/.*"
        for phase in ("sources", "clean", "noop", "edit", "missing"):
            self.assertIn("--remote_download_regex=.*/baseline/.*", options(args, phase))
        rows = trace("clean", "remote")
        check_spawns(rows, "clean", remote=True)
        for runner in ["linux-sandbox", "local", "remote cache hit"]:
            rows[-1]["runner"] = runner
            with self.assertRaises(ValueError):
                check_spawns(rows, "clean", remote=True)

    def test_recovery_is_read_only(self):
        args = SimpleNamespace(cache="grpc://cache", executor=None, repository_cache=None,
                               jobs=2, lockfile_mode="off")
        flags = options(args, "recover")
        self.assertTrue({"--experimental_remote_require_cached", "--noremote_upload_local_results",
                         "--remote_executor=", "--disk_cache=", "--noremote_local_fallback"} <= set(flags))
        rows = trace("recover", "remote cache hit")
        check_spawns(rows, "recover", remote=False)
        for change in [dict(cacheHit=False), dict(runner="remote"), dict(runner="linux-sandbox"), dict(exitCode=1)]:
            with self.assertRaises(ValueError):
                check_spawns([rows[0] | change, *rows[1:]], "recover", remote=False)
        with self.assertRaises(ValueError):
            check_spawns(rows[:-1], "recover", remote=False)

    def test_only_affected_tests_run_on_edit(self):
        rows = trace("edit", "linux-sandbox")
        check_spawns(rows, "edit", remote=False)
        check_spawns([], "noop", remote=False)
        for kind in ["SourceRuntimeLayout", "SourceSdkNativeEdit", "SourceRuntimeLibrary", "SourceRuntimeParts", "MSBuildGraph", "RuntimeNativeCompile", "RuntimeNative", "SourceSdkBuild", "TestRunner"]:
            extra = rows[0] | dict(mnemonic=kind, targetLabel="//native_probe:control",
                                   inputs=[{"path": RUNFILES["control"][0]}])
            with self.assertRaises(ValueError):
                check_spawns([*rows, extra], "edit", remote=False)
        with self.assertRaises(ValueError):
            check_spawns(rows[1:], "edit", remote=False)
        core = next(row for row in rows if row["targetLabel"] == "//native_probe:core")
        with self.assertRaises(ValueError):
            check_spawns([*rows, core], "edit", remote=False)
        with self.assertRaises(ValueError):
            check_spawns(rows, "noop", remote=False)
