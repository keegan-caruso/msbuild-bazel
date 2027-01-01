using System.Formats.Tar;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

internal static partial class Preparation
{
    static void Worker(string temp, string[] args, string scratchKey = "")
    {
        try
        {
            var relative = args.Select(arg => IsPathRooted(arg) ? GetRelativePath(temp, arg) : arg);
            Run("/bin/bash", [Combine(Root, "msbuild/source_native/build.sh"), .. relative], cwd: temp,
                environment: new() { ["TMPDIR"] = temp, ["RULES_MSBUILD_SDK_SCRATCH"] = scratchKey, ["TEST_WORKER_SECRET"] = "hidden" });
        }
        catch (InvalidOperationException error) { throw new InvalidDataException(error.Message, error); }
    }

    static void TestWorker(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        var output = Directory.CreateDirectory(Combine(root, "worker output")).FullName;
        string manifest = Combine(root, "manifest.json"), pin = Combine(root, "worker.sha256");
        File.WriteAllText(manifest, "{}");
        File.WriteAllText(pin, Digest(manifest) + "\n");
        string sources = Combine(root, "source.tar"), script = Combine(root, "worker.sh");
        string report = Combine(output, "runtime.tar"), product = Combine(output, "fixture");
        void Build() => Worker(output, [pin, manifest, sources, report, "runtime", script, product]);
        using (var writer = Uncompressed(sources))
            AddText(writer, "input", "worker fixture");
        File.WriteAllText(script, """
            set -euo pipefail
            test "$TMPDIR" -ef "$PWD/.tmp"
            test -w "$TMPDIR"
            test "$HOME" = "$TMPDIR"
            test "$TZ" = UTC
            test -z "${TEST_WORKER_SECRET:-}"
            test "$SOURCE_DATE_EPOCH" = 315532800
            test "$ZERO_AR_DATE" = 1
            test "$EXTRA_LDFLAGS" = -Wl,--build-id=sha1
            mkdir result
            cp input result/fixture
            tar -cf result.tar -C result fixture
            """);
        Build();
        Require(File.ReadAllText(product) == "worker fixture" && File.Exists(report)
            && !Directory.Exists(Combine(output, "native-scratch")), "Missing worker product or unclean scratch");
        Reject(() => Worker(output, [pin, manifest, sources, report, "runtime", script, "--stage", script, "runtime", product]),
            "Unexpected runtime worker argument: --stage");
        File.WriteAllText(script, "echo failed-recipe >&2\nexit 17\n");
        Reject(Build, "failed-recipe");
        Require(!Directory.Exists(Combine(output, "native-scratch")), "Failed recipe left native scratch");
        TestSdkWorker(output, pin, manifest);
        File.AppendAllText(manifest, "\n");
        Reject(Build, "Toolchain manifest does not match");
    }

    static void TestSdkWorker(string root, string pin, string manifest)
    {
        var sources = Combine(root, "vmr.tar");
        var bootstrap = Combine(root, "bootstrap.tar");
        using (var writer = Uncompressed(bootstrap))
            AddText(writer, ".dotnet/fixture", "bootstrap");
        using (var writer = Uncompressed(sources))
            AddText(writer, "build-native.sh", """
                set -euo pipefail
                test "$TMPDIR" -ef "$PWD/../.tmp"
                echo "progress" > "$RULES_MSBUILD_SDK_PROGRESS"
                test -w "$TMPDIR"
                mkdir -p result/sdk
                basename "${PWD%/source}" > result/sdk/location
                cp .dotnet/fixture result/sdk/product
                if test -n "${RULES_MSBUILD_SDK_STAGE:-}"; then
                    source "$RULES_MSBUILD_SDK_STAGE"
                else
                    test -z "${RULES_MSBUILD_SDK_INPUTS:-}"
                    sleep 0.5 # Keep the first full build active while its duplicate starts.
                fi
                tar -cf result.tar -C result sdk
                """);
        var stage = Combine(root, "stage.sh");
        File.WriteAllText(stage, """
            test "$RULES_MSBUILD_SDK_COMPONENT" = compiler
            cat "$RULES_MSBUILD_SDK_INPUTS/runtime/member" "$RULES_MSBUILD_SDK_INPUTS/compiler/member" >> result/sdk/product
            """);
        foreach (var name in new[] { "runtime", "compiler" })
        {
            Directory.CreateDirectory(Combine(root, name));
            File.WriteAllText(Combine(root, name, "member"), name);
        }
        void Build(string label, bool staged)
        {
            var output = Directory.CreateDirectory(Combine(root, label)).FullName;
            string[] stages = staged
                ? ["--stage", stage, "compiler", "--input", Combine(root, "runtime"), "--input", Combine(root, "compiler")]
                : [];
            var report = Combine(output, "report.tar");
            var product = Directory.CreateDirectory(Combine(output, "sdk")).FullName;
            var key = staged ? "compiler" : "vmr";
            Worker(root, [pin, manifest, sources, report, "sdk", bootstrap, .. stages, product], key);
            Require(File.ReadAllText(Combine(product, "location")).TrimEnd() == "rules-msbuild-" + key,
                "Unexpected SDK scratch directory");
            Require(!File.Exists(Combine(output, "repositories.log")), "SDK progress was not cleaned");
            Require(File.ReadAllText(Combine(output, "sdk/product")) == (staged ? "bootstrapruntimecompiler" : "bootstrap")
                && File.Exists(report) && !Directory.Exists(Combine(output, "native-scratch")), "SDK worker handoff or cleanup failed");
        }
        var invalid = Combine(root, "invalid.tar");
        Reject(() => Worker(root, [pin, manifest, sources, invalid, "sdk", bootstrap]), "Expected SDK scratch key");
        Reject(() => Worker(root, [pin, manifest, sources, invalid, "sdk", bootstrap, "--input", "runtime"], "vmr"),
            "Unexpected sdk worker argument: --input");
        var other = Directory.CreateDirectory(Combine(root, "rules-msbuild-vmr"));
        var marker = Combine(other.FullName, "other-build");
        File.WriteAllText(marker, "busy");
        Build("staged", true);
        Reject(() => Build("stale", false), "Cannot claim native scratch directory");
        Require(File.ReadAllText(marker) == "busy", "SDK worker altered another build");
        other.Delete(true);

        Parallel.Invoke(() => Build("full", false), () => Build("duplicate", false));
        Require(!Directory.EnumerateDirectories(root, "rules-msbuild-*").Any(), "SDK scratch was not cleaned");
        Require(File.ReadAllText(Combine(root, "runtime/member")) == "runtime", "SDK cleanup changed a component input");
    }

    static void TestNative(string root)
    {
        string version = Combine(root, "eng/native/version");
        Directory.CreateDirectory(version);
        TestWorker(root);
        TestNativeArchive(root);
        string props = Combine(root, "eng/Versions.props");
        File.WriteAllText(props, "<Project><PropertyGroup><ProductVersion>10.0.16</ProductVersion><MajorVersion>10</MajorVersion><MinorVersion>0</MinorVersion><PatchVersion>16</PatchVersion></PropertyGroup></Project>");
        File.WriteAllText(Combine(version, "_version.h"), "// authored header\n#define VER_PRODUCTVERSION 00,00,00,00000\n#define VER_PRODUCTVERSION_STR \"0.0.0\"\n");
        string[] fields = ["RuntimeAssemblyMajorVersion", "RuntimeAssemblyMinorVersion", "RuntimeFileMajorVersion", "RuntimeFileMinorVersion",
            "RuntimeFileBuildVersion", "RuntimeFileRevisionVersion", "RuntimeProductMajorVersion", "RuntimeProductMinorVersion", "RuntimeProductPatchVersion", "RuntimeProductVersion"];
        File.WriteAllLines(Combine(version, "runtime_version.h"), fields.Select(name => "#define " + name + " 0"));
        File.WriteAllText(Combine(version, "_version.c"), "const char *version=\"@(#)No version information produced\";");
        string[] Generate()
        {
            Versions(root, root, Commit);
            return new[] { "_version.h", "runtime_version.h", "_version.c" }.Select(file => File.ReadAllText(Combine(root, file))).ToArray();
        }
        var first = Generate();
        var literal = File.ReadAllText(props);
        File.WriteAllText(props, literal.Replace("<ProductVersion>10.0.16", "<ProductVersion>$(MajorVersion).$(MinorVersion).$(PatchVersion)"));
        Require(first.SequenceEqual(Generate()), "Composed native version differs from literal");
        File.WriteAllText(props, literal);
        Require(first.SequenceEqual(Generate()) && first[0].StartsWith("// authored header\n") && first[0].Contains("VER_PRODUCTVERSION 10,0,16,0")
            && first[1].Contains("#define RuntimeAssemblyMajorVersion 10\n") && first[2].Contains("10.0.16 @Commit: " + Commit), "Native version mismatch");
        Reject(() => Versions(root, root, "invalid"), "source commit");
        File.WriteAllText(props, File.ReadAllText(props).Replace("<MajorVersion>10", "<MajorVersion>9"));
        Reject(() => Generate(), "version fields disagree");

        string source = Combine(root, "native");
        Directory.CreateDirectory(source);
        var files = new Dictionary<string, string>
        {
            ["eng/native/version/_version.h"] = "00,00,00,00000 \"0.0.0\"",
            ["eng/native/version/runtime_version.h"] = "MajorVersion 0\nRuntimeProductVersion 0.0.0-dev\n",
            ["artifacts/obj/_version.h"] = "generated product 10.0.16",
            ["artifacts/obj/runtime_version.h"] = "generated runtime 10.0.16",
            ["src/native/keep.txt"] = "authored",
        };
        using (var writer = Uncompressed(Combine(source, "source.tar")))
            foreach (var pair in files)
                AddText(writer, pair.Key, pair.Value);
        foreach (string component in new[] { "host", "support", "crypto", "compression", "libraries" })
        {
            string output = Combine(root, component);
            Native(["component", source, output, component, "--ninja"]);
            using var reader = new TarReader(File.OpenRead(Combine(output, "source.tar")));
            var seen = new Dictionary<string, string>();
            while (reader.GetNextEntry() is { } entry)
            {
                using var text = new StreamReader(entry.DataStream!);
                seen.Add(entry.Name, text.ReadToEnd());
            }
            Require(seen.Count == files.Count && files.All(pair => pair.Value == seen[pair.Key]),
                "Component changed authored inputs");
            var script = File.ReadAllText(Combine(output, "build-native.sh"));
            foreach (var token in new[] { "-ninja", "-clang22 -arm64", "export CC=clang-22 CXX=clang++-22", "debian/13", "clang version 22.1.8" })
                Require(script.Contains(token), "Missing native command: " + token);
        }
    }

    static void TestNativeArchive(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        string origin = Directory.CreateDirectory(Combine(root, "archive-input")).FullName;
        string folder = Directory.CreateDirectory(Combine(root, "archive-output")).FullName;
        string versions = Directory.CreateDirectory(Combine(root, "archive-versions")).FullName;
        string longName = "src/native/" + new string('a', 110) + ".txt";
        var files = new Dictionary<string, string>
        {
            ["eng/Versions.props"] = "excluded", ["src/native/keep.txt"] = "authored\n",
            ["src/native/run.sh"] = "#!/bin/sh\n", [longName] = "long\n", ["src/native/é.txt"] = "unicode\n",
        };
        foreach (var (name, text) in files)
        {
            string path = Combine(origin, name);
            Directory.CreateDirectory(GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            File.SetUnixFileMode(path, (UnixFileMode)(name.EndsWith(".sh", StringComparison.Ordinal) ? 0x1ed : 0x1a4));
        }
        File.CreateSymbolicLink(Combine(origin, "src/native/link"), "/src/native/keep.txt");
        File.CreateSymbolicLink(Combine(origin, "src/native/dangling"), "missing");
        Directory.CreateSymbolicLink(Combine(origin, "src/native/directory"), "../native");
        foreach (string name in new[] { "_version.c", "_version.h", "runtime_version.h" })
            File.WriteAllText(Combine(versions, name), name + "\n");
        var report = NativeArchive(folder, origin, "coreclr", 3, ninja: false, product: false, versions);
        Require(report.SourceFiles == 7 && report.Products.Count == 3, "Native archive selection changed");
        // Independent Python tarfile reference: normalized PAX records, file modes,
        // lexical order, Linux symlink modes, version append order and padding.
        Require(Digest(Combine(folder, "source.tar")) == "e32a0942646349897da09913911c0aa1a1cd0b4f4b4a86d6e5c6c97960fbefe5", "Normalized native archive differs from the reference");
        string first = Digest(Combine(folder, "source.tar"));
        var repeat = Directory.CreateDirectory(Combine(root, "archive-repeat")).FullName;
        NativeArchive(repeat, origin, "coreclr", 3, ninja: false, product: false, versions);
        Require(Digest(Combine(repeat, "source.tar")) == first, "Native archive is nondeterministic");
        File.AppendAllText(Combine(origin, "src/native/keep.txt"), "edit\n");
        var edited = Directory.CreateDirectory(Combine(root, "archive-edit")).FullName;
        NativeArchive(edited, origin, "coreclr", 3, ninja: false, product: false, versions);
        Require(Digest(Combine(edited, "source.tar")) != first, "Native archive missed an authored edit");
    }

    static string[] SyntheticProducts(string native)
    {
        string manifest = Combine(native, "products.json");
        if (!File.Exists(manifest))
            manifest = Combine(native, "acquisition.json");
        return Read(manifest)["products"]!.AsObject().Select(p => p.Value!.ToString()).ToArray();
    }

    static void NativeSynthetic(string workspace, string report)
    {
        using (var temporary = new TemporaryDirectory()) TestNative(temporary.FullName);
        Require(!Directory.Exists(report), "Expected a fresh report directory");
        Directory.CreateDirectory(report);
        var native = Combine(workspace, "native");
        var products = SyntheticProducts(native);
        Require(products.All(name => Regex.IsMatch(name, @"\A[a-zA-Z0-9_][a-zA-Z0-9_.-]*\z")), "Invalid native product name");
        string library = products.First(name => name.EndsWith(".so"));
        string source = Combine(native, "source.tar"), build = Combine(native, "build-native.sh");
        var records = new List<object>();
        void Fixture(int value, int add = 0, bool missing = false)
        {
            List<string> script = ["set -euo pipefail",
                """test "$TZ" = UTC; test "$SOURCE_DATE_EPOCH" = 315532800; test "$ZERO_AR_DATE" = 1""",
                """test "$EXTRA_LDFLAGS" = -Wl,--build-id=sha1""",
                "mkdir result", "cc -shared -fPIC fixture.c \"$EXTRA_LDFLAGS\" -o result/" + library];
            foreach (string name in products.Where(name => name != library))
                script.Add("cp " + (name.EndsWith(".so") ? "result/" + library : "/bin/true") + " result/" + name);
            script.Add("tar --sort=name --mtime=@0 --owner=0 --group=0 -cf result.tar -C result .");
            using var tar = Uncompressed(source);
            File.WriteAllLines(build, script);
            AddText(tar, "fixture.c", "#include \"value.h\"\n#ifndef QUALIFICATION_TOOL_ADD\n#define QUALIFICATION_TOOL_ADD 0\n#endif\nint fixture_value(void) { return VALUE + QUALIFICATION_TOOL_ADD + " + add + "; }\n");
            if (!missing)
                AddText(tar, "value.h", "#define VALUE " + value + "\n");
        }

        void Check(string name, int? value, bool execute)
        {
            string trace = Combine(report, name + ".execution.json"), log = Combine(report, name + ".log");
            var start = BazelRunner.Command(Root, workspace, ["--batch", "--host_jvm_args=-Xmx768m", "--output_base=" + Combine(report, "base"),
                "--ignore_all_rc_files", "build", "//native:runtime", "--jobs=2", "--strategy=MSBuildGraph=linux-sandbox",
                "--disk_cache=" + Combine(report, "cache"), "--execution_log_json_file=" + trace]);
            var (code, stdout, stderr) = ProcessCapture.Run(start, TimeSpan.FromMinutes(4), timeoutMessage: name);
            File.WriteAllText(log, stdout + stderr);
            Require((code == 0) == value.HasValue, "Unexpected native result: " + log);
            var ran = ExecutionLogs.GraphActions(trace, "RuntimeNative").Where(row => (bool?)row["cacheHit"] != true)
                .Select(row => row["targetLabel"]!.ToString()).ToArray();
            if (value.HasValue)
            {
                var handle = NativeLibrary.Load(Combine(workspace, "bazel-bin/native/runtime.generated", library));
                try
                {
                    var read = Marshal.GetDelegateForFunctionPointer<FixtureValue>(NativeLibrary.GetExport(handle, "fixture_value"));
                    Require(read() == value, "Unexpected fixture value: " + name);
                }
                finally { NativeLibrary.Free(handle); }
            }
            var record = new { value, @case = name, exitCode = code, generationExecuted = ran };
            records.Add(record);
            Write(Combine(report, "report.json"), records);
            Console.WriteLine(JsonSerializer.Serialize(record));
            Require(!value.HasValue || ran.SequenceEqual(execute ? ["//native:runtime"] : Array.Empty<string>()), "Unexpected action count: " + name);
        }

        var savedBuild = File.ReadAllBytes(build);
        File.Move(source, source + ".saved");
        try
        {
            Fixture(7);
            Check("baseline", 7, true);
            Check("noop", 7, false);
            Fixture(7, add: 1);
            Check("source-change", 8, true);
            Fixture(7);
            Check("source-restored", 7, false);
            Fixture(8);
            Check("header-change", 8, true);
            Fixture(7);
            Check("restore-from-cache", 7, false);
            var original = File.ReadAllText(build);
            File.WriteAllText(build, original.Replace("cc -shared", "cc -DQUALIFICATION_TOOL_ADD=1 -shared"));
            try { Check("flags-change", 8, true); }
            finally { File.WriteAllText(build, original); }
            Check("flags-restored", 7, false);
            Fixture(7, missing: true);
            Check("missing-header", null, true);
            Fixture(9);
            Check("retry-after-failure", 9, true);
        }
        finally
        {
            File.Move(source + ".saved", source, true);
            File.WriteAllBytes(build, savedBuild);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int FixtureValue();
}
