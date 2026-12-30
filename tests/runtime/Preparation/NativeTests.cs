using System.Diagnostics;
using System.Formats.Tar;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static System.IO.Path;

internal static partial class Preparation
{
    static void AddText(TarWriter writer, string name, string text, UnixFileMode mode = (UnixFileMode)0x1a4)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name)
        {
            Mode = mode, ModificationTime = DateTimeOffset.UnixEpoch, DataStream = stream,
        });
    }

    static void TestWorker(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        var output = Directory.CreateDirectory(Combine(root, "worker output")).FullName;
        string manifest = Combine(root, "manifest.json"), pin = Combine(root, "worker.sha256");
        File.WriteAllText(manifest, "{}");
        File.WriteAllText(pin, Digest(manifest) + "\n");
        var driver = new NativeBuild
        {
            Toolchain = pin, Sources = Combine(root, "source.tar"), Script = Combine(root, "worker.sh"),
            Output = Combine(output, "runtime.tar"), Products = [Combine(output, "fixture")]
        };
        using (var writer = new TarWriter(File.Create(driver.Sources), TarEntryFormat.Ustar))
            AddText(writer, "input", "worker fixture");
        File.WriteAllText(driver.Script, """
            set -euo pipefail
            test "$TMPDIR" -ef "$PWD/.tmp"
            test -w "$TMPDIR"
            test "$HOME" = "$TMPDIR"
            test "$TZ" = UTC
            test "$SOURCE_DATE_EPOCH" = 315532800
            test "$ZERO_AR_DATE" = 1
            test "$EXTRA_LDFLAGS" = -Wl,--build-id=sha1
            mkdir result
            cp input result/fixture
            tar -cf result.tar -C result fixture
            """);
        driver.Execute(manifest);
        Require(File.ReadAllText(driver.Products.Single()) == "worker fixture" && File.Exists(driver.Output)
            && !Directory.Exists(Combine(output, "native-scratch")), "Missing worker product or unclean scratch");
        var temp = Environment.GetEnvironmentVariable("TMPDIR");
        Environment.SetEnvironmentVariable("TMPDIR", output);
        try { TestSdkWorker(output, pin, manifest); }
        finally { Environment.SetEnvironmentVariable("TMPDIR", temp); }
        File.AppendAllText(manifest, "\n");
        Reject(() => driver.Execute(manifest), "Toolchain manifest does not match");
    }

    static void TestSdkWorker(string root, string pin, string manifest)
    {
        var sources = Combine(root, "vmr.tar");
        var bootstrap = Combine(root, "bootstrap.tar");
        using (var writer = new TarWriter(File.Create(bootstrap), TarEntryFormat.Ustar))
            AddText(writer, ".dotnet/fixture", "bootstrap");
        using (var writer = new TarWriter(File.Create(sources), TarEntryFormat.Ustar))
            AddText(writer, "build-native.sh", """
                set -euo pipefail
                test "$TMPDIR" -ef "$PWD/../.tmp"
                test "${PWD##*/rules-msbuild-vmr/}" = source
                echo "progress" > "$RULES_MSBUILD_SDK_PROGRESS"
                test -w "$TMPDIR"
                mkdir -p result/sdk
                cp .dotnet/fixture result/sdk/product
                if test -n "${RULES_MSBUILD_SDK_STAGE:-}"; then
                    source "$RULES_MSBUILD_SDK_STAGE"
                else
                    test -z "${RULES_MSBUILD_SDK_INPUTS:-}"
                fi
                tar -cf result.tar -C result sdk
                """);
        var stage = Combine(root, "stage.sh");
        File.WriteAllText(stage, """
            cat "$RULES_MSBUILD_SDK_INPUTS/runtime/member" "$RULES_MSBUILD_SDK_INPUTS/compiler/member" >> result/sdk/product
            """);
        foreach (var name in new[] { "runtime", "compiler" })
        {
            Directory.CreateDirectory(Combine(root, name));
            File.WriteAllText(Combine(root, name, "member"), name);
        }
        foreach (bool staged in new[] { false, true })
        {
            var output = Directory.CreateDirectory(Combine(root, staged ? "assembled" : "full")).FullName;
            string[] stages = staged
                ? ["--sdk-stage", stage, "--sdk-input", Combine(root, "runtime"), "--sdk-input", Combine(root, "compiler")]
                : [];
            var driver = NativeBuild.Parse(["--worker", pin, sources, "build-native.sh", Combine(output, "report.tar"),
                Combine(output, "sdk"), "--bootstrap", bootstrap, .. stages, "--sdk-product"]);
            var scratch = Directory.CreateDirectory(Combine(root, "rules-msbuild-vmr"));
            var marker = Combine(scratch.FullName, "other-build");
            File.WriteAllText(marker, "busy");
            try
            {
                driver.Execute(manifest);
                throw new InvalidOperationException("SDK driver accepted shared scratch");
            }
            catch (IOException error) when (error.Message.Contains("/bin/mkdir failed")) { }
            Require(File.ReadAllText(marker) == "busy", "SDK driver altered another build");
            scratch.Delete(true);
            driver.Execute(manifest);
            Require(!Directory.Exists(scratch.FullName) && !File.Exists(Combine(output, "repositories.log")), "SDK scratch was not cleaned");
            Require(File.ReadAllText(Combine(output, "sdk/product")) == (staged ? "bootstrapruntimecompiler" : "bootstrap")
                && File.Exists(driver.Output) && !Directory.Exists(Combine(output, "native-scratch")), "SDK worker handoff or cleanup failed");
        }
        Require(File.ReadAllText(Combine(root, "runtime/member")) == "runtime", "SDK cleanup changed a component input");
    }

    static void TestNative(string root)
    {
        string version = Combine(root, "eng/native/version");
        Directory.CreateDirectory(version);
        TestWorker(root);
        string props = Combine(root, "eng/Versions.props");
        File.WriteAllText(props, "<Project><PropertyGroup><ProductVersion>10.0.0</ProductVersion><MajorVersion>10</MajorVersion><MinorVersion>0</MinorVersion><PatchVersion>0</PatchVersion></PropertyGroup></Project>");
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
        File.WriteAllText(props, literal.Replace("<ProductVersion>10.0.0", "<ProductVersion>$(MajorVersion).$(MinorVersion).$(PatchVersion)"));
        Require(first.SequenceEqual(Generate()), "Composed native version differs from literal");
        File.WriteAllText(props, literal);
        Require(first.SequenceEqual(Generate()) && first[0].StartsWith("// authored header\n") && first[0].Contains("VER_PRODUCTVERSION 10,0,0,0")
            && first[1].Contains("#define RuntimeAssemblyMajorVersion 10\n") && first[2].Contains("10.0.0 @Commit: " + Commit), "Native version mismatch");
        Reject(() => Versions(root, root, "invalid"), "source commit");
        File.WriteAllText(props, File.ReadAllText(props).Replace("<MajorVersion>10", "<MajorVersion>9"));
        Reject(() => Generate(), "version fields disagree");

        string source = Combine(root, "native");
        Directory.CreateDirectory(source);
        var files = new Dictionary<string, string>
        {
            ["eng/native/version/_version.h"] = "00,00,00,00000 \"0.0.0\"",
            ["eng/native/version/runtime_version.h"] = "MajorVersion 0\nRuntimeProductVersion 0.0.0-dev\n",
            ["artifacts/obj/_version.h"] = "generated product 10.0.0",
            ["artifacts/obj/runtime_version.h"] = "generated runtime 10.0.0",
            ["build-native.sh"] = "old", ["src/native/keep.txt"] = "authored",
        };
        using (var writer = new TarWriter(File.Create(Combine(source, "source.tar")), TarEntryFormat.Ustar))
            foreach (var pair in files)
                AddText(writer, pair.Key, pair.Value);
        foreach (string name in new[] { "toolchain.tar", "bwrap", "Task.csproj" })
            File.WriteAllText(Combine(source, name), "<Project/>");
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
            Require(seen.Count == files.Count && files.All(pair => pair.Key == "build-native.sh" || pair.Value == seen[pair.Key]),
                "Component changed authored inputs");
            foreach (var token in new[] { "-ninja", "-clang18 -arm64", "export CC=clang-18 CXX=clang++-18", "ubuntu/26.04", "clang version 18.1.8" })
                Require(seen["build-native.sh"].Contains(token), "Missing native command: " + token);
        }
    }

    static void NativeSynthetic(string workspace, string report)
    {
        var temporary = Directory.CreateTempSubdirectory();
        try { TestNative(temporary.FullName); }
        finally { temporary.Delete(true); }
        Require(!Directory.Exists(report), "Expected a fresh report directory");
        Directory.CreateDirectory(report);
        var native = Combine(workspace, "native");
        string manifest = Combine(native, "products.json");
        string[] products = File.Exists(manifest) ? Read(manifest)["products"]!.AsObject().Select(p => p.Value!.ToString()).ToArray()
            : ["libcoreclr.so", "libclrjit.so", "corerun"];
        Require(products.All(name => Regex.IsMatch(name, @"\A[a-zA-Z0-9_][a-zA-Z0-9_.-]*\z")), "Invalid native product name");
        string library = products.First(name => name.EndsWith(".so"));
        string source = Combine(native, "source.tar"), toolchain = Combine(native, "toolchain.tar");
        var records = new List<object>();
        void Fixture(int value, int add = 0, bool missing = false)
        {
            List<string> script = ["set -euo pipefail", "test ! -e /work/runtime", "test ! -e /opt/rules_msbuild-toolchain",
                """test "$TZ" = UTC; test "$SOURCE_DATE_EPOCH" = 315532800; test "$ZERO_AR_DATE" = 1""",
                """test "$EXTRA_LDFLAGS" = -Wl,--build-id=sha1""",
                "mkdir result", "cc -shared -fPIC fixture.c \"$EXTRA_LDFLAGS\" -o result/" + library];
            foreach (string name in products.Where(name => name != library))
                script.Add("cp " + (name.EndsWith(".so") ? "result/" + library : "/bin/true") + " result/" + name);
            script.Add("tar --sort=name --mtime=@0 --owner=0 --group=0 -cf result.tar -C result .");
            using var tar = new TarWriter(File.Create(source), TarEntryFormat.Ustar);
            AddText(tar, "build-native.sh", string.Join('\n', script) + "\n");
            AddText(tar, "fixture.c", "#include \"value.h\"\n#ifndef QUALIFICATION_TOOL_ADD\n#define QUALIFICATION_TOOL_ADD 0\n#endif\nint fixture_value(void) { return VALUE + QUALIFICATION_TOOL_ADD + " + add + "; }\n");
            if (!missing)
                AddText(tar, "value.h", "#define VALUE " + value + "\n");
        }

        void Check(string name, int? value, bool execute)
        {
            string trace = Combine(report, name + ".execution.json"), log = Combine(report, name + ".log");
            var start = RecoveryTools.Bazel(Root, workspace, ["--batch", "--host_jvm_args=-Xmx768m", "--output_base=" + Combine(report, "base"),
                "--ignore_all_rc_files", "build", "//native:runtime", "--jobs=2", "--strategy=MSBuildGraph=linux-sandbox",
                "--disk_cache=" + Combine(report, "cache"), "--execution_log_json_file=" + trace]);
            start.RedirectStandardOutput = start.RedirectStandardError = true;
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(240000))
            {
                process.Kill(true);
                throw new TimeoutException(name);
            }
            File.WriteAllText(log, stdout.Result + stderr.Result);
            Require((process.ExitCode == 0) == value.HasValue, "Unexpected native result: " + log);
            var ran = RecoveryTools.GraphActions(trace, "RuntimeNative").Where(row => (bool?)row["cacheHit"] != true)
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
            var record = new { value, @case = name, exitCode = process.ExitCode, generationExecuted = ran };
            records.Add(record);
            Write(Combine(report, "report.json"), records);
            Console.WriteLine(JsonSerializer.Serialize(record));
            Require(!value.HasValue || ran.SequenceEqual(execute ? ["//native:runtime"] : Array.Empty<string>()), "Unexpected action count: " + name);
        }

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
            File.Move(toolchain, toolchain + ".saved");
            try
            {
                int count = 0;
                using (var reader = new TarReader(File.OpenRead(toolchain + ".saved")))
                using (var writer = new TarWriter(File.Create(toolchain)))
                {
                    while (reader.GetNextEntry() is { } entry)
                    {
                        if (entry.Name != "usr/bin/cc")
                            writer.WriteEntry(entry);
                        else
                        {
                            count++;
                            AddText(writer, entry.Name, "#!/bin/sh\nexec /usr/bin/clang -DQUALIFICATION_TOOL_ADD=1 \"$@\"\n", (UnixFileMode)0x1ed);
                        }
                    }
                }
                Require(count == 1, "Expected exactly one compiler");
                Check("tool-change", 8, true);
            }
            finally { File.Move(toolchain + ".saved", toolchain, true); }
            Check("tool-restored", 7, false);
            Fixture(7, missing: true);
            Check("missing-header", null, true);
            Fixture(9);
            Check("retry-after-failure", 9, true);
        }
        finally { File.Move(source + ".saved", source, true); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int FixtureValue();
}
