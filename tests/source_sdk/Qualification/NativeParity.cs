internal sealed partial class NativeProbe
{
    internal static void Component(string producer, string component, List<string> flags)
    {
        Validate(producer);
        bool host = component == "host";
        string unit = host ? "trace.c" : Unit(component);
        string layout = Literal(Option(flags, "--baseline") ?? $"@{producer}//:layout");
        var probe = new NativeProbe("verify_" + component, [.. flags]);
        string rule = host ? "corehost_sdk" : "native_runtime_candidate";
        string pair = $"//{component}_probe:{component}";
        string inputs = host ? $"prepare = \"@{producer}//:prepare\", trace = \"trace.c\"," :
            $"component = \"{component}\", baseline = \"{pair}_clean\", edit = \"{pair}_edit\",";
        probe.Create($"""
            load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "{rule}")
            load("@rules_msbuild//msbuild/source_sdk:native_parity.bzl", "native_runtime_smoke")

            {rule}(
                name = "runtime",
                sdk = {layout},
                controller = "@{producer}//:controller",
                rid = "{Rid}",
                {inputs}
            )

            native_runtime_smoke(
                name = "check",
                sdk = {layout},
                runtime = ":runtime",
                component = "{component}",
                rid = "{Rid}",
            )
            """);
        string report = Combine(probe.Bin, "check.txt");
        if (host)
        {
            const string selected = "verify_host/trace.c";
            File.WriteAllBytes(selected, []);
            probe.Build("runtime_sources_clean", "runtime_sources_clean");
            var original = Source(Combine(probe.Bin, "runtime_sources/clean.tar"), "src/runtime/src/native/corehost/hostmisc/trace.c");
            File.WriteAllBytes(selected, Edit(original, "Tracing enabled @", "RBE04 tracing enabled @"));
            probe.Build("check", "check");
        }
        else
        {
            string package = component + "_probe";
            string selected = Combine(package, unit);
            string digest = Read(Combine(package, "evidence/edited.sha256.json")).AsArray().Single()!.ToString();
            var original = File.ReadAllBytes(Combine("bazel-bin", package, component + "_objects", "original", unit));
            var edited = File.ReadAllBytes(Combine(package, "evidence/edited.cpp"));
            bool Matches(byte[] bytes) => new FileInfo(selected).LinkTarget == null && File.ReadAllBytes(selected).SequenceEqual(bytes);
            Require(Matches(original) && !edited.SequenceEqual(original), "Expected reverted " + selected);
            File.WriteAllBytes(selected, edited);
            try
            {
                probe.Build("check", "check");
                Require(File.ReadLines(report).Contains($"{digest}  shared/Microsoft.NETCore.App/11.0.1/{Library(component)}"),
                    "Runtime differs from independent edit");
            }
            finally { if (Matches(edited)) File.WriteAllBytes(selected, original); }
        }
        File.Copy(report, Combine(probe.Evidence, "check.txt"));
        Console.WriteLine(File.ReadAllText(report).Trim());
    }

    static readonly string[] Phases = ["prepare", "candidate", "relinked", "fresh", "compare"];

    internal static void Installer(string producer, List<string> flags)
    {
        Validate(producer);
        string layout = Literal(Option(flags, "--baseline") ?? $"@{producer}//:layout");
        string phase = Option(flags, "--phase") ?? "all";
        Require(phase == "all" || Phases.Contains(phase), "Unknown installer phase " + phase);
        var probe = new NativeProbe("installer_probe", [.. flags]);
        string text = $"""
            load("@rules_msbuild//msbuild/source_sdk:native_parity.bzl", "system_native_parity")
            load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "system_native_sdk")

            system_native_sdk(
                name = "runtime",
                sdk = {layout},
                prepare = "@{producer}//:prepare",
                controller = "@{producer}//:controller",
                pal_time = "pal_time.c",
                rid = "{Rid}",
            )

            system_native_parity(
                name = "parity",
                diagnostic = ":runtime_diagnostic",
                prepare = "@{producer}//:prepare",
                controller = "@{producer}//:controller",
                pal_time = "pal_time.c",
                rid = "{Rid}",
            )
            """;
        if (phase is "prepare" or "all") probe.Create(text);
        else Require(File.ReadAllText(probe.Declaration) == text + "\n" && File.Exists(Combine(probe.Evidence, "prepare.ok")),
            "Run prepare first with the same worker and baseline");
        foreach (string step in phase == "all" ? Phases : [phase]) probe.Qualify(step);
    }

    void Qualify(string phase)
    {
        switch (phase)
        {
            case "prepare":
                string selected = Combine(package, "pal_time.c");
                File.WriteAllBytes(selected, []);
                Build("sources", "runtime_sources_clean", "runtime_clean");
                File.WriteAllBytes(selected, PalTimeInputs(Combine(Bin, "runtime_sources/clean.tar")).Changed);
                Build(phase, "runtime_edit", "parity_components");
                var hashes = Libraries.ToDictionary(name => name, name => new[] { "clean", "edit" }
                    .Select(kind => Digest(Combine(Bin, "runtime_" + kind + ".generated", name))).ToArray());
                Require(hashes.Values.All(pair => pair[0] != pair[1]), "Expected both native products to change");
                Write(Combine(Evidence, "libraries.json"), hashes);
                File.Copy(selected, Combine(Evidence, "pal_time.c"));
                break;
            case "candidate":
                Build(phase, "runtime");
                string runtime = Resolved(Combine(Bin, "runtime"));
                var start = new ProcessStartInfo(Combine(runtime, "dotnet"), ["--list-runtimes"]);
                start.Environment.Clear();
                start.Environment["DOTNET_ROOT"] = runtime;
                using (var child = Process.Start(start)!)
                {
                    child.WaitForExit();
                    Require(child.ExitCode == 0, "Candidate runtime failed");
                }
                break;
            case "relinked" or "fresh":
                var counts = Build(phase, "parity_" + phase);
                string[] required = phase == "fresh" ? ["SourceSdkBuild"] :
                    ["SourceSdkComponentRuntime", "SourceSdkComponentCompiler", "SourceSdkComponentAspnetcore", "SourceSdkAssemble"];
                Require(required.All(name => counts.GetValueOrDefault(name) == 1), "Expected independent " + phase + " build");
                break;
            case "compare":
                foreach (var step in Phases[..^1]) Require(File.Exists(Combine(Evidence, step + ".ok")), "Run missing phase " + step);
                Require(Build(phase, "parity").GetValueOrDefault("SourceSdkNativeParity") == 1, "Expected fresh comparison");
                File.Copy(Combine(Bin, "parity.txt"), Combine(Evidence, "parity.txt"), true);
                Console.WriteLine(Rid + " " + File.ReadAllText(Combine(Bin, "parity.txt")).Trim());
                break;
        }
        File.WriteAllBytes(Combine(Evidence, phase + ".ok"), []);
    }
}
