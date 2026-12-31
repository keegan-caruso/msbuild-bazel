using System.Text.Json.Nodes;

public sealed class CodeStyle : ToolFixture
{
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Library</OutputType>
            <TargetFramework>net11.0</TargetFramework>
            <ImplicitUsings>disable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
        </Project>
        """ + "\n";

    private static string Sample(string members, string prefix = "", string modifiers = "public sealed ") =>
        $"{prefix}namespace Probe;\n\n{modifiers}class Sample\n{{\n{members}}}\n";

    private static string Method(string body, string signature = "public int Read()") =>
        $"    {signature}\n    {{\n        {body.Replace("\n", "\n        ")}\n    }}\n";

    private static readonly string CleanSource = Sample(
        "    private readonly int value = 1;\n\n" + Method("return value + Environment.ProcessorCount;"), "using System;\n\n");
    private static readonly string WarningSource = Sample("", "#warning owned warning\n\n");
    private static readonly string MisorderedUsings = Sample(
        Method("return Environment.NewLine + typeof(StringBuilder).Name;", "public string Read()"), "using System.Text;\nusing System;\n\n");

    private const string BlockNamespace = """
        namespace Probe
        {
            public sealed class Sample
            {
                public string Read()
                {
                    return Environment.NewLine;
                }
            }
        }
        """ + "\n";

    private static readonly Dictionary<string, string> StyleCases = new()
    {
        ["IDE0011"] = Sample(Method("if (enabled)\n    return 1;\nreturn 0;", "public int Read(bool enabled)")),
        ["IDE0036"] = Sample("", modifiers: "sealed public "),
        ["IDE0051"] = Sample(Method("return 1;", "private int Unused()")),
        ["IDE0059"] = Sample(Method("int value = 1;\nvalue = 2;\nreturn value;")),
        ["IDE0040"] = Sample(Method("return 1;", "int Read()"), modifiers: ""),
        ["IDE0044"] = Sample("    private int value = 1;\n\n" + Method("return value;")),
        ["IDE0055"] = Sample("public int Read( ){return 1;}\n"),
        ["IDE0065"] = BlockNamespace.Replace("namespace Probe\n{", "namespace Probe\n{\n    using System;\n"),
        ["IDE0161"] = "using System;\n\n" + BlockNamespace,
    };

    private const string Owned = "tools/Probe";
    private const string Fixture = "tests/fixtures/Probe";

    public CodeStyle()
    {
        Directory.CreateDirectory(PathOf("tools"));
        foreach (var file in new[] { ".editorconfig", "global.json", "tools/Directory.Build.props" })
            File.Copy(Path.Combine(Repository, file), PathOf(file));
    }

    private (int Code, string Log) Execute(params string[] args)
    {
        var result = DotnetRun(args, Root, new Dictionary<string, string?>
        {
            ["DOTNET_CLI_HOME"] = PathOf(".dotnet-home"),
            ["NUGET_PACKAGES"] = PathOf(".nuget/packages"),
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        });
        return (result.Code, result.Output);
    }

    private string Prepare(string directory = Owned)
    {
        // Resolve relative to the build working directory so compiler and editorconfig paths agree on macOS.
        var project = Path.Combine(directory, "Probe.csproj");
        Write(project, Project);
        Write(PathOf(directory, "Sample.cs"), CleanSource);
        var restore = Execute("restore", project, "-p:NuGetAudit=false");
        Assert.True(restore.Code == 0, restore.Log);
        return project;
    }

    private (int Code, string Log) Build(string project, string source)
    {
        Write(Path.Combine(Path.GetDirectoryName(project)!, "Sample.cs"), source);
        return Execute("build", project, "--no-restore", "--no-incremental", "--nologo");
    }

    private void ExpectError(string project, string source, string diagnostic)
    {
        var build = Build(project, source);
        Assert.True(build.Code != 0, $"Expected {diagnostic} in {project}\n{build.Log}");
        Assert.Contains("error " + diagnostic, build.Log);
    }

    [Fact]
    public void CleanOwnedSourcesCompile()
    {
        var build = Build(Prepare(), CleanSource);
        Assert.True(build.Code == 0, build.Log);
    }

    [Fact]
    public void RedirectedIntermediatesIgnoreLocalBuildOutputs()
    {
        var project = Prepare();
        var seed = Build(project, CleanSource);
        Assert.True(seed.Code == 0, seed.Log);
        var generated = Directory.GetFiles(PathOf(Owned, "obj"), "*.cs", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(generated);
        foreach (var directory in new[] { "bin", "obj" })
        {
            var poison = PathOf(Owned, directory, "BootstrapPoison.cs");
            Write(poison, "#error conventional build output must not compile\n");
            generated.Add(poison);
        }
        var retained = generated.ToDictionary(file => file, File.ReadAllBytes);
        var output = PathOf("redirected-build", "bin");
        var build = Execute("build", project, "--nologo", "--disable-build-servers", "-p:UseSharedCompilation=false",
            "-p:NuGetAudit=false", "-p:BaseIntermediateOutputPath=" + PathOf("redirected-build", "obj") + Path.DirectorySeparatorChar,
            "-p:BaseOutputPath=" + output + Path.DirectorySeparatorChar);
        Assert.True(build.Code == 0, build.Log);
        Assert.NotEmpty(Directory.EnumerateFiles(output, "Probe.dll", SearchOption.AllDirectories));
        foreach (var (path, content) in retained)
            Assert.Equal(content, File.ReadAllBytes(path));
    }

    [Fact]
    public void SelectedStyleDiagnosticsFailAsErrors()
    {
        var project = Prepare();
        foreach (var (diagnostic, source) in StyleCases)
            ExpectError(project, source, diagnostic);
    }

    [Fact]
    public void CompilerWarningFailsInOwnedScopes() => ExpectError(Prepare(), WarningSource, "CS1030");

    [Fact]
    public void ToolBootstrapIgnoresConsumerTargets()
    {
        var project = Prepare();
        Write("Directory.Build.targets", "<Project><PropertyGroup><ConsumerImported>true</ConsumerImported></PropertyGroup></Project>");
        var query = Execute("msbuild", project, "-nologo", "-getProperty:ConsumerImported");
        Assert.True(query.Code == 0, query.Log);
        Assert.Equal("", query.Log.Trim());
    }

    [Fact]
    public void FixtureDoesNotInheritOwnedBuildPolicy()
    {
        var project = Prepare(Fixture);
        var query = Execute("msbuild", project, "-nologo", "-getProperty:EnforceCodeStyleInBuild", "-getProperty:TreatWarningsAsErrors");
        Assert.True(query.Code == 0, query.Log);
        var properties = JsonNode.Parse(query.Log)!["Properties"]!;
        foreach (var name in new[] { "EnforceCodeStyleInBuild", "TreatWarningsAsErrors" })
            Assert.NotEqual("true", properties[name]!.GetValue<string>().ToLowerInvariant());
        var build = Build(project, WarningSource);
        Assert.True(build.Code == 0, build.Log);
        Assert.Contains("warning CS1030", build.Log);
    }

    [Fact]
    public void SystemUsingOrderEnforcement()
    {
        var project = Prepare();
        var build = Build(project, MisorderedUsings);
        if (build.Code != 0)
            Assert.Contains("error IDE0055", build.Log);
        var verify = Execute("format", project, "--verify-no-changes", "--no-restore", "--diagnostics",
            "IDE0040", "IDE0044", "IDE0055", "IDE0065", "IDE0161", "--severity", "warn");
        Assert.NotEqual(0, verify.Code);
        Assert.Contains("error IMPORTS: Fix imports ordering.", verify.Log);
    }
}
