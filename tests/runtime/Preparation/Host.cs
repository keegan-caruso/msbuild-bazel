internal static partial class Preparation
{
    static string SdkRoot => Environment.GetEnvironmentVariable("RULES_MSBUILD_DOTNET_ROOT")
        ?? throw new InvalidOperationException("Set RULES_MSBUILD_DOTNET_ROOT");

    static string Run(string exe, IEnumerable<string> arguments, string? cwd = null,
        Dictionary<string, string>? environment = null, string? log = null, bool check = true)
    {
        var start = new ProcessStartInfo(exe, arguments) { WorkingDirectory = cwd ?? Directory.GetCurrentDirectory() };
        if (environment != null)
            foreach (var pair in environment)
                start.Environment[pair.Key] = pair.Value;
        return RunProcess(start, log, check);
    }

    static string RunProcess(ProcessStartInfo start, string? log = null, bool check = true)
    {
        var result = BazelRunner.Execute(start);
        if (log != null) File.AppendAllText(log, result.Log);
        if (check && result.Status != 0)
            throw new InvalidOperationException($"{start.FileName} exited with {result.Status}\n" + (log ?? result.Log));
        return result.Output;
    }

    static string[] Strings(JsonNode? array) => array?.AsArray().Select(value => value!.GetValue<string>()).ToArray() ?? [];
}
