using System.Diagnostics;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal static partial class Preparation
{
    static string SdkRoot => Environment.GetEnvironmentVariable("RULES_MSBUILD_DOTNET_ROOT")
        ?? throw new InvalidOperationException("Set RULES_MSBUILD_DOTNET_ROOT");

    static string Run(string exe, IEnumerable<string> arguments, string? cwd = null,
        Dictionary<string, string>? environment = null, string? log = null, bool check = true)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd ?? Directory.GetCurrentDirectory(),
        };
        foreach (string arg in arguments)
            start.ArgumentList.Add(arg);
        if (environment != null)
            foreach (var pair in environment)
                start.Environment[pair.Key] = pair.Value;
        return RunProcess(start, log, check);
    }

    static string RunProcess(ProcessStartInfo start, string? log = null, bool check = true)
    {
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        string error = stderr.GetAwaiter().GetResult();
        if (log != null)
            File.AppendAllText(log, stdout + error);
        if (check && process.ExitCode != 0)
            throw new InvalidOperationException($"{start.FileName} exited with {process.ExitCode}\n" + (log ?? (stdout + error)));
        return stdout;
    }

    static void CopyTree(string source, string target, Func<string, bool>? ignore = null, bool linkArchives = false)
    {
        Require(!Directory.Exists(target), "Target exists: " + target);
        Directory.CreateDirectory(target);
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            var name = GetFileName(path);
            if (ignore?.Invoke(name) == true)
                continue;
            string output = Combine(target, name);
            if (Directory.Exists(path))
                CopyTree(path, output, ignore, linkArchives);
            else if (linkArchives && name is "source.tar" or "toolchain.tar")
            {
                try { File.CreateHardLink(output, path); }
                catch (IOException) { File.Copy(path, output); }
            }
            else
                File.Copy(path, output);
        }
    }

    static string[] Strings(JsonNode? array) => array?.AsArray().Select(value => value!.GetValue<string>()).ToArray() ?? [];
}
