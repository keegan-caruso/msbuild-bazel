using System.Formats.Tar;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

// All paths are relative to the caller's disposable consumer, including execution-log input paths.
internal sealed partial class NativeProbe(string package, string[] options) : BazelRunner
{
    internal static readonly string[] Libraries = ["libSystem.Native.so", "libSystem.Native.a"];
    internal static string Rid => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "linux-arm64",
        Architecture.X64 => "linux-x64",
        _ => throw new PlatformNotSupportedException()
    };

    string Package => package;
    string? CoreComponent => package switch { "jit_probe" => "jit", "coreclr_probe" => "coreclr", _ => null };
    bool Remote => CoreComponent != null && options.Any(flag => flag is "--spawn_strategy=remote" or "--remote_executor" ||
        (flag.StartsWith("--remote_executor=", StringComparison.Ordinal) && flag != "--remote_executor="));
    string Evidence => Combine(package, "evidence");
    string Bin => Combine("bazel-bin", package);
    string Declaration => Combine(package, "BUILD.bazel");

    static void Validate(string producer) =>
        Require(Regex.IsMatch(producer, @"\A[a-zA-Z0-9_-]+\z"), "Expected SDK repository name without @");

    void Create(string text)
    {
        Fresh(package);
        Fresh(Evidence);
        File.WriteAllText(Declaration, text + "\n");
    }

    internal static void Declare(string producer)
    {
        Validate(producer);
        new NativeProbe("native_probe", []).Create($"""
            load("@rules_msbuild//msbuild/source_native:system_native.bzl", "system_native_objects")
            load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "system_native_sdk")

            system_native_objects(
                name = "native",
                prepare = "@{producer}//:prepare",
                controller = "@{producer}//:controller",
                rid = "{Rid}",
                pal_time = "pal_time.c",
            )
            system_native_sdk(
                name = "reference",
                prepare = "@{producer}//:prepare",
                sdk = "@{producer}//:layout",
                controller = "@{producer}//:controller",
                rid = "{Rid}",
                pal_time = "pal_time.c",
            )
            """);
    }

    static byte[] Source(string archive, string name)
    {
        using var reader = new TarReader(File.OpenRead(archive));
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.Name != name && entry.Name != "./" + name) continue;
            using var data = new MemoryStream();
            entry.DataStream!.CopyTo(data);
            return data.ToArray();
        }
        throw new InvalidDataException("Missing source " + name);
    }

    static byte[] Edit(byte[] original, string before, string after, bool unique = true)
    {
        byte[] anchor = Encoding.UTF8.GetBytes(before);
        int index = original.AsSpan().IndexOf(anchor);
        Require(index >= 0 && (!unique || original.AsSpan().LastIndexOf(anchor) == index), "Missing or ambiguous edit point " + before);
        return [.. original.AsSpan(0, index), .. Encoding.UTF8.GetBytes(after), .. original.AsSpan(index + anchor.Length)];
    }

    internal static (byte[] Original, byte[] Changed) PalTimeInputs(string archive = "bazel-bin/native_probe/reference_sources/clean.tar")
    {
        byte[] original = Source(archive, "src/runtime/src/native/libs/System.Native/pal_time.c");
        return (original, Edit(original, "return minipal_lowres_ticks();", "return minipal_lowres_ticks() + 1;"));
    }

    internal static string[] Hashes(string directory) =>
        Libraries.Select(name => Digest(Combine("bazel-bin/native_probe", directory, name))).ToArray();

    internal string[] Arguments(string phase, params string[] targets)
    {
        string log = GetFullPath(Combine(Evidence, phase));
        bool core = CoreComponent != null;
        bool objects = core || package == "native_probe";
        string[] defaults = ["--spawn_strategy=sandboxed", "--disk_cache=", "--remote_cache="];
        // Only the CoreCLR probe accepts remote overrides. Its local defaults must precede them.
        string[] flags = core ? ["--jobs=2", .. defaults, .. options] : objects
            ? ["--jobs=2", .. options, .. defaults] : [.. options, "--jobs=1", .. defaults];
        if (Remote)
        {
            // Download the original translation unit and every top-level library for byte comparisons.
            string downloads = Option([.. options], "--remote_download_outputs") == "all" ? "all" : "toplevel";
            flags = ["--remote_timeout=7200", .. flags, "--spawn_strategy=remote", "--noremote_local_fallback",
                "--noremote_accept_cached", "--remote_cache_async=false", "--remote_download_outputs=" + downloads];
        }
        bool tests = phase.StartsWith("tests-", StringComparison.Ordinal);
        if (tests) flags = [.. flags, "--test_output=all", .. Remote ? Array.Empty<string>() : ["--local_test_jobs=1"]];
        return ["--batch", "--ignore_all_rc_files", tests ? "test" : "build", .. flags, "--execution_log_json_file=" + log + ".json",
            .. core ? new[] { "--build_event_json_file=" + log + ".bep" } : [],
            .. targets.Select(t => $"//{package}:{t}")];
    }

    Dictionary<string, int> Build(string phase, params string[] targets)
    {
        var start = Command(Rules, Environment.CurrentDirectory, Arguments(phase, targets));
        string log = Combine(Evidence, phase);
        StreamLog(start, log + ".log", timeout: 7200);
        return CheckBuild(phase, ExecutionLogs.Records(log + ".json"));
    }

    internal Dictionary<string, int> CheckBuild(string phase, IEnumerable<JsonObject> rows)
    {
        var counts = new Dictionary<string, int>();
        HashSet<string> outputs = [];
        bool incremental = phase is "edit" or "revert";
        bool system = package == "native_probe";
        bool remote = Remote;
        foreach (var row in rows)
        {
            string kind = (string)row["mnemonic"]!;
            if (remote && kind.StartsWith("RuntimeNative", StringComparison.Ordinal))
                Require((string?)row["runner"] == "remote" && (bool?)row["cacheHit"] != true && ((int?)row["exitCode"] ?? 0) == 0,
                    $"{phase}: expected uncached remote execution of {kind}, got {row["runner"]}");
            if (incremental && CoreComponent is string component)
            {
                string[] files = row["listedOutputs"]!.AsArray().Select(output => output!.ToString()).ToArray();
                string root = $"/{package}/{component}_objects/edit/";
                Require(files.Length == 1 && (kind == "RuntimeNativeCompile"
                    ? files[0].Contains(root + "objects/", StringComparison.Ordinal) && files[0].EndsWith(Unit(component) + ".o", StringComparison.Ordinal)
                    : files[0].EndsWith(root + Library(component), StringComparison.Ordinal)), $"Unexpected {kind} output in {phase}");
            }
            counts[kind] = counts.GetValueOrDefault(kind) + 1;
            if (incremental && system)
                foreach (var path in row["listedOutputs"]!.AsArray())
                    outputs.Add(path!.ToString().Split("/native_objects/").Last());
            if (kind != "RuntimeNativeCompile" || !(incremental || (system && phase == "clean"))) continue;
            string[] paths = row["inputs"]!.AsArray().Select(f => (string)f!["path"]!).ToArray();
            if (system)
            {
                var sources = paths.Where(p => p.EndsWith(".c") || p.EndsWith(".tar")).ToArray();
                Require(sources.Length == 1 && sources[0].EndsWith(".c"), "Expected one C source per compile");
                if (incremental)
                    Require(sources[0] == "native_probe/pal_time.c" && paths.Any(p => p.EndsWith("/Common/pal_config.h")),
                        "Expected pal_time.c and generated header");
            }
            else Require(paths.Contains(Combine(package, Unit(CoreComponent!))) && paths.Any(p => p.EndsWith(".pch.tar")) &&
                !paths.Any(p => p.EndsWith("/source") || p.EndsWith("/sources.tar") || p.EndsWith("/runtime.tar")),
                "Expected edited translation unit and PCH without original source archive");
        }
        Console.WriteLine($"{package} {phase} {Literal(counts)}");
        int Count(string name) => counts.GetValueOrDefault("RuntimeNative" + name);
        if (CoreComponent != null && phase is "reference_clean" or "reference_edit")
            Require(Count("Reference") == 1, "Missing independent " + phase);
        if (phase == "clean")
            Require(Count("Configure") == 1 && Count("Compile") >= (system ? 5 : 3) && Count("Link") == 2 &&
                (!system || Count("Archive") == 3), "Incomplete clean build");
        if (phase == "noop") Require(counts.Count == 0, "No-op ran actions");
        if (incremental)
        {
            Require(Count("Link") == 1 && Count("Compile") == (system ? 2 : 1) && counts.Count == (system ? 3 : 2),
                "Unexpected " + phase + " action counts");
            if (system) Require(Count("Archive") == 1 && outputs.SetEquals(["edit/objects/shared/pal_time.c.o",
                "edit/objects/static/pal_time.c.o", "edit/libSystem.Native.so", "edit/libSystem.Native.a"]), "Unexpected native outputs");
        }
        return counts;
    }

    static string Unit(string component) => component switch
    {
        "jit" => "abi.cpp", "coreclr" => "array.cpp", _ => throw new ArgumentException("Expected jit or coreclr")
    };

    static string Library(string component) => component == "jit" ? "libclrjit.so" : "libcoreclr.so";

    internal static void Objects(string producer, string? component, string[] flags)
    {
        Validate(producer);
        bool system = component == null;
        List<string> options = [.. flags];
        string? layout = system ? null : Option(options, "--test-layout");
        if (layout != null) options.Add("--extra_toolchains=@stable//:all");
        var probe = new NativeProbe((component ?? "native") + "_probe", [.. options]);
        string unit = component == null ? "pal_time.c" : Unit(component);
        string selected = Combine(probe.Package, unit);
        byte[] original, changed;
        string[]? clean = null;
        if (component == null)
        {
            Declare(producer);
            File.WriteAllBytes(selected, []);
            probe.Build("reference", "reference_clean", "reference_sources_clean");
            (original, changed) = PalTimeInputs();
            clean = Hashes("reference_clean.generated");
        }
        else
        {
            probe.Create($"""
                load("@rules_msbuild//msbuild/source_native:coreclr.bzl", "coreclr_objects")

                coreclr_objects(
                    name = "{component}",
                    prepare = "@{producer}//:prepare",
                    controller = "@{producer}//:controller",
                    rid = "{Rid}",
                    component = "{component}",
                    replacement = "{unit}",
                    visibility = ["//visibility:public"],
                )
                """);
            if (layout != null) Qualification.DeclareRuntimeTests(producer, layout, component, Library(component));
            File.WriteAllBytes(selected, []);
            probe.Build("original", component + "_original");
            original = File.ReadAllBytes(Combine(probe.Bin, component + "_objects", "original", unit));
            string marker = component == "jit" ? "return m_register != REG_NA;" : "switch (GetArrayFuncIndex())";
            changed = Edit(original, marker, "__asm__ __volatile__(\"nop\");\n    " + marker, unique: false);
            File.WriteAllBytes(Combine(probe.Evidence, "edited.cpp"), changed);
        }
        string prefix = (component ?? "native") + "_";
        string[] Products(string kind) => component != null
            ? [Digest(Combine(probe.Bin, component + "_objects", kind, Library(component)))]
            : Hashes(kind.StartsWith("reference_") ? kind + ".generated" : "native_objects/" + kind);
        foreach (string phase in new[] { "clean", "noop", "edit", "revert" })
        {
            if (phase != "noop") File.WriteAllBytes(selected, phase == "edit" ? changed : original);
            probe.Build(phase, prefix + "clean", prefix + "edit");
            if (phase == "edit" || (!system && phase == "clean"))
                probe.Build(system ? "reference-edit" : "reference_" + phase, (system ? "" : prefix) + "reference_" + phase);
            clean ??= Products("reference_clean");
            var expected = phase == "edit" ? Products("reference_edit") : clean;
            if (phase == "edit") Require(expected.Zip(clean).All(pair => pair.First != pair.Second), "Unchanged reference product");
            var actual = Products("edit");
            Require(Products("clean").SequenceEqual(clean) && actual.SequenceEqual(expected), "Failed parity for " + phase);
            if (phase == "edit" && !system) Write(Combine(probe.Evidence, "edited.sha256.json"), actual);
            Console.WriteLine(phase + " " + Literal(actual));
            if (layout != null && phase != "revert")
            {
                // Keep the object measurements independent of runtime staging and tests.
                string step = "tests-" + phase;
                var start = Command(Rules, Environment.CurrentDirectory, probe.Arguments(step, Qualification.RuntimeTests));
                StreamLog(start, Combine(probe.Evidence, step + ".log"), timeout: 7200);
                Qualification.CheckRuntimeTests(component!, phase, actual[0], probe.Remote);
            }
        }
    }
}
