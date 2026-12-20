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

    private const string CleanSource = """
        using System;

        namespace Probe;

        public sealed class Sample
        {
            private readonly int value = 1;

            public int Read()
            {
                return value + Environment.ProcessorCount;
            }
        }
        """ + "\n";

    private const string WarningSource = """
        #warning owned warning

        namespace Probe;

        public sealed class Sample
        {
        }
        """ + "\n";

    private const string MisorderedUsings = """
        using System.Text;
        using System;

        namespace Probe;

        public sealed class Sample
        {
            public string Read()
            {
                return Environment.NewLine + typeof(StringBuilder).Name;
            }
        }
        """ + "\n";

    private static readonly Dictionary<string, string> StyleCases = new()
    {
        ["IDE0011"] = """
            namespace Probe;

            public sealed class Sample
            {
                public int Read(bool enabled)
                {
                    if (enabled)
                        return 1;
                    return 0;
                }
            }
            """ + "\n",
        ["IDE0036"] = """
            namespace Probe;

            sealed public class Sample
            {
            }
            """ + "\n",
        ["IDE0051"] = """
            namespace Probe;

            public sealed class Sample
            {
                private int Unused()
                {
                    return 1;
                }
            }
            """ + "\n",
        ["IDE0059"] = """
            namespace Probe;

            public sealed class Sample
            {
                public int Read()
                {
                    int value = 1;
                    value = 2;
                    return value;
                }
            }
            """ + "\n",
        ["IDE0040"] = """
            namespace Probe;

            class Sample
            {
                int Read()
                {
                    return 1;
                }
            }
            """ + "\n",
        ["IDE0044"] = """
            namespace Probe;

            public sealed class Sample
            {
                private int value = 1;

                public int Read()
                {
                    return value;
                }
            }
            """ + "\n",
        ["IDE0055"] = """
            namespace Probe;

            public sealed class Sample
            {
            public int Read( ){return 1;}
            }
            """ + "\n",
        ["IDE0065"] = """
            namespace Probe
            {
                using System;

                public sealed class Sample
                {
                    public string Read()
                    {
                        return Environment.NewLine;
                    }
                }
            }
            """ + "\n",
        ["IDE0161"] = """
            using System;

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
            """ + "\n",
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
        var result = Run(Dotnet, args, Root, new Dictionary<string, string?>
        {
            ["DOTNET_CLI_HOME"] = PathOf(".dotnet-home"),
            ["NUGET_PACKAGES"] = PathOf(".nuget/packages"),
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        });
        return (result.Code, result.Stdout + result.Stderr);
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
