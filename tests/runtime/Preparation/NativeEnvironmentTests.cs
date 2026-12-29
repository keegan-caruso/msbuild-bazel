using System.Diagnostics;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal static partial class Preparation
{
    // Exercise the actual declaration and catalog tools against disposable copies.
    static void TestNativeEnvironment()
    {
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
            foreach (string name in new[] { "native_assembly.py", "native_environment.py", "native_driver.py", "system_bwrap.py",
                "native_inputs.bzl", "source_repository.bzl", "native-packages-sdk-x64.json" })
                File.WriteAllBytes(Combine(runtime, name), File.ReadAllBytes(Combine(Root, "tests/runtime", name)));
            string assets = Directory.CreateDirectory(Combine(root, "msbuild/source_native")).FullName;
            foreach (string name in new[] { "NativeBuild.cs.txt", "NativePreparation.cs.txt", "native_action.bzl",
                "native-packages.json", "native-packages-shared-x64.json", "native-packages-x64.json" })
                File.WriteAllBytes(Combine(assets, name), File.ReadAllBytes(Combine(Root, "msbuild/source_native", name)));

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
            foreach (var (name, recipe) in new[] { ("source.json", arm), ("source-x64.json", x64) })
            {
                recipe["source"]!["sha256"] = Digest(source);
                Write(Combine(example, name), recipe);
            }
            string assembly = Combine(runtime, "native_assembly.py");
            string environment = Combine(runtime, "native_environment.py");
            string native = Combine(scripts, "native.py");
            JsonNode Catalog(string arch, string kind = "runtime") => JsonNode.Parse(Run("python3", [assembly, "inputs", arch, kind]))!;
            static JsonObject Expanded(JsonNode result) => JsonNode.Parse(result["catalog"]!.ToString())!.AsObject();
            static void Fails(Action command, string diagnostic)
            {
                try { command(); }
                catch (InvalidOperationException error) when (error.Message.Contains(diagnostic)) { return; }
                throw new InvalidDataException("Expected native tool failure: " + diagnostic);
            }

            foreach (var (arch, deb) in new[] { ("arm64", "arm64"), ("x64", "amd64") })
            {
                var result = Catalog(arch);
                var catalog = Expanded(result);
                var packages = catalog["packages"]!.AsArray();
                Require((string?)catalog["platform"] == "linux-" + arch &&
                    packages.All(package => (string?)package!["architecture"] == deb || (string?)package["architecture"] == "all") &&
                    !packages.Any(package => (string?)package!["name"] is "rust-coreutils" or "coreutils-from-uutils"), "Unexpected architecture or coreutils");
                string prefix = result["prefix"]!.ToString();
                string sdkPrefix = Run("python3", [environment, "sdk-prefix", arch]);
                Require(sdkPrefix.StartsWith(prefix, StringComparison.Ordinal), "SDK compiler prefix differs");
                Run("/bin/bash", ["-n", "-c", sdkPrefix]);
                if (arch == "x64")
                    Require(prefix.Contains("test \"$(uname -m)\" = x86_64") && prefix.Contains("^x86_64-.*linux-gnu$"), "Missing x64 target check");
                string input = Combine(root, arch + "-inputs"), workspace = Combine(root, arch + "-workspace");
                Run("python3", [native, "prepare", input, source, arch]);
                var inputs = Read(Combine(input, "inputs.json"));
                Require((string?)inputs["architecture"] == arch && JsonNode.DeepEquals(inputs["packages"], packages), "Prepared package selection differs");
                Directory.CreateDirectory(workspace);
                File.WriteAllText(Combine(workspace, "MODULE.bazel"), "module(name=\"fixture\")\n");
                var provenance = JsonNode.Parse(Run("python3", [native, workspace, input]))!["identity"]!;
                Require((string?)provenance["kind"] == "packages" && (string?)provenance["timezone"] == "Etc/UTC" &&
                    (string?)provenance["compilerVersion"] == "18.1.8", "Unexpected compiler provenance");
                string declarations = Combine(workspace, "native");
                Require(File.ReadAllText(Combine(declarations, "BUILD.bazel")).Contains($"architecture=\"{arch}\""), "Missing native architecture");
                foreach (string component in new[] { "coreclr", "libraries", "host" })
                {
                    var path = Combine(declarations, component + ".sh");
                    var body = File.ReadAllText(path);
                    Require(body.StartsWith(prefix, StringComparison.Ordinal) && body.Contains($"-clang18 -{arch} -release") &&
                        body.Contains("test \"$ID/$VERSION_ID\" = ubuntu/26.04") && body.Contains("export CC=clang-18 CXX=clang++-18") &&
                        body.Contains("export PATH=/usr/lib/llvm-18/bin:$PATH") && body.Contains("clang version 18.1.8"), "Unexpected native compiler: " + path);
                    if (component == "coreclr")
                        Require(body.Contains($"linux.{arch}.Release/") && !body.Contains(arch == "x64" ? "arm64" : "x86_64"), "Mixed CoreCLR architecture");
                    if (component == "host")
                        Require(body.Contains($"linux-{arch}.Release/corehost/"), "Mixed host architecture");
                    Run("/bin/bash", ["-n", path]);
                }
            }
            Fails(() => Run("python3", [native, "prepare", Combine(root, "unsupported"), source, "riscv64"]), "Unsupported source-runtime architecture");
            Fails(() => Run("python3", [environment, "sdk-prefix", "amd64"]), "invalid choice");
            Fails(() => Catalog("amd64"), "Unsupported native runtime architecture");
            Fails(() => Catalog("arm64", "sdk"), "requires x64");

            var sdkInputs = Catalog("x64", "sdk");
            var overlay = Expanded(sdkInputs)["packages"]!.AsArray().ToDictionary(p => p!["name"]!.ToString(), p => p!["version"]!.ToString());
            foreach (var name in new[] { "cpio", "file", "gettext", "libbrotli-dev", "liblldb-18-dev", "lldb-18", "locales", "pigz",
                "python-is-python3", "time", "curl", "ca-certificates" })
                Require(overlay.ContainsKey(name), "Missing SDK native package " + name);
            Require(overlay["libpython3.14"] == overlay["libpython3.14-stdlib"] &&
                overlay["locales"] == overlay["libc6"] && overlay["libc6-dev"] == overlay["libc6"], "SDK package versions differ");
            string accounts = sdkInputs["accounts"]!.ToString();
            Require(accounts.Length > 0 && Run("python3", [environment, "sdk-prefix", "x64"]) == sdkInputs["prefix"] + accounts,
                "Missing SDK account guard");
            TestAccounts(root, accounts);
            TestToolchainPins(runtime, assets);

            var original = Expanded(Catalog("x64"));
            foreach (var (field, value, message) in new[]
            {
                ("architecture", "arm64", "architecture differs"), ("sha256", "invalid", "SHA-256 is invalid"),
                ("url", "https://example.invalid/package.deb", "official Ubuntu archive"), ("version", "18.0", "LLVM package pin differs"),
            })
            {
                var changed = original.DeepClone();
                changed["packages"]!.AsArray().Single(p => (string?)p!["name"] == "clang-18")![field] = value;
                Write(Combine(assets, "native-packages-x64.json"), changed);
                Fails(() => Catalog("x64"), message);
            }
            Console.WriteLine("Native catalog, SDK account and architecture checks passed");
        }
        finally { temporary.Delete(true); }
    }

    static void TestAccounts(string root, string guard)
    {
        string folder = Combine(root, "commands");
        Directory.CreateDirectory(folder);
        foreach (var (name, script) in new[]
        {
            ("id", "if [ \"$1\" = -u ]; then echo \"$FIXTURE_UID\"; else echo \"$FIXTURE_GID\"; fi"),
            ("getent", "case \"$2\" in 0|1000) exit 0;; *) exit 2;; esac"),
        })
        {
            string file = Combine(folder, name);
            File.WriteAllText(file, "#!/bin/sh\n" + script + "\n");
            File.SetUnixFileMode(file, (UnixFileMode)0x1ed);
        }
        foreach (var (uid, gid, success) in new[] { ("0", "0", true), ("1000", "1000", true), ("1001", "1000", false), ("1000", "1001", false) })
        {
            var command = new ProcessStartInfo("/bin/bash")
            {
                ArgumentList = { "-c", guard }, RedirectStandardError = true,
                Environment = { ["PATH"] = folder, ["FIXTURE_UID"] = uid, ["FIXTURE_GID"] = gid },
            };
            using var process = Process.Start(command)!;
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                process.Kill(true);
                throw new TimeoutException("SDK account guard");
            }
            Require((process.ExitCode == 0) == success && (success || error.Result.Contains("declared defaults are root (0) and builder (1000)")),
                $"Unexpected SDK account result for {uid}/{gid}");
        }
    }

    static void TestToolchainPins(string runtime, string assets)
    {
        var inputs = File.ReadAllText(Combine(runtime, "native_inputs.bzl"));
        Require(inputs.Contains("sealed_defaults = True") && inputs.Contains("aliases[\"lib64\"] = \"usr/lib64\""), "Changed compiler defaults");
        var aliases = File.ReadAllText(Combine(Root, "msbuild/private/native_toolchain.bzl"));
        Require(aliases.Contains("\"etc/localtime\": \"usr/share/zoneinfo/Etc/UTC\""), "Changed timezone alias");
        foreach (string name in new[] { "clang", "clang++", "ld.lld", "llvm-ar", "llvm-objcopy", "llvm-strip" })
            Require(aliases.Contains($"\"usr/bin/{name}\": \"usr/bin/{name}-18\""), "Incorrect tool alias: " + name);
        var docker = File.ReadAllText(Combine(Root, "containers/runtime-demo.Dockerfile"));
        var catalog = Read(Combine(assets, "native-packages.json"));
        var packages = catalog["packages"]!.AsArray().ToDictionary(p => p!["name"]!.ToString(), p => p!["version"]!.ToString());
        Require(!docker.Contains("clang clang-") && !docker.Contains("build-essential") &&
            (string?)catalog["distribution"] == "ubuntu-26.04" && packages.ContainsKey("coreutils-from-gnu") &&
            !packages.Keys.Intersect(["rust-coreutils", "coreutils-from-uutils", "clang", "lld", "llvm"]).Any(), "Unexpected distribution defaults");
        foreach (string name in new[] { "clang-18", "lld-18", "llvm-18", "libclang-rt-18-dev" })
            Require(packages[name] == "1:18.1.8-20ubuntu8" && docker.Contains(name + "=" + packages[name]), "Changed native package pin: " + name);
    }
}
