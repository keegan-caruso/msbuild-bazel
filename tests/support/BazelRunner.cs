using static Harness;

internal abstract class BazelRunner
{
    protected static readonly string Rules = SafePaths.Resolved(TestRoot);
    protected static string Python => Env("RULES_MSBUILD_PYTHON", "python3");
    protected static string Bazel => Env("RULES_MSBUILD_BAZEL", Env("RULES_MSBUILD_BAZELISK", "bazelisk"));
    protected static JsonNode Read(string path) => ReadNode(path);

    internal static ProcessStartInfo Command(string root, string workspace, IEnumerable<string> args)
    {
        var command = new ProcessStartInfo(Bazel) { WorkingDirectory = workspace };
        if (OperatingSystem.IsWindows() && GetExtension(Bazel).Equals(".sh", StringComparison.OrdinalIgnoreCase))
        {
            command.FileName = Env("RULES_MSBUILD_BASH") ?? throw new InvalidOperationException("Set RULES_MSBUILD_BASH for a shell launcher");
            command.ArgumentList.Add(Bazel);
        }
        string[] arguments = args.ToArray();
        if (arguments.FirstOrDefault() != "--version")
        {
            var mode = Env("RULES_MSBUILD_BAZEL_MODE") ?? "server";
            if (mode is not ("server" or "batch")) throw new ArgumentException("Expected server or batch mode");
            if (mode == "batch" && !arguments.TakeWhile(a => a != "--").Contains("--batch"))
                command.ArgumentList.Add("--batch");
        }
        foreach (var argument in arguments) command.ArgumentList.Add(argument);
        command.Environment["USE_BAZEL_VERSION"] = Env("USE_BAZEL_VERSION") ?? File.ReadAllText(Path.Combine(root, ".bazelversion")).Trim();
        return command;
    }

    internal sealed record Result(int Status, string Output, string Errors = "")
    {
        public string Log => Output + Errors;
        public string[] Lines => Log.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    // Tests inject only the external process boundary, including its command, cwd and environment.
    protected Func<ProcessStartInfo, Result>? simulate { get; init; }
    protected Result Run(string cwd, string[] args, string? log = null, int seconds = 7200, bool? success = true,
                       string? executable = null, Dictionary<string, string>? environment = null)
    {
        var start = executable == null ? Command(Rules, cwd, args) : new ProcessStartInfo(executable, args) { WorkingDirectory = cwd };
        if (executable != null)
            start.Environment["USE_BAZEL_VERSION"] = Env("USE_BAZEL_VERSION", File.ReadAllText(Combine(Rules, ".bazelversion")).Trim());
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        if (environment != null)
            foreach (var (key, value) in environment) start.Environment[key] = value;
        var result = simulate?.Invoke(start) ?? Execute(start, seconds);
        if (log != null) File.WriteAllText(log, result.Log);
        if (success.HasValue && success.Value != (result.Status == 0))
            throw new InvalidOperationException($"{start.FileName} exited {result.Status} {log}\n{result.Log[Math.Max(0, result.Log.Length - 5000)..]}");
        return result;
    }

    protected sealed class BazelSession(BazelRunner runner, string workspace, string[] startup, string logs, int timeout,
        Dictionary<string, string>? environment = null) : IDisposable
    {
        public Result Invoke(string name, params string[] arguments) =>
            runner.Run(workspace, [.. startup, .. arguments], Combine(logs, name + ".log"), timeout, environment: environment);

        public void Dispose() => Invoke("shutdown", "shutdown");
    }

    internal static Result Execute(ProcessStartInfo start, int? seconds = null)
    {
        var (code, stdout, stderr) = ProcessCapture.Run(start, seconds.HasValue ? TimeSpan.FromSeconds(seconds.Value) : null);
        return new(code, stdout, stderr);
    }

    internal static int StreamLog(ProcessStartInfo info, string? log, bool check = true, double? timeout = null)
    {
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        using var file = log == null ? null : File.CreateText(log);
        using var process = Process.Start(info)!;
        async Task Drain()
        {
            await foreach (var line in process.ReadAllLinesAsync().ConfigureAwait(false))
                file?.WriteLine(line.Content);
        }
        var drain = Drain();
        try
        {
            ProcessCapture.Wait(process, timeout.HasValue ? TimeSpan.FromSeconds(timeout.Value) : null, log);
        }
        finally
        {
            drain.GetAwaiter().GetResult();
        }
        Harness.Require(!check || process.ExitCode == 0, $"{info.FileName} exited with {process.ExitCode}, see {log}");
        return process.ExitCode;
    }
}
