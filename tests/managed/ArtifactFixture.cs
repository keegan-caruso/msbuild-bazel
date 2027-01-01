using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;

public abstract class ArtifactFixture : ToolFixture
{
    protected string Invoke(string operation, object request, string? argument = null, bool success = true,
        Dictionary<string, string?>? env = null, string? heldChild = null)
    {
        Json("request.json", request);
        string[] args = [ArtifactRunner, operation, PathOf("request.json")];
        if (argument != null)
            args = [.. args, argument];

        var result = heldChild == null
            ? DotnetRun(args, env: env)
            : RunWithHeldChild(args, env ?? [], heldChild);
        return result.Check(success);
    }

    private ToolResult RunWithHeldChild(string[] args, Dictionary<string, string?> env, string directory)
    {
        var start = new ProcessStartInfo(Dotnet, args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        // This expected discovery failure must not overwrite the outer test's report.
        start.Environment["DOTNET_ROOT"] = SDK;
        foreach (var key in new[] { "XML_OUTPUT_FILE", "TEST_UNDECLARED_OUTPUTS_DIR", "COVERAGE_OUTPUT_FILE" })
            start.Environment.Remove(key);
        foreach (var (key, value) in env)
            start.Environment[key] = value;
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var capture = process.ReadAllTextAsync();
        var waitForRelease = false;
        try
        {
            // Wait only for process exit, independent of inherited stream handles.
            if (!process.WaitForExit(15000))
            {
                process.Kill();
                Assert.Fail("ArtifactTools exceeded the discovery lifecycle budget.");
            }
            var pid = int.Parse(File.ReadAllText(Path.Combine(directory, "pid")));
            bool ChildExited()
            {
                try
                {
                    using var child = Process.GetProcessById(pid);
                    return child.HasExited;
                }
                catch (ArgumentException)
                {
                    return true;
                }
            }
            // Tree termination can stop the Windows child before release.
            if (OperatingSystem.IsWindows())
                waitForRelease = !ChildExited();
            else
                Assert.True(SpinWait.SpinUntil(ChildExited, 2000), "Discovery left a process holding the output pipe.");
        }
        finally
        {
            File.WriteAllText(Path.Combine(directory, "release"), "");
            if (waitForRelease)
                Assert.True(SpinWait.SpinUntil(() => File.Exists(Path.Combine(directory, "done")), 5000),
                    "Fixture child did not acknowledge release.");
        }
        var (stdout, stderr) = capture.GetAwaiter().GetResult();
        return new(process.ExitCode, stdout, stderr);
    }

    protected string CompileReporter(string assembly, string source)
    {
        var app = Directory.CreateDirectory(PathOf(assembly)).FullName;
        var project = Path.Combine(app, assembly + ".csproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(app, "Program.cs"), source);
        BuildDotnetProject(project, ["--disable-build-servers", "-p:NuGetAudit=false", "-p:RestoreSources=" + Root]);
        return Path.Combine(app, "bin", "Release", "net11.0");
    }

    protected string Manifest(params (string Key, string Value)[] entries)
    {
        static string Escape(string path) => path.Replace("\\", "\\b").Replace("\n", "\\n");
        Write("runfiles.manifest", string.Concat(entries.Select(e => $" {e.Key} {Escape(e.Value)}\n")));
        return PathOf("runfiles.manifest");
    }

    protected object RuntimeHost => new { directory = "host", entryPoint = Path.GetFileName(Dotnet) };

    protected void ExpectBytes(string expected, string relative) =>
        Assert.Equal(Encoding.UTF8.GetBytes(expected), Bytes(relative));

    protected string Reject(string operation, object request, string? argument = null) =>
        Invoke(operation, request, argument, success: false);
}
