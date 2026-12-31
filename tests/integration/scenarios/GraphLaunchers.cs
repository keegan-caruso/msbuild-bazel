using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

internal sealed partial class Scenario
{
    private static bool Windows => OperatingSystem.IsWindows();
    private string Bash => Env("RULES_MSBUILD_BASH") is { Length: > 0 } exe ? exe : Env("BAZEL_SH") is { Length: > 0 } shell ? shell : "bash";

    private static ProcessStartInfo Launch(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        foreach (string key in info.Environment.Keys.ToArray())
            if (key.StartsWith("RUNFILES_", StringComparison.Ordinal) ||
                key is "TEST_SRCDIR" or "TEST_TOTAL_SHARDS" or "TEST_SHARD_INDEX" or "TESTBRIDGE_TEST_ONLY" or "TEST_UNDECLARED_OUTPUTS_DIR")
                info.Environment.Remove(key);
        return info;
    }

    private static string Complete(ProcessStartInfo info, int expected = 0, string? diagnostic = null, string? stdin = null)
    {
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (stdin != null) process.StandardInput.Write(stdin);
        process.StandardInput.Close();
        if (!process.WaitForExit(30000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(info.FileName);
        }
        Check(process.ExitCode == expected, $"{info.FileName} exited {process.ExitCode}\n{output.Result}{errors.Result}");
        if (diagnostic != null) Contains(errors.Result, diagnostic);
        return output.Result;
    }

    private static void SmokeProgram()
    {
        Write(WCode, """
            using System;
            using System.Linq;
            using System.Text.Json;
            Console.WriteLine("SMOKE_PROBE=" + JsonSerializer.Serialize(new {
                version = Environment.Version.ToString(),
                corelib = typeof(object).Assembly.Location,
                root = Environment.GetEnvironmentVariable("DOTNET_ROOT"),
                host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"),
                roots = new[] { "X64", "X86", "ARM", "ARM64" }.Select(arch => Environment.GetEnvironmentVariable("DOTNET_ROOT_" + arch)).ToArray(),
                multilevel = Environment.GetEnvironmentVariable("DOTNET_MULTILEVEL_LOOKUP"),
                coreRoot = Environment.GetEnvironmentVariable("CORE_ROOT"),
                args,
            }));
            return args.Length > 0 && args[0] == "exit-seven" ? 7 : 0;
            """);
    }

    private void ExecutableSmoke()
    {
        Save("contract.json", Chain(1));
        SmokeProgram();
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph","msbuild_graph_binary","msbuild_graph_runner","msbuild_graph_test")
            msbuild_graph_runner(name="runner")
            msbuild_graph(name="graph",runner=":runner",contract="contract.json",srcs=["P0/P0.csproj","P0/Code.cs","Directory.Build.props","global.json"])
            msbuild_graph_binary(name="missing",graph=":graph",assembly="P0/bin/Release/net11.0/Missing.dll")
            msbuild_graph_test(name="smoke",graph=":graph",assembly="P0/bin/Release/net11.0/P0.dll")
            msbuild_graph_test(name="writable",graph=":graph",assembly="P0/bin/Release/net11.0/P0.dll",expected_exit_code=7,args=["exit-seven"],test_working_directory="work",test_output_dirs=["results"])
            """);
        Bazel("test", "//:smoke", "//:writable", "--nocache_test_results", "--test_output=errors");
        if (standalone != null)
        {
            string launcher = Path.GetFullPath(Windows ? "bazel-bin/smoke.exe" : "bazel-bin/smoke");
            ProbeLauncher(launcher, launcher + ".runfiles", launcher + ".runfiles_manifest");
        }
        Contains(Fails("build", "//:missing"), "Missing.dll");
        string failed = Fails("test", "//:smoke", "--nocache_test_results", "--test_output=errors", "--test_arg=exit-seven");
        Contains(failed, "FAILED");
        Contains(failed, "SMOKE_PROBE=");
        Contains(Fails("test", "//:smoke", "--nocache_test_results", "--test_output=errors", "--test_filter=Some.Test"), "filtering");
    }

    private void ProbeLauncher(string launcher, string tree, string manifest)
    {
        string hostile = Scratch + "/ambient SDK", marker = Scratch + "/ambient-invoked";
        Script(hostile + "/dotnet", $"#!/bin/sh\ntouch \"{marker}\"\nexit 89\n");
        JsonNode Probe(string[] args, int status = 0, string? error = null, params (string, string)[] flags)
        {
            var info = Launch(launcher, args);
            var env = info.Environment;
            env["PATH"] = hostile + Path.PathSeparator + env["PATH"];
            env["DOTNET_HOST_PATH"] = hostile + "/dotnet";
            env["DOTNET_ROOT"] = env["DOTNET_ROOT_X64"] = env["DOTNET_ROOT_ARM64"] = env["CORE_ROOT"] = hostile;
            env["DOTNET_MULTILEVEL_LOOKUP"] = "1";
            if (Windows)
            {
                env["RUNFILES_MANIFEST_FILE"] = manifest;
                env["RUNFILES_MANIFEST_ONLY"] = "1";
            }
            else env["RUNFILES_DIR"] = tree;
            foreach (var (key, value) in flags) env[key] = value;
            string output = Complete(info, status, error);
            Check(!File.Exists(marker), "Ambient dotnet executed");
            if (error == null) return JsonNode.Parse(output.Split('\n').Single(l => l.StartsWith("SMOKE_PROBE=", StringComparison.Ordinal))[12..])!;
            Check(!output.Contains("SMOKE_PROBE="), output);
            return new JsonObject();
        }
        string[] args = ["space argument", "", "quote'and\"double", "*", "$HOME", "--option=value"];
        var data = Probe(args);
        string selected = data["root"]!.ToString(), core = data["corelib"]!.ToString();
        string Canonical(string path) => Windows ? Path.GetFullPath(path) : Run("realpath", path).Trim();
        var empty = Directory.CreateDirectory(Scratch + "/missing declared runtime").FullName;
        if (Windows)
        {
            string[] entries = File.ReadAllLines(manifest);
            string Target(string line)
            {
                string target = line.TrimStart().Split(' ', 2)[1];
                return line.StartsWith(' ') ? target.Replace("\\s", " ").Replace("\\n", "\n").Replace("\\b", "\\") : target;
            }
            var remaining = entries.Where(line => !string.Equals(Canonical(Target(line)), Canonical(selected), StringComparison.OrdinalIgnoreCase)).ToArray();
            Check(remaining.Length < entries.Length, selected);
            string missing = Scratch + "/missing-runtime.manifest";
            File.WriteAllLines(missing, remaining);
            Probe([], 1, "declared runtime host", ("RUNFILES_MANIFEST_FILE", missing));
        }
        else
        {
            // Keep the bootstrap library so this tests a missing host, not adjacent-tree discovery.
            CopyLibrary(tree + "/" + LibraryKey, empty + "/" + LibraryKey);
            Check(selected.StartsWith(tree + "/", StringComparison.Ordinal), selected);
            Probe([], 1, "declared runtime host", ("RUNFILES_DIR", empty), ("RUNFILES_MANIFEST_FILE", ""), ("RUNFILES_MANIFEST_ONLY", "0"));
        }
        Check((string?)data["version"] == "11.0.1" && Directory.GetParent(core)!.Name == "11.0.1", data.ToString());
        // A runfiles tree may link each file individually while the SDK directory itself is real.
        string declared = Path.Combine(selected, "shared", "Microsoft.NETCore.App", "11.0.1", "System.Private.CoreLib.dll");
        Check(string.Equals(Canonical(core), Canonical(declared), Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), data.ToString());
        Check(Canonical(data["host"]!.ToString()) == Canonical(Path.Combine(selected, Windows ? "dotnet.exe" : "dotnet")), data.ToString());
        Check(data["roots"]!.AsArray().Count == 4 && data["roots"]!.AsArray().All(p => Canonical(p!.ToString()) == Canonical(selected)), data.ToString());
        Check((string?)data["multilevel"] == "0" && data["coreRoot"] == null && data["args"]!.Deserialize<string[]>()!.SequenceEqual(args), data.ToString());
        Check((string?)Probe(["exit-seven"], 7)["args"]![0] == "exit-seven", "Exit argument lost");
        Probe([], 1, "filtering", ("TESTBRIDGE_TEST_ONLY", "Some.Test"));
        Probe([], 1, "sharding", ("TEST_TOTAL_SHARDS", "2"), ("TEST_SHARD_INDEX", "0"));
        Probe([], 1, "sharding", ("TEST_TOTAL_SHARDS", "1"), ("TEST_SHARD_INDEX", "1"));
        Probe([], 0, null, ("TEST_TOTAL_SHARDS", "1"), ("TEST_SHARD_INDEX", "0"));
    }

    private static void Script(string path, string contents)
    {
        Write(path, contents);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute);
    }

    // The declared host executes this branch of the same assembly from a private runtime.
    private static int LauncherHost(string[] args)
    {
        if (args is ["sleep"]) { Thread.Sleep(60000); return 0; }
        if (args.Contains("graceful"))
        {
            using var stop = new ManualResetEventSlim();
            using var registration = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => { context.Cancel = true; stop.Set(); });
            Console.WriteLine("ready");
            if (!stop.Wait(30000)) return 1;
            Console.WriteLine("stopped");
            return 0;
        }
        string? Variable(string name) => Environment.GetEnvironmentVariable(name);
        if (args.Contains("hang"))
        {
            Write(Variable("HOST_PID_FILE")!, Environment.ProcessId.ToString());
            using var child = Process.Start(HostDotnet, [Assembly.GetExecutingAssembly().Location, "launcher-host", "sleep"])!;
            Write(Variable("PID_FILE")!, child.Id.ToString());
            Thread.Sleep(60000);
        }
        if (args.Contains("write"))
        {
            Write("App.dll", "changed");
            Write(".hidden", "changed");
            Write("../results with space/nested/file", "output");
        }
        if (args.Contains("copyfail"))
        {
            string target = Variable("TEST_UNDECLARED_OUTPUTS_DIR") + "/files/results with space/nested";
            Directory.Delete(target);
            Write(target, "collision");
        }
        // Read the terminal's canonical byte stream without Console.In entering interactive editing mode.
        using var stdin = new StreamReader(Console.OpenStandardInput());
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            args, cwd = Environment.CurrentDirectory, stdin = stdin.ReadToEnd(),
            executable = OperatingSystem.IsWindows() || File.GetUnixFileMode(".hidden").HasFlag(UnixFileMode.UserExecute),
            root = Variable("DOTNET_ROOT"), core = Variable("CORE_ROOT"), custom = Variable("CUSTOM")
        }));
        return args.Contains("seven") ? 7 : 0;
    }

    private static void CopyLibrary(string library, string destination)
    {
        Copy(library, destination);
        Copy(Path.Combine(Path.GetDirectoryName(library)!, "runfiles.sh"),
            Path.Combine(Path.GetDirectoryName(destination)!, "runfiles.sh"));
    }

    private const string LibraryKey = "bazel_tools/tools/bash/runfiles/runfiles.bash";
    private string BashPath(string path) => Windows ? Run(Bash, "-c", "cygpath -au \"$1\"", "--", path).Trim() : path;
    private ProcessStartInfo Shell(string file, params string[] args)
    {
        if (!Windows) return Launch(file, args);
        // MSYS interprets bare apostrophes from a native Windows command line.
        var info = Launch(Bash);
        info.Arguments = string.Join(' ', args.Prepend(file).Select(value => "\"" + value.Replace("\"", "\\\"") + "\""));
        return info;
    }

    private void Launcher()
    {
        string tree = Consumer + "/runfiles space", app = tree + "/_main/tests/integration/probe_app";
        string host = tree + "/_main/tests/integration/probe_host";
        string library = Path.GetFullPath(Env("RUNFILES_LIBRARY"), runfiles);
        CopyLibrary(library, tree + "/" + LibraryKey);
        Copy(Rules + "/msbuild/private/project_launch.sh.tpl", tree + "/_main/msbuild/private/project_launch.sh.tpl");
        Write(app + "/App.dll", "assembly");
        File.SetAttributes(app + "/App.dll", FileAttributes.ReadOnly);
        Script(app + "/.hidden", "hidden");
        Script(host + "/host", "#!/usr/bin/env bash\nexec \"$PROBE_DOTNET\" \"$PROBE_ASSEMBLY\" launcher-host \"$@\"\n");
        string launcher = Consumer + "/launcher";
        void Generate(string mode)
        {
            Copy(IntegrationDir + "/launch_" + mode, launcher);
            Run(Bash, "-n", launcher);
        }
        ProcessStartInfo Start(params string[] args)
        {
            var info = Shell(launcher, args);
            var env = info.Environment;
            env["RUNFILES_DIR"] = tree;
            env["CORE_ROOT"] = "ambient";
            env["PROBE_DOTNET"] = BashPath(HostDotnet);
            env["PROBE_ASSEMBLY"] = Assembly.GetExecutingAssembly().Location;
            return info;
        }
        Generate("binary");
        string[] argv = ["space argument", "", "$HOME", "a'b"];
        Directory.CreateDirectory("relative tmp");
        var relative = Start(argv);
        relative.Environment["RUNFILES_DIR"] = "runfiles space";
        relative.Environment["TEST_TMPDIR"] = "relative tmp";
        var observed = JsonNode.Parse(Complete(relative, stdin: "stdin payload"))!;
        Check(observed["args"]!.Deserialize<string[]>()!.Skip(1).SequenceEqual(argv), observed.ToString());
        Check((bool)observed["executable"]! && observed["core"] == null && (string?)observed["custom"] == "space ' $value", observed.ToString());
        Check((string?)observed["stdin"] == "stdin payload" && !Directory.Exists(observed["cwd"]!.ToString()), observed.ToString());
        Complete(Start("seven"), 7);
        Generate("writable");
        var write = Start("write", "seven");
        write.Environment["TEST_UNDECLARED_OUTPUTS_DIR"] = Consumer + "/outputs";
        Check(JsonNode.Parse(Complete(write))!["cwd"] != null && Read("outputs/files/results with space/nested/file") == "output", "Output not collected");
        Check(Read(app + "/App.dll") == "assembly", "Runtime input mutated");
        if (Windows)
        {
            var fail = Start("write", "seven", "copyfail");
            fail.Environment["TEST_UNDECLARED_OUTPUTS_DIR"] = Consumer + "/failed-outputs";
            var state = JsonNode.Parse(Complete(fail, 1, "Failed to collect test output directories"))!;
            Check(!Directory.Exists(state["cwd"]!.ToString()) && Read("failed-outputs/files/results with space/nested") == "collision", "Copy-out cleanup");
        }
        Complete(Start(), 1);
        var filter = Start();
        filter.Environment["TESTBRIDGE_TEST_ONLY"] = "filter";
        Complete(filter, 1, "filtering");
        Generate("corerun");
        Check(Path.GetFullPath(JsonNode.Parse(Complete(Start()))!["core"]!.ToString()) == Path.GetFullPath(host), "CORE_ROOT");
        Generate("conflict");
        Complete(Start(), 1, "Conflicting");
        Generate("corerun");
        CheckCancellation(Start("hang"));
        if (!Windows)
        {
            Generate("binary");
            using var graceful = Process.Start(Start("graceful"))!;
            try
            {
                Check(graceful.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)).Result == "ready", "Host not ready");
                Run("kill", "-INT", graceful.Id.ToString());
                Check(graceful.WaitForExit(8000) && graceful.ExitCode == 130 && graceful.StandardOutput.ReadToEnd().Trim() == "stopped", "SIGINT");
            }
            finally { if (!graceful.HasExited) graceful.Kill(true); }
            var tty = Start();
            tty.FileName = Env("RULES_MSBUILD_PYTHON") is { Length: > 0 } python ? python : "python3";
            tty.ArgumentList.Add(runfiles + "/tests/graph_build/launcher_tty.py");
            tty.ArgumentList.Add(launcher);
            tty.Environment["PID_FILE"] = Consumer + "/pid";
            tty.Environment["HOST_PID_FILE"] = Consumer + "/host-pid";
            Complete(tty);
            CheckChild();
        }
        RunfilesControls(library);
    }

    private static void CheckChild()
    {
        var ps = Invoke("ps", ["-o", "stat=", "-p", Read("pid")], stdoutOnly: true, alternateExit: 1).Trim();
        Check(ps.Length == 0 || ps.StartsWith('Z'), "Child survived cancellation: " + ps);
    }

    private void CheckCancellation(ProcessStartInfo start)
    {
        start.Environment["PID_FILE"] = Consumer + "/pid";
        start.Environment["HOST_PID_FILE"] = Consumer + "/host-pid";
        if (Windows)
        {
            Write("observer", "case \"$0\" in */launcher|*\\\\launcher) printf '%s' \"$$\" > \"$CONTROL_PID_FILE\" ;; esac\n");
            start.Environment["BASH_ENV"] = BashPath(Consumer + "/observer");
            start.Environment["CONTROL_PID_FILE"] = Consumer + "/signal-pid";
        }
        using var launcher = Process.Start(start)!;
        using var sibling = Windows ? Process.Start(HostDotnet, [Assembly.GetExecutingAssembly().Location, "launcher-host", "sleep"])! : null;
        List<Process> children = [];
        try
        {
            Check(SpinWait.SpinUntil(() => File.Exists("pid") && new FileInfo("pid").Length > 0, 8000), "Child did not start");
            if (Windows)
            {
                foreach (string name in new[] { "host-pid", "pid" }) children.Add(Process.GetProcessById(int.Parse(Read(name))));
                Run(Bash, "-c", "kill -TERM \"$1\"", "--", Read("signal-pid"));
            }
            else Run("kill", "-TERM", launcher.Id.ToString());
            Check(launcher.WaitForExit(8000) && launcher.ExitCode == 143, "Launcher did not exit on TERM");
            if (Windows)
                Check(children.All(child => child.WaitForExit(5000)) && !sibling!.HasExited, "Native cancellation ownership");
            else CheckChild();
        }
        finally
        {
            if (!launcher.HasExited) launcher.Kill(true);
            if (sibling != null && !sibling.HasExited) sibling.Kill();
            foreach (var child in children)
            {
                if (!child.HasExited) child.Kill();
                child.Dispose();
            }
        }
    }

    private void RunfilesControls(string library)
    {
        string workspace = Environment.CurrentDirectory;
        const string logical = "repo/escaped key";
        string lookup = workspace + "/lookup", directory = workspace + "/library tree", physical = workspace + "/payload space";
        string manifest = workspace + "/lookup manifest";
        Copy(IntegrationDir + "/lookup", lookup);
        CopyLibrary(library, directory + "/" + LibraryKey);
        Write(physical, "payload");
        Copy(physical, directory + "/" + logical);
        void Resolve(string expected, string context, params (string, string)[] settings)
        {
            var info = Shell(lookup, logical);
            foreach (var (name, value) in settings) info.Environment[name] = value;
            string output = Complete(info);
            string Native(string path) => Windows ? path.Replace('\\', '/') : path;
            Check(output == $"{BashPath(expected)}\0{Native(expected)}\0{Native(context)}\0", "Wrong runfile resolution: " + output);
        }
        Resolve(directory + "/" + logical, directory, ("RUNFILES_DIR", directory));
        Resolve(directory + "/" + logical, directory, ("TEST_SRCDIR", "library tree"));
        string adjacent = lookup + ".runfiles";
        Copy(directory, adjacent);
        Resolve(adjacent + "/" + logical, adjacent);
        Delete(adjacent);
        string bootstrap = workspace + (Windows ? "/bootstrap library space.bash" : "/bootstrap library space\\name.bash");
        CopyLibrary(library, bootstrap);
        void Manifest(string target, string entry)
        {
            static string Escape(string path) => path.Replace("\\", "\\b").Replace("\n", "\\n");
            Write(manifest, $" {LibraryKey} {Escape(target)}\n repo/escaped\\skey {Escape(entry)}\n");
        }
        Manifest(bootstrap, physical);
        Resolve(physical, manifest, ("RUNFILES_DIR", directory), ("RUNFILES_MANIFEST_FILE", "lookup manifest"), ("RUNFILES_MANIFEST_ONLY", "1"));
        Copy(manifest, directory + "/MANIFEST");
        Resolve(physical, directory + "/MANIFEST", ("RUNFILES_DIR", directory), ("RUNFILES_MANIFEST_ONLY", "1"));
        Resolve(physical, manifest, ("RUNFILES_MANIFEST_FILE", "lookup manifest"), ("RUNFILES_MANIFEST_ONLY", "1"));
        foreach (string suffix in new[] { ".runfiles_manifest", ".exe.runfiles_manifest" })
        {
            adjacent = lookup + suffix;
            Copy(manifest, adjacent);
            Resolve(physical, adjacent);
            Delete(adjacent);
        }
        var missing = Shell(lookup, "repo/missing");
        missing.Environment["RUNFILES_MANIFEST_FILE"] = manifest;
        Complete(missing, 1, "missing runfile");
        if (Windows) return;
        string newline = workspace + "/payload ending\n", trailing = workspace + "/library ending\n";
        Write(newline, "payload");
        CopyLibrary(library, trailing);
        foreach (string path in new[] { bootstrap, trailing })
        {
            Manifest(path, newline);
            Resolve(newline, manifest, ("RUNFILES_MANIFEST_FILE", manifest));
        }
    }
}
