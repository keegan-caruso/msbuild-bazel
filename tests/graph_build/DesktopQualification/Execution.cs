internal static partial class Desktop
{
    record Result(int ExitCode, double Seconds, string Stdout, string Stderr)
    {
        public string Text => Stdout + Stderr;
    }

    static ProcessStartInfo Command(string cwd, string file, params string[] args)
    {
        var command = new ProcessStartInfo(file) { WorkingDirectory = cwd };
        foreach (string arg in args) command.ArgumentList.Add(arg);
        return command;
    }

    static Result Execute(ProcessStartInfo command, int seconds = 3000)
    {
        command.UseShellExecute = false;
        command.RedirectStandardInput = command.RedirectStandardOutput = command.RedirectStandardError = true;
        command.StandardOutputEncoding = command.StandardErrorEncoding = Encoding.UTF8;
        var start = Stopwatch.StartNew();
        using var process = Process.Start(command)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(seconds * 1000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(command.FileName + " timed out");
        }
        return new(process.ExitCode, Math.Round(start.Elapsed.TotalSeconds, 3), stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    record Step(string Name, int ExitCode, double Seconds);
    sealed class Workspace(string app, string outputBase, string[] flags, string? logs = null) : IDisposable
    {
        readonly string directory = logs ?? app;
        public List<Step> Steps { get; } = [];
        public double Seconds => Steps[^1].Seconds;
        public string Run(string name, ProcessStartInfo command, bool success = true, bool stdoutOnly = false)
        {
            var result = Execute(command);
            string log = Combine(directory, name + ".log");
            File.WriteAllText(log, result.Text);
            Steps.Add(new(name, result.ExitCode, result.Seconds));
            Write(Combine(directory, "receipts.json"), Steps);
            Require((result.ExitCode == 0) == success, $"{name} returned {result.ExitCode}, see {log}");
            return stdoutOnly ? result.Stdout : result.Text;
        }

        public ProcessStartInfo BazelCommand(string name, string[] args, bool trace = false, string? producer = null)
        {
            int i = Array.IndexOf(args, "--");
            if (i < 0) i = args.Length;
            List<string> arguments = ["--ignore_all_rc_files"];
            if (producer != null) arguments.Add("--batch");
            arguments.Add("--output_base=" + (producer != null ? Combine(directory, "s") : outputBase));
            arguments.AddRange(args[..i]);
            if (args[0] != "shutdown") arguments.AddRange(flags);
            if (trace) arguments.Add("--execution_log_json_file=" + Combine(directory, name + ".execution.json"));
            arguments.AddRange(args[i..]);
            var command = RecoveryTools.Bazel(Root, producer ?? app, arguments);
            if (OperatingSystem.IsWindows() && command.FileName.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
            {
                command.ArgumentList.Insert(0, command.FileName);
                command.FileName = Environment.GetEnvironmentVariable("RULES_MSBUILD_BASH") ??
                    throw new InvalidOperationException("Set RULES_MSBUILD_BASH for a shell launcher");
            }
            return command;
        }

        public string Bazel(string name, string[] args, bool trace = false, string? producer = null) =>
            Run(name, BazelCommand(name, args, trace, producer), stdoutOnly: args[0] == "info");
        public string Bin(string name) => Lines(Bazel(name, ["info", "bazel-bin"]))[^1].Trim();
        public void Dispose()
        {
            try { Bazel("shutdown", ["shutdown"]); }
            catch (Exception ex) when (ex is InvalidDataException or TimeoutException)
            {
                Console.Error.WriteLine(ex.Message);
            }
        }
    }

    static void Smoke(string root)
    {
        string work = Combine(Fresh(root), "workspace");
        CopyTree(Fixture, work);
        string module = Combine(work, "MODULE.bazel");
        File.WriteAllText(module, File.ReadAllText(module).Replace("\"RULES_PATH\"", Encode(Root)));
        using var ws = new Workspace(work, Combine(root, "bazel"), ["--remote_cache=", "--disk_cache="], root);
        ws.Bazel("sync", ["run", "//:sync"]);
        ws.Bazel("sync-check", ["run", "//:sync", "--", "--check"]);
        Require(File.ReadAllText(Combine(work, "graph.generated.json")).Contains("WpfApp/MainWindow.xaml"), "Compiled XAML input is not declared");
        File.AppendAllText(Combine(work, "BUILD.bazel"), "\n" + """
            load(":graph.generated.bzl", "app_graph")
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary")
            app_graph(name="graph", profile_build=True, retain_intermediates=True)
            msbuild_graph_binary(name="wpf", graph=":graph", project="WpfApp/WpfApp.csproj")
            msbuild_graph_binary(name="forms", graph=":graph", project="FormsApp/FormsApp.csproj")
            """ + "\n");
        var results = new List<object>();
        Map? original = null;
        const string logic = "Logic/bin/Release/net11.0/Logic.dll";
        foreach (string version in new[] { "v1", "v2" })
        {
            if (version == "v2")
                foreach (string name in new[] { "Logic/Message.cs", "WpfApp/MainWindow.xaml", "WpfApp/Program.cs" })
                {
                    string path = Combine(work, name);
                    File.WriteAllText(path, File.ReadAllText(path).Replace("v1", "v2"));
                }
            string trace = Combine(root, $"execution-{version}.json");
            ws.Bazel("build-" + version, ["build", "//:graph", "--output_groups=+intermediates,+diagnostics", "--execution_log_json_file=" + trace]);
            var action = RecoveryTools.ExecutionLog(trace, ["MSBuildGraph"], ["cacheHit", "exitCode"]).Single();
            Require((bool?)action["cacheHit"] != true && (int?)action["exitCode"] is null or 0, "Expected one successful fresh graph action");
            string graph = Combine(ws.Bin("bin-" + version), "graph.graph");
            var report = Read<JsonObject>(Combine(graph, "report.json"));
            Write(Combine(root, "graph-" + version + ".json"), report);
            Require(ws.Bazel("wpf-" + version, ["run", "//:wpf"]).Contains($"WPF:STA:compiled-xaml-{version}:desktop-{version}:2"), "Missing WPF events");
            Require(ws.Bazel("forms-" + version, ["run", "//:forms"]).Contains($"WINFORMS:STA:desktop-{version}:2"), "Missing WinForms events");
            var hashes = new[] { "WpfApp/bin/Release/net11.0-windows/WpfApp.dll", "FormsApp/bin/Release/net11.0-windows/FormsApp.dll", logic }
                .ToDictionary(name => name, name => Hash(Combine(graph, "workspace", name)));
            hashes.Add(Baml, Hash(Combine(graph, "intermediates", Baml)));
            if (original != null) Require(hashes[Baml] != original[Baml] && hashes[logic] != original[logic], "Edited input did not change output");
            original = hashes;
            results.Add(new { version, hashes, graph = report });
            Console.WriteLine("PASS " + version + " compiled XAML, WPF and WinForms STA events");
        }
        ws.Bazel("edited-sync-check", ["run", "//:sync", "--", "--check"]);
        Write(Combine(root, "result.json"), new
        {
            sdk = Sdk(Root), bazel = ws.BazelCommand("version", ["version"]).Environment["USE_BAZEL_VERSION"], runs = results, receipts = ws.Steps
        });
    }
}
