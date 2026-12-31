using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal sealed partial class RuntimeSetup
{
    static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    static string? Executable(string tool)
    {
        foreach (var folder in (Env("PATH") ?? "/usr/bin:/bin").Split(PathSeparator))
        {
            string path = GetFullPath(Combine(folder, tool));
            if (File.Exists(path) && (OperatingSystem.IsWindows() ||
                (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0))
                return File.ResolveLinkTarget(path, true)?.FullName ?? path;
        }
        return null;
    }

    string Bazelisk => Executable(Env("RULES_MSBUILD_BAZEL") ?? Env("RULES_MSBUILD_BAZELISK") ?? (string?)Saved?["bazelisk"] ?? "bazelisk")
        ?? throw new InvalidDataException("Provide RULES_MSBUILD_BAZEL, RULES_MSBUILD_BAZELISK or bazelisk on PATH");

    string SdkRoot
    {
        get
        {
            var path = Env("RULES_MSBUILD_DOTNET_ROOT") ?? (string?)Saved?["environment"]?["RULES_MSBUILD_DOTNET_ROOT"];
            if (path == null)
            {
                string mode = Env("RULES_MSBUILD_BAZEL_MODE") ?? "server";
                Require(mode is "batch" or "server", "Expected Bazel mode batch or server");
                string[] flags = mode == "batch" ? ["--batch"] : [];
                path = Run([Bazelisk, .. flags, "run", "//tests/suites:dotnet", "--", "--print-sdk-root"], Root,
                    new Dictionary<string, string> { ["USE_BAZEL_VERSION"] = Version }).Trim();
                Require(path.Length > 0 && !path.Contains('\n'), "Expected one SDK root");
            }
            Require(File.Exists(Combine(path, "dotnet")), "RULES_MSBUILD_DOTNET_ROOT points to a missing bootstrap tool");
            return GetFullPath(path);
        }
    }

    static ProcessStartInfo Command(IEnumerable<string> args, string? cwd, IDictionary<string, string>? env)
    {
        var command = args.ToArray();
        var start = new ProcessStartInfo(command[0], command.Skip(1)) { WorkingDirectory = cwd ?? Environment.CurrentDirectory };
        if (env != null)
            foreach (var (key, value) in env) start.Environment[key] = value;
        return start;
    }

    static int Invoke(IEnumerable<string> command, string? cwd = null, IDictionary<string, string>? env = null)
    {
        using var process = Process.Start(Command(command, cwd, env))!;
        process.WaitForExit();
        return process.ExitCode;
    }

    static string Run(IEnumerable<string> command, string? cwd = null, IDictionary<string, string>? env = null, string? log = null, bool progress = false)
    {
        var start = Command(command, cwd, env);
        if (log != null)
        {
            string capture = progress
                ? "set -o pipefail; \"$@\" 2>&1 | tee -a \"$log\" | awk '/^(Source runtime:|Ready\\.)/ {print; fflush()}'"
                : "exec \"$@\" >>\"$log\" 2>&1";
            int code = Invoke(["bash", "-c", "log=$1; shift; " + capture, "log", log, .. command], cwd, env);
            Require(code == 0, $"{start.FileName} returned non-zero exit status {code}. See {log}");
            return "";
        }
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var result = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Require(process.ExitCode == 0, $"{start.FileName} returned non-zero exit status {process.ExitCode}. {error.Result}");
        return result;
    }

    static JsonObject? Inspect(string name)
    {
        string response;
        try { response = Run(["container", "inspect", name]); }
        catch (InvalidDataException)
        {
            var rows = JsonNode.Parse(Run(["container", "list", "-a", "--format", "json"]))!.AsArray();
            if (rows.Any(row => (string?)row?["id"] == name || (string?)row?["configuration"]?["id"] == name)) throw;
            return null;
        }
        return JsonNode.Parse(response)![0]!.AsObject();
    }

    string BuildImage(string tag, string logName)
    {
        var env = new Dictionary<string, string>
        {
            ["RULES_MSBUILD_BAZELISK"] = Bazelisk,
            ["RULES_MSBUILD_CONTAINER_TAG"] = tag,
            ["RULES_MSBUILD_CONTAINER_VARIANT"] = "full"
        };
        Run(["bash", Combine(FreezeRules(), "scripts/build-apple-container-image.sh")], env: env, log: Combine(Output, logName));
        var record = JsonNode.Parse(Run(["container", "image", "inspect", tag]))![0]!;
        Write(Combine(Output, "image.json"), record);
        var config = record["configuration"]!;
        var name = (string)config["name"]!;
        string image = name[..name.LastIndexOf(':')] + "@" + config["descriptor"]!["digest"];
        ValidateImage(image);
        return image;
    }

    static void Install(string source, string destination)
    {
        // Bazel inputs may be read-only. Replace the directory entry on resume.
        var temp = destination + "." + Guid.NewGuid().ToString("N");
        File.Copy(source, temp);
        File.Move(temp, destination, true);
    }

    static string StageRuntime(string folder)
    {
        // Apple launchers must survive both checkout removal and a Bazel clean.
        var runtime = new DirectoryInfo(GetDirectoryName(typeof(object).Assembly.Location)!);
        string sdk = runtime.Parent!.Parent!.Parent!.FullName;
        string host = Combine(folder, "dotnet");
        Install(Combine(sdk, "dotnet"), host);
        foreach (var relative in new[] { Combine("host", "fxr", runtime.Name), GetRelativePath(sdk, runtime.FullName) })
        {
            Directory.CreateDirectory(Combine(folder, relative));
            foreach (string file in Directory.EnumerateFiles(Combine(sdk, relative)))
                Install(file, Combine(folder, relative, GetFileName(file)));
        }
        return host;
    }

    void WriteLauncher(string kind)
    {
        // Keep the host control executable independent of later checkout edits.
        string folder = Directory.CreateDirectory(Combine(Output, "control")).FullName;
        string assembly = typeof(RuntimeSetup).Assembly.Location;
        foreach (var suffix in new[] { ".dll", ".runtimeconfig.json", ".deps.json" })
        {
            var path = ChangeExtension(assembly, suffix);
            Install(path, Combine(folder, GetFileName(path)));
        }
        string root = apple ? FreezeRules() : Root;
        string host = apple ? StageRuntime(folder) : Environment.ProcessPath!;
        string command = string.Join(' ', new[] { host, Combine(folder, GetFileName(assembly)), kind, Output, "--run" }.Select(Quote));
        File.WriteAllText(Combine(Output, "run.sh"), "#!/usr/bin/env bash\nset -euo pipefail\nexport RULES_MSBUILD_TEST_ROOT=" +
            Quote(root) + "\nexec " + command + (kind == "source" ? " --" : "") + " \"$@\"\n");
    }
}
