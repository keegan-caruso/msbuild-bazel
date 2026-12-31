using System.Text.Json.Nodes;
using static System.IO.Path;

internal static partial class Preparation
{
    // Exercise the actual worker declarations against disposable copies.
    static void TestNativeEnvironment()
    {
        var manifest = Combine(Root, "containers/debian-trixie.lock.json");
        Require(Digest(manifest) == WorkerPin, "Debian image and action pin differ");
        var packages = Read(manifest)["packages"]!.AsArray().ToDictionary(p => p!["name"]!.ToString());
        foreach (var name in new[] { "clang-22", "lld-22", "llvm-22", "libclang-rt-22-dev", "lldb-22", "liblldb-22-dev", "python3-lldb-22" })
        {
            var package = packages[name]!;
            Require((string?)package["arch"] == "arm64" && package["version"]!.ToString().StartsWith("1:22.1.8~", StringComparison.Ordinal),
                "Expected LLVM 22.1.8 for ARM64 in " + name);
        }

        // Clang still needs GCC's libraries, development headers and binutils.
        foreach (var name in new[] { "libstdc++-14-dev", "libgcc-14-dev", "binutils", "libc6-dev", "mawk", "bash", "curl" })
            Require(packages.ContainsKey(name), "Missing Debian worker dependency " + name);
        foreach (var name in new[] { "gcc", "g++", "dpkg-dev", "make-guile", "locales", "dash" })
            Require(!packages.ContainsKey(name), "Unexpected Debian worker dependency " + name);

        var temporary = Directory.CreateTempSubdirectory("runtime-environment-");
        try
        {
            string root = temporary.FullName;
            TestNative(Combine(root, "native-control"));
            string runtime = Combine(root, "tests/runtime");
            string scripts = Combine(root, "scripts/source_runtime");
            string example = Combine(root, "examples/source-runtime-app");
            Directory.CreateDirectory(runtime);
            Directory.CreateDirectory(scripts);
            Directory.CreateDirectory(example);
            File.Copy(Combine(Root, "global.json"), Combine(root, "global.json"));
            foreach (string name in new[] { "__init__.py", "common.py", "native.py", "recipes.py", "state.py" })
                File.Copy(Combine(Root, "scripts/source_runtime", name), Combine(scripts, name));
            foreach (string name in new[] { "native_driver.py", "native_inputs.bzl", "source_repository.bzl" })
                File.Copy(Combine(Root, "tests/runtime", name), Combine(runtime, name));
            string assets = Directory.CreateDirectory(Combine(root, "msbuild/source_native")).FullName;
            foreach (string name in new[] { "NativeBuild.cs.txt", "NativePreparation.cs.txt", "native_action.bzl" })
                File.Copy(Combine(Root, "msbuild/source_native", name), Combine(assets, name));
            File.WriteAllText(Combine(root, "msbuild/debian-trixie.sha256"), WorkerPin);

            var arm = Read(Combine(Example, "source.json"));
            var x64 = Read(Combine(Example, "source-x64.json"));
            var sdk = x64["sdk"]!;
            var pins = Read(Combine(Root, "scripts/toolchains.json"))["dotnet"]!;
            Require(JsonNode.DeepEquals(arm["source"], x64["source"]) && (string?)x64["platform"] == "linux-x64" &&
                Strings(sdk["urls"]).SequenceEqual([pins["url"]!.ToString()]) &&
                (string?)sdk["integrity"] == "sha256-" + Convert.ToBase64String(Convert.FromHexString(pins["sha256"]!.ToString())) &&
                sdk.AsObject().Select(p => p.Key).ToHashSet().SetEquals(["version", "runtime_version", "platform", "urls", "integrity"]),
                "Source-runtime recipe or bootstrap SDK pins changed");

            string source = Combine(root, "source.tar");
            File.WriteAllText(source, "fixture");
            arm["source"]!["sha256"] = Digest(source);
            Write(Combine(example, "source.json"), arm);
            string native = Combine(scripts, "native.py");
            static void Fails(Action command, string diagnostic)
            {
                try { command(); }
                catch (InvalidOperationException error) when (error.Message.Contains(diagnostic)) { return; }
                throw new InvalidDataException("Expected native tool failure: " + diagnostic);
            }

            string input = Combine(root, "inputs"), workspace = Combine(root, "workspace");
            Run("python3", [native, "prepare", input, source, "arm64"]);
            var inputs = Read(Combine(input, "inputs.json"));
            Require((string?)inputs["architecture"] == "arm64" && (string?)inputs["source"]!["sha256"] == Digest(source),
                "Prepared source identity differs");
            Directory.CreateDirectory(workspace);
            File.WriteAllText(Combine(workspace, "MODULE.bazel"), "module(name=\"fixture\")\n");
            var provenance = JsonNode.Parse(Run("python3", [native, workspace, input]))!["identity"]!;
            Require((string?)provenance["kind"] == "worker" && (string?)provenance["manifestSha256"] == WorkerPin &&
                (string?)provenance["distribution"] == "debian-13", "Unexpected worker provenance");
            string declarations = Combine(workspace, "native");
            var build = File.ReadAllText(Combine(declarations, "BUILD.bazel"));
            foreach (string component in new[] { "coreclr", "libraries", "host" })
            {
                var path = Combine(declarations, component + ".sh");
                var body = File.ReadAllText(path);
                Require(build.Contains($"script=\"{component}.sh\"") && body.Contains("-clang22 -arm64 -release") &&
                    body.Contains("test \"$ID/$VERSION_ID\" = debian/13") && body.Contains("export CC=clang-22 CXX=clang++-22") &&
                    body.Contains("export PATH=/usr/lib/llvm-22/bin:$PATH") && body.Contains("clang version 22.1.8") &&
                    body.Contains("-ffile-prefix-map=$SOURCE_DIR=/source") && body.Contains("-fdebug-prefix-map=$SOURCE_DIR=/source"),
                    "Unexpected worker compiler: " + path);
                Run("/bin/bash", ["-n", path]);
            }
            Fails(() => Run("python3", [native, "prepare", Combine(root, "unsupported"), source, "x64"]), "Unsupported source-runtime architecture");
            inputs["source"]!["sha256"] = new string('0', 64);
            Write(Combine(input, "inputs.json"), inputs);
            Fails(() => Run("python3", [native, workspace, input]), "Prepared source differs");
            Console.WriteLine("Debian worker and source declarations passed");
        }
        finally { temporary.Delete(true); }
    }
}
