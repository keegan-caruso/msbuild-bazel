internal sealed partial class Scenario
{
    public void InitTests()
    {
        Write("MODULE.bazel", InitModule(Read("MODULE.bazel")));
        Delete("BUILD.bazel", "graph.generated.bzl", Contract);
        Write("NuGet.Config", FeedXml);
        void Framework(string name, string code, string framework, string version, string adapter, string adapterVersion)
        {
            bool mtp = name == "Platform";
            string properties = mtp ? "<OutputType>Exe</OutputType><UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>" : "";
            string sdk = mtp ? "" : """
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.13.0"/>
                <PackageReference Include="Microsoft.TestPlatform.CLI" Version="18.13.0" PrivateAssets="all" ExcludeAssets="all"/>
                """;
            Write($"{name}/{name}.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework>{properties}</PropertyGroup>
                  <ItemGroup>
                    {sdk}
                    <PackageReference Include="{framework}" Version="{version}"/>
                    <PackageReference Include="{adapter}" Version="{adapterVersion}"/>
                  </ItemGroup>
                </Project>
                """);
            Write($"{name}/Checks.cs", code + "\n");
        }
        const string xunit = "using Xunit; public class Checks { [Fact] public void Passes() {} }";
        Framework("XChecks", xunit, "xunit", "2.9.3", "xunit.runner.visualstudio", "4.0.2");
        Framework("NChecks", "using NUnit.Framework; public class Checks { [Test] public void Passes() {} }", "NUnit", "5.0.0", "NUnit3TestAdapter", "6.4.0");
        Framework("MChecks", "using Microsoft.VisualStudio.TestTools.UnitTesting; [TestClass] public class Checks { [TestMethod] public void Passes() {} }",
            "MSTest.TestFramework", "4.5.3", "MSTest.TestAdapter", "4.5.3");
        Framework("Platform", xunit, "xunit.v3.mtp-v2", "4.0.4", "Microsoft.Testing.Extensions.TrxReport", "2.5.3");
        Bazel("run", "@rules_msbuild//:init", "--", "--workspace");
        Contains(Read(BuildFile), """Platform/Platform.csproj":{"test_protocol":"mtp"}""");
        Contains(Read(BuildFile), """XChecks/XChecks.csproj":{"test_protocol":"vstest","test_runner":{"@nuget//:microsoft.testplatform.cli__18.13.0":"contentFiles/any/net10.0/vstest.console.dll"}}""");
        Bazel("test", "//:xchecks", "//:nchecks", "//:mchecks", "--test_filter=Passes", "--test_output=errors");
        Bazel("test", "//:platform", "--test_output=errors");
    }

    public void Solutions()
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Solution parity requires Unix file modes");
        string sdk = SdkRoot(), dotnet = Path.Combine(sdk, "dotnet");
        Environment.SetEnvironmentVariable("DOTNET_CLI_HOME", Scratch + "/cli");
        Environment.SetEnvironmentVariable("DOTNET_ROOT", sdk);
        Environment.SetEnvironmentVariable("DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "1");
        Write("NuGet.Config", FeedXml);
        ReferenceJson(LibraryProject, "12.0.3");
        Write("Directory.Build.props", "<Project><PropertyGroup><Deterministic>true</Deterministic></PropertyGroup></Project>");
        foreach (string project in new[] { "Prerequisite", "Excluded" })
        {
            Write($"{project}/{project}.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
            Write($"{project}/Source.cs", project == "Excluded" ? "invalid excluded source" : "public class Prerequisite {}");
        }
        ReferenceJson("Prerequisite/Prerequisite.csproj", "13.0.3");
        string[] names = ["App", "Library", "Tests", "Prerequisite", "Excluded"];
        string Id(string name) => "{00000000-0000-0000-0000-" + (Array.IndexOf(names, name) + 1).ToString("D12") + "}";
        string Configuration(string name) => name == "Library" ? "Debug" : "Release";
        List<string> lines = ["Microsoft Visual Studio Solution File, Format Version 12.00"];
        foreach (var name in names)
        {
            lines.Add($"Project(\"{{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}}\") = \"{name}\", \"{name}/{name}.csproj\", \"{Id(name)}\"");
            if (name == "Tests")
                lines.AddRange(["ProjectSection(ProjectDependencies) = postProject", $"{Id("Prerequisite")} = {Id("Prerequisite")}", "EndProjectSection"]);
            lines.Add("EndProject");
        }
        lines.AddRange(["Global", "GlobalSection(SolutionConfigurationPlatforms) = preSolution", "Release|Any CPU = Release|Any CPU",
            "EndGlobalSection", "GlobalSection(ProjectConfigurationPlatforms) = postSolution"]);
        foreach (var name in names)
        {
            lines.Add($"{Id(name)}.Release|Any CPU.ActiveCfg = {Configuration(name)}|Any CPU");
            if (name != "Excluded") lines.Add($"{Id(name)}.Release|Any CPU.Build.0 = {Configuration(name)}|Any CPU");
        }
        File.WriteAllLines("Sample.sln", [..lines, "EndGlobalSection", "EndGlobal"]);
        Run(dotnet, "sln", "Sample.sln", "migrate");

        string phase = Env("SDK_CACHE_PHASE"), seed = Env("SDK_CACHE_SEED"), output = $"{Env("TEST_UNDECLARED_OUTPUTS_DIR")}/{phase}.json";
        bool consumer = phase == "consumer";
        var formats = new JsonObject();
        if (phase != "")
        {
            Check(phase is "producer" or "consumer", phase);
            string token = consumer ? Json(seed)["token"]!.ToString() : Guid.NewGuid().ToString("N");
            Check(Regex.IsMatch(token, "^[a-f0-9]{32}$"), token);
            Append("Directory.Build.props", $"\n<!-- solution recovery {token} -->\n");
            Save(output, new JsonObject { ["token"] = token, ["formats"] = formats });
        }
        string module = Read("MODULE.bazel");
        foreach (string ext in new[] { "sln", "slnx" })
        {
            string file = "Sample." + ext, settings = $"projects=[\"{file}\"]";
            Write("MODULE.bazel", module);
            UpdatePackages(settings);
            DeclarePackageSync(settings);
            PackageSync();
            var graph = Json(Contract);
            var projects = graph["Projects"]!.AsObject();
            Check(graph["DefinitionDigests"]![file] != null && !Read(Contract).Contains("/tmp/"), file);
            Check(projects.Count == 4 && !projects.ContainsKey("Excluded/Excluded.csproj"), file);
            Check((string?)projects[LibraryProject]!["Configurations"]![0]!["Properties"]!["Configuration"] == "Debug", file);
            DeclarePackageTest();
            if (phase != "")
            {
                Bazel(["test", "//:test", "--strategy=MSBuildGraph=linux-sandbox", ..CacheOptions(Env("SDK_CACHE_URL"), ext, consumer),
                    "--nocache_test_results", "--test_output=errors"]);
                if (consumer) new ExecutionTrace($"{Temp}/{ext}.execution.json").RemoteHits(("MSBuildGraph", 1));
                var report = Json("bazel-bin/graph.graph/report.json").AsObject();
                Check((int)report["evaluatedProjects"]! >= 4 && !report.ContainsKey("hits"), file);
                var files = InventoryFiles(GraphWorkspace);
                Check(files.Count > 0 && (!consumer || JsonNode.DeepEquals(files, Json(seed)["formats"]![ext])), file);
                formats[ext] = files;
                Save(output, formats.Root);
                continue;
            }

            Bazel(["test", "//:test", .. CacheFlags(), "--test_output=errors"]);
            BuildGraphWorkspace();
            Check(File.Exists(GraphWorkspace + "/Prerequisite/bin/Release/net11.0/Prerequisite.dll"), file);
            string raw = $"{Scratch}/raw-{ext}";
            foreach (string path in names.Concat(["Sample.sln", "Sample.slnx", "Directory.Build.props", "NuGet.Config", "global.json"]))
                Copy(path, Path.Combine(raw, path));
            In(raw, () => Run(dotnet, "msbuild", file, "-restore", "-graphBuild", "-m:4", "-p:Configuration=Release",
                "-p:UseSharedCompilation=false", $"-p:PathMap={Directory.GetCurrentDirectory()}=/_/workspace%2C{sdk}=/_/sdk"));
            foreach (var name in names.Take(4))
            {
                string path = $"{name}/bin/{Configuration(name)}/net11.0/{name}.dll";
                Check(Hash(Path.Combine(raw, path)) == Hash(Path.Combine(GraphWorkspace, path)), path);
            }
            Replace(LibraryProject, "12.0.3", "13.0.3");
            Contains(Fails("run", "//:sync"), "NU1004");
            Replace(LibraryProject, "13.0.3", "12.0.3");
            byte[] solution = File.ReadAllBytes(file);
            Append(file, "\n");
            Fails("run", "//:sync", "--", "--check");
            Contains(Fails("build", "//:graph"), "Graph definition changed");
            File.WriteAllBytes(file, solution);
        }
        if (phase != "") return;
        Write("Directory.Solution.targets", "<Project/>\n");
        Contains(Fails("run", "//:sync"), "Custom solution build hooks");
    }
}
