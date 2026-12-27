internal sealed partial class Qualification
{
    private string Probe(string folder, string name, params string[] inputs)
    {
        string parent = GetDirectoryName(folder)!;
        while (!Directory.Exists(parent)) parent = GetDirectoryName(parent)!;
        string destination = Combine(Resolved(parent), GetRelativePath(parent, folder));
        foreach (var input in inputs.Select(path => Resolved(path)))
            Require(!(destination + DirectorySeparatorChar).StartsWith(input + DirectorySeparatorChar, StringComparison.Ordinal),
                "Probe results must be separate from all inputs");
        Fresh(folder);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var driver = Directory.CreateDirectory(Combine(folder, "driver")).FullName;
        var project = Combine(driver, "Probe.csproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        File.Copy(Combine(Here, name + "Verification.cs.txt"), Combine(driver, "Program.cs"));
        Run(Rules, ["build", project, "-c", "Release", "-p:UseSharedCompilation=false", "-p:NuGetAudit=false", "-warnaserror"],
            Combine(folder, "build.log"), executable: Dotnet);
        return Combine(driver, "bin/Release/net11.0/Probe.dll");
    }

    private static Process Interactive(string executable, params string[] args)
    {
        var start = new ProcessStartInfo(executable) { RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }
    private static string Receive(Process child) => child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult()
        ?? throw new InvalidOperationException("Unexpected end of host response");
    private static void Close(Process child)
    {
        child.StandardInput.Close();
        if (!child.WaitForExit(30000)) child.Kill(true);
        child.WaitForExit();
        Require(child.ExitCode == 0, "Host process failed");
    }

    private void VerifySdk(Options options)
    {
        string sdk = Resolved(Required(options, "sdk"));
        bool copy = options.Flag("copy");
        string folder = options.Paths(1)[0], hash = Combine(folder, "hash.json");
        var probe = Probe(folder, "Sdk", sdk);
        Dot(Rules, [probe, Tool("GraphBuild"), sdk, hash, .. copy ? new[] { Combine(folder, "owned-sdk") } : Array.Empty<string>()]);
        if (OperatingSystem.IsLinux())
        {
            string mount = Directory.CreateDirectory(Combine(folder, "borrowed")).FullName;
            string payload = Combine(mount, "payload");
            File.WriteAllText(payload, "original");
            using var child = Interactive("/usr/bin/bwrap", "--die-with-parent", "--unshare-user", "--unshare-pid",
                "--unshare-ipc", "--unshare-uts", "--cap-drop", "ALL", "--ro-bind", "/", "/", "--ro-bind", mount, mount,
                "/usr/bin/python3", Host, "borrowed", payload);
            try
            {
                Require(Receive(child) == "ready", "Borrowed mount was writable");
                File.WriteAllText(payload, "changed");
                child.StandardInput.WriteLine();
            }
            finally { Close(child); }
            Write(Combine(folder, "ownership.json"), new { childWritesRejected = true, externalMutationVisible = true,
                scope = "borrowed bind-mount control; deliberately bypasses Bazel input tracking; not a Bazel cache fault" });
        }
        Console.WriteLine(File.ReadAllText(hash));
    }

    private void VerifyPackages(Options options)
    {
        string source = Resolved(Required(options, "workspace")), contract = Resolved(Required(options, "contract"));
        string sdk = Resolved(Required(options, "sdk")), artifact = Resolved(Required(options, "prepared"));
        string[] runners = [Resolved(options.Value("runner") ?? Tool("GraphBuild")), .. options.Values("compare-runner").Select(path => Resolved(path))];
        int samples = options.Positive("samples") ?? 5;
        bool apply = options.Flag("apply"), profile = options.Flag("profile"), cold = options.Flag("cold");
        Require(apply ? OperatingSystem.IsLinux() : !(profile || cold || runners.Length > 1), "Comparison, profiling and cold samples require --apply on Linux");
        string folder = options.Paths(1)[0], report = Combine(folder, "report.json");
        var probe = Probe(folder, "Package", source, sdk, artifact);
        var rows = new JsonArray();
        if (!apply)
        {
            JsonNode summary = new JsonObject();
            for (int sample = 0; sample < samples; sample++)
            {
                string path = Combine(folder, $"sample-{sample}.json");
                Dot(Rules, probe, runners[0], source, contract, sdk, artifact, path);
                summary = Read(path);
                foreach (var row in summary["rows"]!.AsArray())
                {
                    row!["sample"] = sample;
                    rows.Add(row.DeepClone());
                }
            }
            string reason = OperatingSystem.IsLinux() ? Run(folder, [Host, "immutable", Combine(folder, "immutable-control")], executable: Python).Output.Trim() : "Linux required";
            summary["rows"] = rows;
            summary["freshProcessPerSample"] = true;
            summary["immutableControl"] = reason == "verified"
                ? JsonSerializer.SerializeToNode(new { scope = "kernel byte-immutability probe only; no worker/path reuse qualification", supported = true, writesRejected = true })
                : JsonSerializer.SerializeToNode(new { scope = "kernel byte-immutability probe only", supported = false, reason });
            summary["runnerSha256"] = Digest(runners[0]);
            summary["contractSha256"] = Digest(contract);
            Write(report, summary);
            Print(summary);
            return;
        }
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var workspace = Directory.CreateDirectory(Combine(folder, "workspace")).FullName;
        string prepared = Combine(folder, "artifact/prepared");
        var inputs = Read(contract)["Restore"]!["Inputs"]!.Deserialize<HashSet<string>>()!;
        foreach (string directory in new[] { ".package-source", ".graph-tools" })
        {
            string path = Combine(source, directory);
            if (!Directory.Exists(path)) continue;
            var files = directory == ".package-source" ? Directory.GetFiles(path, "*.nupkg") : Directory.GetFiles(path, "*", SearchOption.AllDirectories);
            inputs.UnionWith(files.Select(file => GetRelativePath(source, file)));
        }
        foreach (var path in inputs)
        {
            string target = Inside(workspace, path);
            Directory.CreateDirectory(GetDirectoryName(target)!);
            File.Copy(Combine(source, path), target);
        }
        var manifest = Combine(prepared, "manifest.json");
        // Stage the complete artifact, including any unexpected files the production
        // verifier must see. Only the disposable copy is rebound to each runner.
        foreach (string file in Directory.EnumerateFiles(artifact, "*", SearchOption.AllDirectories))
        {
            string target = Combine(prepared, GetRelativePath(artifact, file));
            Directory.CreateDirectory(GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        var records = Read(manifest)["Files"]!.AsObject();
        foreach (var (path, record) in records)
            File.SetUnixFileMode(Inside(prepared, path), (UnixFileMode)(int)record!["Mode"]!);
        File.SetUnixFileMode(manifest, (UnixFileMode)0x1a4);
        string packages = Combine(prepared, ".nuget");
        string local = Directory.CreateDirectory(Combine(workspace, ".nuget")).FullName;
        for (int sample = 0; sample < samples; sample++)
        for (int index = 0; index < runners.Length; index++)
        {
            int candidate = (sample + index) % runners.Length;
            string path = Combine(folder, $"sample-{sample}-runner-{candidate}.json");
            void Invoke(string mount, params string[] args) => Run(folder, ["--die-with-parent", "--bind", "/", "/", "--ro-bind", mount, mount,
                "--ro-bind", packages, local, "--", Dotnet, probe, runners[candidate], workspace, contract, sdk, prepared, path, .. args], executable: "bwrap");
            Invoke(packages, "--rekey");
            if (cold)
            {
                Run(folder, [], executable: "sync");
                File.WriteAllText("/proc/sys/vm/drop_caches", "3\n");
            }
            if (profile) Invoke(prepared, "--apply", "profile");
            else Invoke(prepared, "--apply");
            var row = Read(path);
            row["sample"] = sample;
            row["candidate"] = candidate;
            row["runnerSha256"] = Digest(runners[candidate]);
            rows.Add(row);
            foreach (var key in records.Select(x => x.Key).Where(k => !k.StartsWith(".nuget/", StringComparison.Ordinal)))
                File.Delete(Inside(workspace, key));
        }
        Write(report, new { rows, profiled = profile, cold, freshProcessPerSample = true, runnerSha256 = Digest(runners[0]) });
        Directory.Delete(GetDirectoryName(prepared)!, true);
        Directory.Delete(workspace, true);
        Console.WriteLine(File.ReadAllText(report));
    }
}
