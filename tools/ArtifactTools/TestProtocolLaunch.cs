using System.Diagnostics;
using System.Text.Json;
using RulesMSBuild;
using static RulesMSBuild.ArtifactTools.Program;

namespace RulesMSBuild.ArtifactTools;

internal static class TestProtocolLaunch
{
    private static void StageLayout(LayoutEntry[] layout, string runtimeDirectory, Runfiles runfiles)
    {
        var indexes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var entry in layout)
        {
            if (entry.Copies is { Length: > 0 } indexPath)
            {
                if (!indexes.TryGetValue(indexPath, out var names))
                {
                    names = JsonSerializer.Deserialize(File.ReadAllText(runfiles.Resolve(Safe(indexPath))), ArtifactJson.Default.HashSetString)
                        ?? throw new InvalidDataException("Missing runtime copy index");
                    indexes.Add(indexPath, names);
                }
                if (!names.Contains(Path.GetFileName(entry.Path)))
                {
                    continue;
                }
            }
            var source = runfiles.Resolve(Safe(entry.Source));
            if (entry.Directory)
            {
                var targetRoot = entry.Path is "" or "." ? runtimeDirectory : Path.Combine(runtimeDirectory, Safe(entry.Path));
                Directory.CreateDirectory(targetRoot);
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    CopyInput(file, Path.Combine(targetRoot, Safe(RelativePathComponents.LogicalRelative(source, file))));
                }
            }
            else
            {
                CopyInput(source, Path.Combine(runtimeDirectory, Safe(entry.Path)));
            }
        }
    }

    internal static void CopyInput(string source, string destination)
    {
        Copy(source, destination);
        // These are private copies, not the read-only Bazel inputs. Windows
        // preserves their attributes on copy and otherwise refuses cleanup.
        var attributes = File.GetAttributes(destination);
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
        }
    }

    internal static int Run(TestProtocolRequest request, string[] args, Runfiles? runfiles = null)
    {
        var protocol = request.TestOptions.Protocol;
        if (protocol == "executable" && runfiles != null)
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TESTBRIDGE_TEST_ONLY")) ||
                Environment.GetEnvironmentVariable("TEST_TOTAL_SHARDS") is not (null or "" or "0" or "1") ||
                Environment.GetEnvironmentVariable("TEST_SHARD_INDEX") is not (null or "" or "0"))
            {
                throw new InvalidDataException("Executable tests do not support filtering or sharding");
            }
        }
        else if (protocol != "application" || runfiles == null)
        {
            TestExecution.Validate(request.TestOptions);
        }
        runfiles ??= new Runfiles(Environment.GetEnvironmentVariable("RULES_MSBUILD_RUNFILES")
            ?? throw new InvalidDataException("Missing runfiles root"));
        var temporary = Path.Combine(Environment.GetEnvironmentVariable("TEST_TMPDIR") ?? Path.GetTempPath(), "msbuild-run-" + Guid.NewGuid().ToString("N"));
        var runtimeDirectory = request.TestOptions.WorkingDirectory is { } workingDirectory
            ? Path.Combine(temporary, Safe(workingDirectory)) : temporary;
        Directory.CreateDirectory(runtimeDirectory);
        try
        {
            if (request.RuntimeLayout is { Length: > 0 } layout)
            {
                StageLayout(layout, runtimeDirectory, runfiles);
            }
            else
            {
                var input = runfiles.Resolve(Safe(request.Entry));
                // Bazel test runfiles expand tree artifacts into file symlinks.
                // This directory is the selected declared graph output, not a host tree.
                foreach (var file in Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories))
                {
                    CopyInput(file, Path.Combine(runtimeDirectory, Safe(RelativePathComponents.LogicalRelative(input, file))));
                }
            }
            foreach (var file in request.Data)
            {
                CopyInput(runfiles.Resolve(Safe(file.Source)), Path.Combine(temporary, Safe(file.Path)));
            }

            var runtimeHost = request.RuntimeHost ?? throw new InvalidDataException("Missing declared runtime host");
            string hostRoot;
            string host;
            if (runtimeHost.EntryFile is { Length: > 0 } entryFile)
            {
                host = runfiles.Resolve(Safe(entryFile));
                hostRoot = Path.GetDirectoryName(host) ?? throw new InvalidDataException("Invalid declared runtime host: " + host);
            }
            else
            {
                hostRoot = runfiles.Resolve(Safe(runtimeHost.Directory));
                host = Path.Combine(hostRoot, Safe(runtimeHost.EntryPoint));
            }
            if (!File.Exists(host))
            {
                throw new InvalidDataException("Missing declared runtime host: " + host);
            }

            var mode = runtimeHost.LaunchMode;
            if (mode is not ("dotnet" or "corerun"))
            {
                throw new InvalidDataException("Unsupported runtime launch mode: " + mode);
            }
            if (mode == "corerun" && request.TestOptions.Protocol == "vstest")
            {
                throw new InvalidDataException("VSTest requires a dotnet runtime host");
            }

            var start = new ProcessStartInfo(host) { WorkingDirectory = runtimeDirectory };
            foreach (var (name, value) in runtimeHost.Environment ?? [])
            {
                start.Environment[name] = value;
            }
            start.Environment.Remove("CORE_ROOT");
            if (mode == "corerun")
            {
                start.Environment["CORE_ROOT"] = hostRoot;
            }
            start.Environment["DOTNET_ROOT"] = hostRoot;
            start.Environment["DOTNET_HOST_PATH"] = host;
            foreach (var architecture in new[] { "X64", "X86", "ARM", "ARM64" })
            {
                start.Environment["DOTNET_ROOT_" + architecture] = hostRoot;
            }

            start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            var assembly = Path.Combine(runtimeDirectory, Safe(request.Assembly) + ".dll");
            if (!File.Exists(assembly))
            {
                throw new InvalidDataException("Missing declared entry assembly: " + assembly);
            }
            start.ArgumentList.Add(assembly);
            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }

            if (protocol == "application")
            {
                return TestExecution.Execute(start).ExitCode;
            }
            if (protocol == "executable")
            {
                return RunExecutable(start, request.TestOptions, temporary);
            }
            return TestExecution.Run(start, request.TestOptions, runfiles, temporary);
        }
        finally { Directory.Delete(temporary, true); }
    }

    private static int RunExecutable(ProcessStartInfo start, TestOptions options, string temporary)
    {
        var directories = options.OutputDirectories ?? [];
        foreach (var path in directories)
        {
            var destination = Path.Combine(temporary, Safe(path));
            if (Path.Exists(destination))
            {
                throw new InvalidDataException("Test output directory collides with a runtime input: " + path);
            }
            Directory.CreateDirectory(destination);
        }
        try
        {
            var result = TestExecution.Execute(start).ExitCode;
            if (result == options.ExpectedExitCode)
            {
                return 0;
            }
            Console.Error.WriteLine($"Expected exit code {options.ExpectedExitCode}, received {result}");
            return result == 0 ? 1 : result;
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("TEST_UNDECLARED_OUTPUTS_DIR") is { Length: > 0 } output)
            {
                foreach (var path in directories)
                {
                    var source = Path.Combine(temporary, path);
                    var destination = Directory.CreateDirectory(Path.Combine(output, "files", path)).FullName;
                    foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    {
                        Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
                    }
                }
            }
        }
    }
}
