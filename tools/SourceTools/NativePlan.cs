using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RulesMSBuild.SourceTools;

internal sealed record NativeCommand(string Cwd, string Output, string[] Args, string? Source = null,
    [property: JsonPropertyName("virtual_root")] string? VirtualRoot = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NativeCommand))]
internal sealed partial class NativePlanJson : JsonSerializerContext;

// The only parsed text here is Ninja's evaluated tool output, never CMake source.
internal sealed class NativePlan(Func<string[], string, string>? execute = null)
{
    internal const string Root = "@VMR@";
    internal void Execute(string[] args, string cwd) => RunProcess(args, cwd, capture: false);

    private string RunProcess(string[] args, string cwd, bool capture)
    {
        if (execute != null)
        {
            return execute(args, cwd);
        }

        var start = new ProcessStartInfo(args[0]) { WorkingDirectory = cwd, RedirectStandardOutput = capture };
        foreach (var arg in args.Skip(1))
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start) ?? throw new IOException("Could not start " + args[0]);
        var output = capture ? process.StandardOutput.ReadToEnd() : "";
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            var details = output.Length == 0 ? "" : Environment.NewLine + output;
            throw new IOException($"{args[0]} exited with {process.ExitCode}{details}");
        }

        return output;
    }

    // POSIX shell word splitting, including escaped newlines and quoted spaces.
    // Commands are subsequently executed as argument lists, without shell evaluation.
    internal static string[] Words(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        char quote = '\0';
        var active = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\\' && quote != '\'')
            {
                if (++i == text.Length)
                {
                    throw new InvalidDataException("Trailing shell escape");
                }

                var next = text[i];
                if (next == '\n')
                {
                    continue;
                }

                if (quote == '"' && next is not ('"' or '\\' or '$' or '`'))
                {
                    word.Append('\\');
                }

                word.Append(next);
                active = true;
            }
            else if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
                else
                {
                    word.Append(ch);
                }
            }
            else if (ch is '\'' or '"')
            {
                quote = ch;
                active = true;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (active)
                {
                    words.Add(word.ToString());
                    word.Clear();
                    active = false;
                }
            }
            else
            {
                word.Append(ch);
                active = true;
            }
        }
        if (quote != '\0')
        {
            throw new InvalidDataException("Unclosed shell quote");
        }

        if (active)
        {
            words.Add(word.ToString());
        }

        return words.ToArray();
    }

    internal static string Value(string[] args, string flag)
    {
        var i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : throw new InvalidDataException("Missing " + flag);
    }

    internal string[] Ninja(string cwd, string tool, params string[] targets) =>
        RunProcess(["ninja", "-t", tool, .. targets], cwd, capture: true).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    internal string[] Dependencies(string[] command, string cwd)
    {
        var scan = new List<string>();
        for (var i = 0; i < command.Length; i++)
        {
            if (command[i] is "-MF" or "-MT" or "-o")
            {
                i++;
                continue;
            }
            if (command[i] is not ("-MD" or "-c"))
            {
                scan.Add(command[i]);
            }
        }
        var result = RunProcess([.. scan, "-MM", "-MT", "unit"], cwd, capture: true);
        if (!result.StartsWith("unit:", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Invalid Clang dependency listing: " + result);
        }

        return Words(result[5..].Replace("\\\n", " ", StringComparison.Ordinal)).Select(name => Canonical(Path.Combine(cwd, name))).ToArray();
    }

    internal static string Canonical(string path)
    {
        // Resolve every directory component: a VMR root may be reached through a symlink.
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full)!;
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget != null)
            {
                current = info.ResolveLinkTarget(true)!.FullName;
            }
        }
        return current;
    }

    internal static string Relative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            throw new InvalidDataException("Native input outside VMR: " + path);
        }

        return relative;
    }

    internal static void Stage(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        File.Copy(source, destination, true);
        if (!OperatingSystem.IsWindows())
        {
            var executable = (File.GetUnixFileMode(source) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
            File.SetUnixFileMode(destination, executable ? (UnixFileMode)0x1ed : (UnixFileMode)0x1a4);
        }
    }

    internal static void Write(string directory, NativeCommand command)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "command.json"), JsonSerializer.Serialize(command, NativePlanJson.Default.NativeCommand));
    }

    internal static NativeCommand Read(string directory) => JsonSerializer.Deserialize(
        File.ReadAllText(Path.Combine(directory, "command.json")), NativePlanJson.Default.NativeCommand)!;

    internal static void StageFiles(string directory, string root)
    {
        var files = Path.Combine(directory, "files");
        if (!Directory.Exists(files))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(files, "*", SearchOption.AllDirectories))
        {
            Stage(file, Path.Combine(root, Path.GetRelativePath(files, file)));
        }
    }

    internal static void StageIncludes(string[] configured, string[] args, string root)
    {
        for (var i = 0; i < configured.Length; i++)
        {
            string? path = null;
            var prefix = "";
            if (configured[i] is "-I" or "-isystem")
            {
                if (++i < configured.Length)
                {
                    path = configured[i];
                }
            }
            else if (configured[i].StartsWith("-I", StringComparison.Ordinal))
            {
                prefix = "-I";
                path = configured[i][2..];
            }
            else if (configured[i].StartsWith("-isystem", StringComparison.Ordinal))
            {
                prefix = "-isystem";
                path = configured[i][8..];
            }

            if (path == null || !path.StartsWith(Root + "/", StringComparison.Ordinal))
            {
                continue;
            }

            // Include search paths use the staged tree. PCH and Unity filenames
            // retain the original VFS view, without missing-directory warnings.
            args[i] = prefix + path.Replace(Root, root, StringComparison.Ordinal);
            // Create parents before normalizing '..': Clang traverses each original component.
            var current = root;
            Directory.CreateDirectory(current);
            foreach (var part in path[(Root.Length + 1)..].Split('/'))
            {
                current = Path.GetFullPath(Path.Combine(current, part));
                Relative(root, current);
                Directory.CreateDirectory(current);
            }
        }
    }

    internal static void Dispatch(bool coreclr, string[] values)
    {
        if (values.Length == 0 || values[0] is not ("project" or "compile" or "link"))
        {
            throw new ArgumentException("Unknown native plan mode");
        }

        var plan = new NativePlan();
        if (values[0] == "project")
        {
            if (coreclr && values.Length == 6)
            {
                new CoreClrPlan(plan).Project(values[1], values[2], values[3], values[4], values[5]);
            }
            else if (!coreclr && values.Length == 4)
            {
                new SystemNativePlan(plan).Project(values[1], values[2], values[3]);
            }
            else
            {
                throw new ArgumentException("Invalid native project arguments");
            }

            return;
        }
        if (values.Length < 4)
        {
            throw new ArgumentException("Invalid native action arguments");
        }

        var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes("/etc/rules-msbuild-toolchain.json")));
        if (digest != File.ReadAllText(values[1]).Trim())
        {
            throw new InvalidDataException("Unexpected Debian native toolchain");
        }

        var scratch = Directory.CreateTempSubdirectory("native-plan-").FullName;
        try
        {
            var directory = values[0] == "compile" ? Path.GetDirectoryName(values[2])! : values[2];
            var root = Path.Combine(Canonical(scratch), "source");
            if (coreclr)
            {
                new CoreClrPlan(plan).Run(values[0], directory, values[3], values[4..], root);
            }
            else
            {
                new SystemNativePlan(plan).Run(directory, values[3], values[4..], root);
            }
        }
        finally { Directory.Delete(scratch, true); }
    }
}
