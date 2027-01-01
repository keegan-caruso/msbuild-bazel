internal static partial class Preparation
{
    // Exercise the actual worker declarations against disposable copies.
    static void TestNativeEnvironment()
    {
        var manifest = Combine(Root, "msbuild/source_native/containers/worker-manifest.json");
        Require(Digest(manifest) == WorkerPin, "Debian image and action pin differ");
        var inventory = Read(manifest);
        Require((int?)inventory["version"] == 2, "Expected a rules_distroless v2 package lock");
        foreach (var (arch, cpu) in new[] { ("arm64", "ARM64"), ("amd64", "X64") })
        {
            Require(inventory["llvm"]?[$"LLVM-22.1.8-Linux-{cpu}.tar.xz"]?.ToString().Length == 64,
                "Missing worker LLVM distribution pin for " + arch);
            var packages = inventory["packages"]!.AsObject()
                .Where(p => p.Key.Contains($":{arch}=", StringComparison.Ordinal))
                .ToDictionary(p => p.Value!["name"]!.ToString(), p => p.Value!);
            foreach (var name in new[] { "lldb-22", "liblldb-22-dev", "python3-lldb-22" })
            {
                var package = packages[name]!;
                Require((string?)package["architecture"] == arch && package["version"]!.ToString().StartsWith("1:22.1.8-", StringComparison.Ordinal),
                    $"Expected LLVM 22.1.8 for {arch} in {name}");
            }

            // Clang still needs GCC's libraries, development headers and binutils.
            foreach (var name in new[] { "libstdc++-14-dev", "libgcc-14-dev", "binutils", "libc6-dev", "mawk", "bash", "curl" })
                Require(packages.ContainsKey(name), "Missing Debian worker dependency " + name);
            foreach (var name in new[] { "clang-22", "lld-22", "llvm-22", "libclang-rt-22-dev", "gcc", "g++", "dpkg-dev", "make-guile", "locales", "dash" })
                Require(!packages.ContainsKey(name), "Unexpected Debian worker dependency " + name);
        }

        using var temporary = new TemporaryDirectory("runtime-environment-");
        string root = temporary.FullName;
        TestNative(Combine(root, "native-control"));
        var arm = Read(Combine(Example, "source.json"));
        var x64 = Read(Combine(Example, "source-x64.json"));
        var sdk = x64["sdk"]!;
        var pins = Read(Combine(Root, "scripts/toolchains.json"))["dotnet"]!;
        Require(JsonNode.DeepEquals(arm["source"], x64["source"]) && (string?)x64["platform"] == "linux-x64" &&
            Strings(sdk["urls"]).SequenceEqual([pins["url"]!.ToString()]) &&
            (string?)sdk["integrity"] == "sha256-" + Convert.ToBase64String(Convert.FromHexString(pins["sha256"]!.ToString())) &&
            sdk.AsObject().Select(p => p.Key).ToHashSet().SetEquals(["version", "runtime_version", "platform", "urls", "integrity"]),
            "Source-runtime recipe or bootstrap SDK pins changed");

        string input = Combine(root, "inputs"), workspace = Combine(root, "workspace");
        string archive = Combine(root, "source fixture.tar.gz");
        File.WriteAllText(archive, "fixture");
        Reject(() => PrepareNativeInputs(archive, input, "x64", arm), "Unsupported source-runtime architecture");
        Reject(() => PrepareNativeInputs(archive, input, "arm64", arm), "Source archive differs");
        var wrongSdk = arm.DeepClone().AsObject();
        wrongSdk["sdk"]!["version"] = "11.0.999";
        Reject(() => PrepareNativeInputs(archive, input, "arm64", wrongSdk), "bootstrap SDK differs");
        Require(!Directory.Exists(input), "Rejected source created native inputs");
        var fixture = arm.DeepClone().AsObject();
        fixture["source"]!["sha256"] = Digest(archive);
        PrepareNativeInputs(archive, input, "arm64", fixture);
        Reject(() => PrepareNativeInputs(archive, input, "arm64", fixture), "already exists");
        var inputs = Read(Combine(input, "inputs.json"));
        Require((string?)inputs["architecture"] == "arm64" && (string?)inputs["source"]!["sha256"] == Digest(archive) &&
            (string?)inputs["source"]!["commit"] == Commit &&
            Strings(inputs["source"]!["urls"]).SequenceEqual([new Uri(archive).AbsoluteUri, (string)arm["source"]!["url"]!]),
            "Unexpected native input declaration");
        // Exercise the downstream declaration with the real source pin.
        inputs["source"]!["sha256"] = SourceSha256;
        Write(Combine(input, "inputs.json"), inputs);
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Combine(workspace, "MODULE.bazel"), "module(name=\"fixture\")\n");
        var provenance = DeclareNativeInputs(workspace, input)["identity"]!;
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
        inputs["architecture"] = "x64";
        Write(Combine(input, "inputs.json"), inputs);
        Reject(() => DeclareNativeInputs(workspace, input), "Unsupported source-runtime architecture");
        inputs["architecture"] = "arm64";
        inputs["source"]!["sha256"] = new string('0', 64);
        Write(Combine(input, "inputs.json"), inputs);
        Reject(() => DeclareNativeInputs(workspace, input), "Prepared source differs");
        Console.WriteLine("Debian worker and source declarations passed");
    }
}
