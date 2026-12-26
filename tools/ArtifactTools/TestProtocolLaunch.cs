using System.Diagnostics;

namespace RulesMSBuild.ArtifactTools;

internal static class TestProtocolLaunch
{
    internal static void CopyInput(string source, string destination)
    {
        Program.Copy(source, destination);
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
        if (protocol == "executable")
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TESTBRIDGE_TEST_ONLY")) ||
                Environment.GetEnvironmentVariable("TEST_TOTAL_SHARDS") is not (null or "" or "0" or "1") ||
                Environment.GetEnvironmentVariable("TEST_SHARD_INDEX") is not (null or "" or "0"))
            {
                throw new InvalidDataException("Executable tests do not support filtering or sharding");
            }
        }
        else if (protocol != "application")
        {
            TestExecution.Validate(request.TestOptions);
        }
        runfiles ??= new Runfiles(Environment.GetEnvironmentVariable("RULES_MSBUILD_RUNFILES")
            ?? throw new InvalidDataException("Missing runfiles root"));
        using var temporary = new Scratch(Environment.GetEnvironmentVariable("TEST_TMPDIR"), "msbuild-run-");
        var runtimeDirectory = request.TestOptions.WorkingDirectory is { } workingDirectory
            ? Staging.Under(temporary.Root, workingDirectory) : temporary.Root;
        Directory.CreateDirectory(runtimeDirectory);
        if (request.RuntimeLayout is { Length: > 0 } layout)
        {
            ArtifactLayouts.Stage(
                layout,
                runtimeDirectory,
                path => runfiles.Resolve(Staging.Safe(path)),
                copyDirectoryContents: true,
                copyFile: CopyInput);
        }
        else
        {
            var input = runfiles.Resolve(Staging.Safe(request.Entry));
            // Bazel test runfiles expand tree artifacts into file symlinks.
            // This directory is the selected declared graph output, not a host tree.
            foreach (var file in Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories))
            {
                CopyInput(file, Staging.Under(runtimeDirectory, RelativePathComponents.LogicalRelative(input, file)));
            }
        }
        foreach (var file in request.Data)
        {
            CopyInput(runfiles.Resolve(Staging.Safe(file.Source)), Staging.Under(temporary.Root, file.Path));
        }

        var runtimeHost = request.RuntimeHost ?? throw new InvalidDataException("Missing declared runtime host");
        string hostRoot;
        string host;
        if (runtimeHost.EntryFile is { Length: > 0 } entryFile)
        {
            host = runfiles.Resolve(Staging.Safe(entryFile));
            hostRoot = Path.GetDirectoryName(host) ?? throw new InvalidDataException("Invalid declared runtime host: " + host);
        }
        else
        {
            hostRoot = runfiles.Resolve(Staging.Safe(runtimeHost.Directory));
            host = Staging.Under(hostRoot, runtimeHost.EntryPoint);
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
        if (mode == "corerun" && protocol is not ("executable" or "application") && TestProtocol.For(request.TestOptions) is VsTestProtocol)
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
        var assembly = Path.Combine(runtimeDirectory, Staging.Safe(request.Assembly) + ".dll");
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
            return TestExecution.Execute(start, "Application").ExitCode;
        }
        if (protocol == "executable")
        {
            return RunExecutable(start, request.TestOptions, temporary.Root);
        }
        return TestExecution.Run(start, request.TestOptions, runfiles, temporary.Root);
    }

    internal static string[] PrepareOutputs(TestOptions options, string stagingRoot, string? output = null)
    {
        var directories = options.OutputDirectories ?? [];
        foreach (var path in directories)
        {
            var destination = Staging.Under(stagingRoot, path);
            if (Path.Exists(destination))
            {
                throw new InvalidDataException("Test output directory collides with a runtime input: " + path);
            }
            if (output is null)
            {
                Directory.CreateDirectory(destination);
            }
            else
            {
                var target = Directory.CreateDirectory(Path.Combine(output, "files", path));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Directory.CreateSymbolicLink(destination, target.FullName);
            }
        }
        return directories;
    }

    private static int RunExecutable(ProcessStartInfo start, TestOptions options, string temporary)
    {
        var directories = PrepareOutputs(options, temporary);
        try
        {
            var result = TestExecution.Execute(start, "Executable").ExitCode;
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
                        Program.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
                    }
                }
            }
        }
    }
}
