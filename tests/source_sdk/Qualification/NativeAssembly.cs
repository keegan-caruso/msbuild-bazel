using System.Runtime.InteropServices;

internal sealed partial class Qualification
{
    private static string NativePolicy => Combine(Rules, "tests/runtime/native_assembly.py");
    private sealed record NativeInputs(string catalog, int count, string[] stanzas, string packages, string prefix, string accounts);

    private NativeInputs AssemblyInputs(string root, string arch, bool sdk)
    {
        var result = Run(Rules, [NativePolicy, "inputs", arch, sdk ? "sdk" : "runtime"], executable: Python);
        var inputs = JsonSerializer.Deserialize<NativeInputs>(result.Output)!;
        Fresh(root);
        string workspace = Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Combine(root, "catalog.json"), inputs.catalog + "\n");
        File.Copy(Combine(Rules, "tests/runtime/native_inputs.bzl"), Combine(workspace, "native_inputs.bzl"));
        File.WriteAllLines(Combine(workspace, "MODULE.bazel"), [
            "module(name=\"native_toolchain_assembly\")",
            "bazel_dep(name=\"rules_msbuild\",version=\"0.0.0\")",
            $"local_path_override(module_name=\"rules_msbuild\",path={Literal(Rules)})",
            "bazel_dep(name=\"rules_pkg\",version=\"1.3.0\")",
            "bazel_dep(name=\"rules_python\",version=\"1.7.0\")",
            "dotnet=use_extension(\"@rules_msbuild//msbuild:extensions.bzl\",\"dotnet\")",
            "dotnet.sdk(name=\"controller\",version=\"11.0.100\",platforms=[\"linux-arm64\",\"linux-x64\"])",
            "use_repo(dotnet,\"controller\")",
            "register_toolchains(\"@controller//:all\")",
            "http_file=use_repo_rule(\"@bazel_tools//tools/build_defs/repo:http.bzl\",\"http_file\")",
            .. inputs.stanzas
        ]);
        File.WriteAllText(Combine(workspace, "BUILD.bazel"), $"""
            load(":native_inputs.bzl","native_toolchain_inputs")
            native_toolchain_inputs(name="toolchain",packages={inputs.packages},architecture={Literal(arch)},sdk={sdk})
            """ + "\n");
        return inputs;
    }

    private static string ProbeScript(NativeInputs inputs, string arch)
    {
        var script = inputs.prefix + """
            for tool in bash cp mv uname sha256sum clang-18 clang++-18 clang ld.lld llvm-ar lld-18 llvm-config-18 python3 cmake ninja pkg-config; do command -v "$tool"; done
            cat /etc/os-release
            cp --version
            mv --version
            sha256sum /usr/lib/llvm-18/bin/clang
            printf '#include <stdio.h>\nint main(void){puts("native compile/link/execute");}\n' > /source/basic.c
            clang-18 -Werror /source/basic.c -o /source/basic
            /source/basic
            printf '#include <vector>\nint main(){std::vector<int> v{1,2}; return v.size() != 2;}\n' > /source/basic.cpp
            clang++-18 -std=c++17 -Werror /source/basic.cpp -o /source/basic-cxx
            /source/basic-cxx
            """ + "\n";
        if (inputs.accounts != "")
        {
            string machine = arch == "arm64" ? "aarch64" : "x86-64";
            script += inputs.accounts + $$"""
                for tool in file cpio python lldb-18 msgfmt localedef pigz time curl; do command -v "$tool"; done
                file /usr/bin/file | grep 'ELF 64-bit.*{{machine}}'
                python --version
                lldb-18 --version
                pkg-config --modversion libbrotlidec
                for tool in /usr/bin/file /usr/bin/clang-18 /usr/bin/lldb-18; do
                    ldd "$tool" > /source/ldd-$(basename "$tool").txt
                    if grep 'not found' /source/ldd-$(basename "$tool").txt; then exit 1; fi
                done
                printf '#include <brotli/decode.h>\nint main(void){return BrotliDecoderVersion() == 0;}\n' > /source/brotli.c
                clang-18 /source/brotli.c -lbrotlidec -o /source/brotli
                /source/brotli
                test -s /etc/ssl/certs/ca-certificates.crt
                """ + "\n";
        }
        return script + "printf \"PASS: sealed native tools, compile/link/execute\\n\"\n";
    }

    private string[] SealedProbe(string root, string arch, NativeInputs inputs, bool system)
    {
        string tools = Combine(root, "sealed"), source = Combine(root, "probe");
        Fresh(tools);
        Run(root, ["-xpf", Combine(root, "native.tar"), "-C", tools], executable: Env("RULES_MSBUILD_TAR", "tar"));
        Fresh(source);
        File.WriteAllText(Combine(source, "probe.sh"), ProbeScript(inputs, arch));
        var launcher = Combine(root, "bwrap");
        if (system)
        {
            launcher = Run(Rules, [NativePolicy, "sandbox", launcher], executable: Python).Output.Trim();
            Require(launcher == "/usr/bin/bwrap", "Unexpected system Bubblewrap path");
        }
        string[] args = ["--die-with-parent", "--unshare-all", "--new-session", "--cap-drop", "ALL",
            "--ro-bind", tools, "/", "--bind", source, "/source", "--proc", "/proc", "--dev", "/dev",
            "--tmpfs", "/tmp", "--chdir", "/source", "--clearenv", "--setenv", "PATH", "/usr/bin:/bin",
            "--setenv", "HOME", "/tmp", "--setenv", "LANG", "C.UTF-8", "--", "/bin/bash", "probe.sh"];
        Run(root, args, Combine(root, "sealed.log"), 180, executable: launcher);
        Directory.Delete(tools, true);
        return [launcher, .. args];
    }

    private void Assemble(Options options)
    {
        var architecture = options.Value("architecture") ?? "arm64";
        bool sdk = options.Flag("sdk"), prepare = options.Flag("prepare-only"), probe = options.Flag("probe");
        bool system = options.Flag("system-bwrap");
        var root = options.Paths(1).Single();
        Require(architecture is "arm64" or "x64", "Expected --architecture=arm64 or x64");
        Require(!system || probe, "--system-bwrap requires --probe");
        Require(!probe || !prepare, "--probe requires execution");
        if (!prepare)
        {
            const string ubuntu = "Native package assembly requires Ubuntu 26.04";
            Require(OperatingSystem.IsLinux(), ubuntu);
            var release = File.ReadLines("/etc/os-release").Where(line => line.Contains('=')).Select(line => line.Split('=', 2))
                .ToDictionary(pair => pair[0], pair => pair[1].Trim('"'));
            Require(release.GetValueOrDefault("ID") == "ubuntu" && release.GetValueOrDefault("VERSION_ID") == "26.04", ubuntu);
            Require(File.Exists("/usr/bin/dpkg-deb"), "Native package assembly requires /usr/bin/dpkg-deb");
            Require(Run(Rules, ["-c", "command -v gcc || command -v clang"], executable: "bash", success: null).Status == 0, "Bazel assembly requires a host C compiler for Python launchers");
            Require(!probe || RuntimeInformation.OSArchitecture == (architecture == "arm64" ? Architecture.Arm64 : Architecture.X64),
                "The sealed execution probe requires the selected native architecture");
        }

        var inputs = AssemblyInputs(root, architecture, sdk);
        if (prepare) return;
        var marker = Combine(root, "case-sensitive-check");
        File.WriteAllText(marker, "");
        try { Require(!File.Exists(Combine(root, "CASE-SENSITIVE-CHECK")), "Native assembly requires a case-sensitive filesystem"); }
        finally { File.Delete(marker); }

        string workspace = Combine(root, "workspace");
        string[] flags = ["--nosystem_rc", "--nohome_rc", "--noworkspace_rc", "--batch", "--output_base=" + Combine(root, "bazel")];
        Run(workspace, [.. flags, "build", "//:toolchain", "//:tools", "--jobs=2"], Combine(root, "assembly.log"));
        string Artifact(string target)
        {
            var result = Run(workspace, [.. flags, "cquery", target, "--output=files"]);
            return Combine(workspace, result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Single());
        }
        var native = Combine(root, "native.tar");
        var sandbox = Combine(root, "bwrap");
        File.Copy(Artifact("//:toolchain"), native);
        File.Copy(Combine(Artifact("//:tools"), "usr/bin/bwrap"), sandbox);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(sandbox, (UnixFileMode)493);
        var receipt = JsonSerializer.SerializeToNode(new
        {
            result = "assembled", architecture, sdk, nativeArchiveSha256 = Digest(native),
            nativeArchiveBytes = new FileInfo(native).Length, sandboxSha256 = Digest(sandbox),
            catalogSha256 = Digest(Combine(root, "catalog.json")), packageCount = inputs.count
        })!;
        if (probe)
        {
            receipt["sealedProbe"] = JsonSerializer.SerializeToNode(SealedProbe(root, architecture, inputs, system));
            receipt["systemBwrap"] = system;
            receipt["result"] = "PASS";
        }
        Write(Combine(root, "receipt.json"), receipt);
        Console.WriteLine(receipt.ToJsonString(Format));
    }

    private static void TestAssembly(string root)
    {
        var driver = new Qualification();
        foreach (var (arch, sdk) in new[] { ("arm64", false), ("x64", false), ("x64", true) })
        {
            var output = Combine(root, $"tools-{arch}-{sdk}");
            var inputs = driver.AssemblyInputs(output, arch, sdk);
            var module = File.ReadAllText(Combine(output, "workspace/MODULE.bazel"));
            Require(inputs.count == Read(Combine(output, "catalog.json"))["packages"]!.AsArray().Count && inputs.count > 0 &&
                inputs.stanzas.Length == inputs.count && inputs.stanzas.All(x => module.Contains(x)), "Assembly package declarations");
            Require(module.Contains("https://snapshot.ubuntu.com/") == (arch == "arm64"), "Unexpected snapshot policy");
            if (!sdk) continue;
            foreach (bool system in new[] { false, true })
            {
                var path = Combine(output, system ? "system" : "declared");
                var declared = Combine(path, "bwrap");
                var launcher = system ? "/usr/bin/bwrap" : declared;
                int checks = 0;
                var suite = new Qualification
                {
                    simulate = start =>
                    {
                        if (start.FileName == Python)
                        {
                            Require(system && start.ArgumentList.SequenceEqual([NativePolicy, "sandbox", declared]), "Wrong launcher verification");
                            checks++;
                            return new(0, "/usr/bin/bwrap\n");
                        }
                        Require(start.FileName == launcher || start.FileName == Env("RULES_MSBUILD_TAR", "tar"), "Unexpected launcher");
                        return new(0, "");
                    }
                };
                var command = suite.SealedProbe(path, system ? "arm64" : "x64", inputs, system);
                Require(command[0] == launcher && checks == (system ? 1 : 0) && command.Contains("--unshare-all"), "Sealed probe selection");
                var script = File.ReadAllText(Combine(path, "probe/probe.sh"));
                driver.Run(path, ["-n", "-c", script], executable: "bash");
                Require(script.Contains("ELF 64-bit.*" + (system ? "aarch64" : "x86-64")) &&
                    script.Contains("clang++-18 -std=c++17") && script.Split('\n').Contains("/source/basic-cxx"), "Probe coverage");
            }
        }
    }
}
