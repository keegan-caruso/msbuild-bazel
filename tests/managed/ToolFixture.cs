using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

public abstract class ToolFixture : IDisposable
{
    protected static string Repository => Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_ROOT")
        ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    protected string Root { get; private set; } = Directory.CreateTempSubdirectory("managed-test-").FullName;
    protected static string SDK => Environment.GetEnvironmentVariable("RULES_MSBUILD_DOTNET_ROOT")
        ?? throw new InvalidOperationException("Set RULES_MSBUILD_DOTNET_ROOT");
    protected static string Dotnet => Path.Combine(SDK, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    protected static string SdkVersion { get; } =
        JsonNode.Parse(File.ReadAllText(Path.Combine(Repository, "global.json")))!["sdk"]!["version"]!.GetValue<string>();
    protected static string SelectedSdk => Path.Combine(SDK, "sdk", SdkVersion);

    protected internal sealed class TemporaryFolder : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory().FullName;
        public string At(string name) => Path.Combine(Root, name);
        public void Dispose() => Directory.Delete(Root, true);
    }

    protected static string Runner => Tool("ProjectSync");
    protected static string GraphRunner => Tool("GraphBuild");
    protected static string ArtifactRunner => Tool("ArtifactTools");

    protected static string Tool(string name) =>
        Environment.GetEnvironmentVariable("RULES_MSBUILD_" + name.ToUpperInvariant())
        ?? Path.Combine(Repository, $"tools/{name}/bin/Release/net11.0/{name}.dll");

    private readonly string? parent;

    protected ToolFixture(bool nested = false)
    {
        if (!nested) return;
        parent = Root;
        Root = Directory.CreateDirectory(PathOf("workspace")).FullName;
    }

    protected void RenameRoot(string suffix)
    {
        string renamed = Root + suffix;
        Directory.Move(Root, renamed);
        Root = renamed;
    }

    protected string PathOf(params string[] parts) => Path.Combine(Root, Path.Combine(parts));

    protected void Write(string relative, string text)
    {
        var file = PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    protected string Read(string relative) => File.ReadAllText(PathOf(relative));

    protected static string Command(params string[] args)
    {
        var result = Run(Dotnet, args);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        return result.Stdout.Trim();
    }

    protected static (int Code, string Stdout, string Stderr) Run(
        string executable, IEnumerable<string> args, string? cwd = null, IDictionary<string, string?>? env = null)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = cwd ?? Environment.CurrentDirectory
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        info.Environment["DOTNET_ROOT"] = SDK;
        foreach (var key in new[] { "XML_OUTPUT_FILE", "TEST_UNDECLARED_OUTPUTS_DIR", "COVERAGE_OUTPUT_FILE" })
            info.Environment.Remove(key);
        if (env != null)
            foreach (var (key, value) in env)
                if (value is null)
                    info.Environment.Remove(key);
                else
                    info.Environment[key] = value;
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{info.FileName} exceeded two minutes");
        }
        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    public void Dispose() => Directory.Delete(parent ?? Root, recursive: true);
}

public abstract class SyncFixture : ToolFixture
{
    protected const string Project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""";

    protected SyncFixture()
    {
        Write("App.csproj", Project);
        Write("Program.cs", "System.Console.WriteLine(1);");
    }

    protected JsonNode Graph() => JsonNode.Parse(Read("graph.generated.json"))!;

    protected string Sync(object? mappings = null, string[]? flags = null, bool success = true,
        string entry = "App.csproj", IDictionary<string, string?>? env = null)
    {
        List<string> args = [Runner, Root, SelectedSdk, entry];
        if (mappings != null)
        {
            Write("mappings.json", mappings as string ?? JsonSerializer.Serialize(mappings));
            args.AddRange(["--mappings", "mappings.json"]);
        }
        if (flags != null)
            args.AddRange(flags);
        var result = Run(Dotnet, args, env: env);
        string output = result.Stdout + result.Stderr;
        Assert.True((result.Code == 0) == success, $"Exit {result.Code}: {output}");
        return output;
    }
}
