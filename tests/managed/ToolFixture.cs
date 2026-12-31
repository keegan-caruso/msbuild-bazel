using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RulesMSBuild;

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

    protected JsonNode ReadJson(string path) => JsonNode.Parse(Read(path))!;
    protected static string Serialize(object value) => JsonSerializer.Serialize(value);
    protected void Json(string path, object value) => Write(path, Serialize(value));
    protected byte[] Bytes(params string[] path) => File.ReadAllBytes(PathOf(path));
    protected static string Digest(string file) => FileDigests.Sha256Lower(file);
    protected string FileHash(string path) => Digest(PathOf(path));
    protected static string TextHash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    protected static object Document(string xml, string[] targets, string[]? inputs = null, string[]? tasks = null) =>
        new { sha256 = TextHash(xml), targets, inputs = inputs ?? [], tasks = tasks ?? [] };

    protected static JsonNode Documents(string path, string xml, string target) =>
        JsonSerializer.SerializeToNode(new Dictionary<string, object> { [path] = Document(xml, [target]) })!;

    protected static void WritePackage(Stream stream, params (string Name, string Content)[] entries)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var (name, content) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(content);
        }
    }

    protected static void WritePackage(string path, params (string Name, string Content)[] entries)
    {
        using var stream = File.Create(path);
        WritePackage(stream, entries);
    }

    protected static string Bindings(string entry, params (string Label, string Property)[] tools) =>
        Serialize(new
        {
            inputs = Array.Empty<object>(),
            packages = Array.Empty<object>(),
            bindings = tools.Select(tool => new { label = tool.Label, property = tool.Property, runfiles = new[] { "tool" }, entry, closure = true })
        });

    protected string MoveContract(TemporaryFolder scratch)
    {
        var path = scratch.At("graph.generated.json");
        File.Move(PathOf("graph.generated.json"), path);
        File.Delete(PathOf("graph.generated.bzl"));
        return path;
    }

    protected static void CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var child in Directory.EnumerateDirectories(source))
            CopyTree(child, Path.Combine(target, Path.GetFileName(child)));
    }

    protected void RemoveDirectories(params string[] directories)
    {
        foreach (string directory in directories)
            if (Directory.Exists(PathOf(directory))) Directory.Delete(PathOf(directory), true);
    }

    protected static void EqualJson(JsonNode? expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"Expected {expected}, got {actual}");

    protected static void EqualJson(string expected, JsonNode? actual) => EqualJson(JsonNode.Parse(expected), actual);

    protected readonly record struct ToolResult(int Code, string Stdout, string Stderr)
    {
        public string Output => Stdout + Stderr;

        public string Check(bool success = true)
        {
            if ((Code == 0) != success) Assert.Fail($"Exit {Code}: {Output}");
            return Output;
        }

        public void Reject(string error)
        {
            Check(false);
            Assert.Contains(error, Stderr);
        }
    }

    protected static ToolResult DotnetRun(IEnumerable<string> args, string? cwd = null, IDictionary<string, string?>? env = null) =>
        Run(Dotnet, args, cwd, env);

    protected static string Command(params string[] args)
    {
        var result = DotnetRun(args);
        result.Check();
        return result.Stdout.Trim();
    }

    protected ToolResult GraphAction(string contract = "graph.generated.json", string report = "report.json",
        IDictionary<string, string?>? env = null, string? cwd = null) =>
        DotnetRun([GraphRunner, "action", Root, PathOf(contract), PathOf(report)], cwd, env);

    protected static void BuildDotnetProject(string project, string[]? flags = null,
        IDictionary<string, string?>? env = null, string? cwd = null) =>
        DotnetRun(["build", project, "-c", "Release", "-p:UseSharedCompilation=false", .. flags ?? []], cwd, env).Check();

    protected static ToolResult Run(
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
        return new(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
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

    protected JsonNode Graph() => ReadJson("graph.generated.json");

    protected string Sync(object? mappings = null, string[]? flags = null, bool success = true,
        string entry = "App.csproj", IDictionary<string, string?>? env = null)
    {
        List<string> args = [Runner, Root, SelectedSdk, entry];
        if (mappings != null)
        {
            Write("mappings.json", mappings as string ?? Serialize(mappings));
            args.AddRange(["--mappings", "mappings.json"]);
        }
        if (flags != null)
            args.AddRange(flags);
        return DotnetRun(args, env: env).Check(success);
    }
}
