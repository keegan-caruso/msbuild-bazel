using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal static partial class Preparation
{
    static void TrimGuest()
    {
        if (File.Exists("/usr/sbin/fstrim"))
            Run("/usr/sbin/fstrim", ["/"], check: false);
    }

    static ProcessStartInfo LinuxCommand(string output, JsonObject state, string action, string[] application)
    {
        var wrapper = Combine(output, "bazelisk.sh");
        var saved = state["environment"]!.AsObject();
        bool owned = (string?)saved["RULES_MSBUILD_BAZELISK"] == wrapper;
        if ((bool?)(state["identity"] ?? state)["bazelCacheReadOnly"] == true)
            Require(owned && File.Exists(wrapper) && Digest(wrapper) == (string?)state["bazelWrapperSha256"],
                "Saved read-only Bazel wrapper is missing or changed");
        string[] targets = action switch
        {
            "build" => ["//:app", "//:runtime_package"],
            "run" => ["//:app"],
            "test" => ["//:app_test", "//:runtime_test"],
            _ => throw new ArgumentException("Expected build, test or run")
        };
        var command = RecoveryTools.Bazel(Root, (string)state["workspace"]!,
            ["--nosystem_rc", "--nohome_rc", "--noworkspace_rc", "--output_base=" + Combine(output, "bazel"),
             action, .. targets, "--jobs=1", "--strategy=MSBuildGraph=linux-sandbox"]);
        foreach (var (key, value) in saved) command.Environment[key] = (string?)value;
        command.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false";
        command.Environment["MSBUILDUSESERVER"] = "0";
        if (owned)
        {
            command.FileName = wrapper;
            command.Environment["RULES_MSBUILD_BAZEL"] = wrapper;
        }
        string[] extra = action switch
        {
            "run" => ["--", .. application],
            "test" => ["--nocache_test_results", "--test_output=errors"],
            _ => []
        };
        foreach (var arg in extra) command.ArgumentList.Add(arg);
        return command;
    }

    // The parent launcher holds setup.lock from input validation through publication.
    static void LinuxSetup(string output, string archive, string architecture, bool resume)
    {
        Require(OperatingSystem.IsLinux() && architecture == "arm64" && RuntimeInformation.OSArchitecture == Architecture.Arm64, "Expected Linux ARM64");
        string path = Combine(output, "setup.json");
        var state = Read(path);
        Require((string?)state["kind"] == "linux-source-runtime" && (int)state["version"]! == 1, "Unexpected setup state");
        var completed = state["completed"]!.AsArray();
        var managed = Combine(output, "managed");
        var workspace = Combine(output, "workspace");
        var volume = (string?)state["options"]!["host_space_path"] ?? output;
        void Save()
        {
            var temporary = ChangeExtension(path, ".partial");
            Write(temporary, state);
            File.Move(temporary, path, true);
        }
        void Stage(string name, Action<string> action)
        {
            if (completed.Any(item => (string?)item == name)) return;
            Require(new DriveInfo(GetFullPath(volume)).AvailableFreeSpace >= 12L << 30, "At least 12 GiB physical host headroom is required");
            Console.WriteLine("Source runtime: " + name);
            var start = Stopwatch.StartNew();
            var log = Combine(output, "reports", name + ".log");
            using (var writer = new StreamWriter(log) { AutoFlush = true })
            {
                var stdout = Console.Out;
                Console.SetOut(writer);
                try { action(log); }
                catch (Exception error) { writer.WriteLine(error); throw; }
                finally { Console.SetOut(stdout); }
            }
            state["stages"]!.AsArray().Add(new JsonObject { ["name"] = name, ["seconds"] = start.Elapsed.TotalSeconds });
            completed.Add(name);
            Save();
            TrimGuest();
        }
        Stage("managed", _ =>
        {
            List<string> args = [archive, managed, "--slice=runtime-product", "--nuget-http-cache=" + Combine(output, "downloads/nuget-http"),
                "--distdir=" + Combine(output, "downloads/nuget-dist"), "--architecture=" + architecture];
            if (Directory.Exists(managed))
            {
                Require(resume, "Partial managed preparation requires --resume");
                if (File.Exists(Combine(managed, "source/nuget.lock.json")) && !Directory.Exists(Combine(managed, "workspace")))
                    args.Add("--resume");
                else Directory.Delete(managed, true);
            }
            Downloaded(args);
        });
        state["workspace"] = workspace;
        Stage("application", _ =>
        {
            // Compose separately so interrupted application generation leaves managed inputs reusable.
            if (Directory.Exists(workspace)) Directory.Delete(workspace, true);
            CopyTree(Combine(managed, "workspace"), workspace);
            Application(workspace, Combine(output, "native"), false, SdkRoot);
        });
        void Build(string action)
        {
            var command = LinuxCommand(output, state, action, []);
            command.RedirectStandardOutput = command.RedirectStandardError = true;
            using var process = Process.Start(command)!;
            var error = process.StandardError.ReadToEndAsync();
            while (process.StandardOutput.ReadLine() is { } line) Console.WriteLine(line);
            process.WaitForExit();
            Console.Write(error.GetAwaiter().GetResult());
            Require(process.ExitCode == 0, "Bazel " + action + " failed");
        }
        Stage("build", _ => Build("build"));
        Stage("verify", _ => Build("test"));
        var package = Combine(output, "runtime-linux-" + architecture + ".tar.gz");
        var partial = ChangeExtension(package, ".partial");
        File.Copy(Combine(workspace, "bazel-bin/runtime_package.tar.gz"), partial, true);
        File.Move(partial, package, true);
        state["archive"] = package;
        state["ready"] = true;
        Save();
        Console.WriteLine("Runtime package: " + package);
    }

    static void TestLinuxSetup()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var output = folder.FullName;
            var wrapper = Combine(output, "bazelisk.sh");
            File.WriteAllText(wrapper, "owned");
            var state = new JsonObject
            {
                ["workspace"] = Combine(output, "workspace"), ["bazelCacheReadOnly"] = true, ["bazelWrapperSha256"] = Digest(wrapper),
                ["environment"] = new JsonObject
                {
                    ["RULES_MSBUILD_BAZELISK"] = wrapper, ["RULES_MSBUILD_BAZEL"] = "/retired", ["USE_BAZEL_VERSION"] = "9.4.0",
                    ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "true", ["MSBUILDUSESERVER"] = "1"
                }
            };
            var run = LinuxCommand(output, state, "run", ["--describe-runtime", "argument with spaces"]);
            Require(run.WorkingDirectory == Combine(output, "workspace") && run.ArgumentList.Contains("//:app") &&
                run.ArgumentList.TakeLast(3).SequenceEqual(["--", "--describe-runtime", "argument with spaces"]), "Run arguments");
            foreach (var action in new[] { "build", "run", "test" })
            {
                var cmd = LinuxCommand(output, state, action, []);
                Require(cmd.FileName == wrapper && cmd.Environment["RULES_MSBUILD_BAZEL"] == wrapper &&
                    cmd.Environment["USE_BAZEL_VERSION"] == "9.4.0" && cmd.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] == "false" &&
                    cmd.Environment["MSBUILDUSESERVER"] == "0", "Saved environment");
                if (action == "test") Require(cmd.ArgumentList.Contains("--nocache_test_results") && cmd.ArgumentList.Contains("//:runtime_test"), "Test arguments");
            }
            File.WriteAllText(wrapper, "changed");
            Reject(() => LinuxCommand(output, state, "build", []), "missing or changed");
        }
        finally { folder.Delete(true); }
    }
}
