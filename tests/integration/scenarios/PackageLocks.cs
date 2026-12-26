using System.IO.Compression;

internal sealed partial class Scenario
{
    private void GeneratedPackage()
    {
        if (OperatingSystem.IsWindows())
            Replace(ModuleFile, "global_json = ", $"platforms = [\"{Rid}\"], global_json = ");
        void Project(string folder, string project, string code, params string[] extraOutputs)
        {
            var files = new { Inputs = new[] { project, code }, OutputDirectories = new[] { "bin/Release/net11.0", "obj/Release/net11.0" }.Concat(extraOutputs) };
            Write(folder + "/contract.json", JsonSerializer.Serialize(new
            {
                Version = 1, Entry = project, SdkVersion = Json("global.json")["sdk"]!["version"]!.ToString(),
                Properties = new { Configuration = "Release" }, SharedInputs = Array.Empty<string>(),
                Projects = new Dictionary<string, object> { [project] = files }
            }));
        }
        const string producer = "producer/Producer.csproj";
        Write(producer, """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>
            <PackageId>Source.Package</PackageId><Version>1.0.0</Version><GeneratePackageOnBuild>true</GeneratePackageOnBuild>
            <PackageOutputPath>bin/packages/</PackageOutputPath></PropertyGroup></Project>
            """);
        Write("producer/Value.cs", "public static class SourceValue { public static int Get() => 7; }");
        Project("producer", "Producer.csproj", "Value.cs", "bin/packages");
        Write("producer/BUILD.bazel", """
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph","msbuild_graph_output","msbuild_generated_nuget_package")
            msbuild_graph(name="build",contract="contract.json",source_root="producer",srcs=["Producer.csproj","Value.cs"])
            msbuild_graph_output(name="pack",graph=":build",path="bin/packages/Source.Package.1.0.0.nupkg")
            msbuild_generated_nuget_package(name="package",package_id="Source.Package",version="1.0.0",archive=":pack",visibility=["//visibility:public"])
            """);
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
            <ItemGroup><PackageReference Include="Source.Package" Version="1.0.0" /></ItemGroup></Project>
            """);
        Write("App/Program.cs", """System.Console.WriteLine("SOURCE_PACKAGE="+SourceValue.Get());""");
        Project("App", "App.csproj", "Program.cs");
        Write("App/BUILD.bazel", """
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph","msbuild_graph_binary","msbuild_package_lock")
            msbuild_package_lock(name="lock",packages=["//producer:package"])
            msbuild_graph(name="build",contract="contract.json",source_root="App",srcs=["App.csproj","Program.cs"],package_lock=":lock",project_outputs={"App.csproj|net11.0":["bin/Release/net11.0","App.dll","Exe"]})
            msbuild_graph_binary(name="app",graph=":build",project="App.csproj")
            """);
        const string app = "//App:app";
        Contains(Bazel("run", app), "SOURCE_PACKAGE=7");
        Replace("producer/Value.cs", "=> 7", "=> 9");
        Contains(Bazel("run", app), "SOURCE_PACKAGE=9");
        Replace(producer, "Source.Package", "Wrong.Package");
        Contains(Fails("run", app), "Missing graph output");
        Replace(producer, "Wrong.Package", "Source.Package");
        Replace(producer, ">true</GeneratePackageOnBuild>", ">false</GeneratePackageOnBuild>");
        Contains(Fails("run", app), "Missing graph output");
        Replace(producer, ">false</GeneratePackageOnBuild>", ">true</GeneratePackageOnBuild>");
        Replace("producer/BUILD.bazel", "package_id=\"Source.Package\"", "package_id=\"Wrong.Package\"");
        Contains(Fails("build", "//producer:package"), "Package identity differs from lock");
        Write("producer/source.nupkg", "not an action output");
        Replace("producer/BUILD.bazel", "archive=\":pack\"", "archive=\"source.nupkg\"");
        Contains(Fails("run", app), "must be Bazel action outputs");
    }

    private void PackageLocks()
    {
        string archives = Path.Combine(Consumer, "packages"), host = Path.GetFullPath(Env("INTEGRATION_HOST"), runfiles);
        Directory.CreateDirectory(archives);
        foreach (var (version, value) in new[] { ("1.0.0", 11), ("2.0.0", 22) })
            foreach (string name in new[] { "Core", "Api" })
            {
                string dir = Scratch + "/" + name + version;
                Write($"{dir}/{name}.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><Version>{version}</Version></PropertyGroup>" +
                    (name == "Api" ? $"<ItemGroup><PackageReference Include=\"Core\" Version=\"{version}\" /></ItemGroup>" : "") + "</Project>");
                Write(dir + "/Code.cs", name == "Core" ? $"public static class Core {{ public static int Value => {value}; }}" :
                    "public static class Api { public static int Value => Core.Value; }");
                Run(host, "pack", $"{dir}/{name}.csproj", "-o", archives, "-p:RestoreSources=" + archives,
                    "-p:NuGetAudit=false", "-p:UseSharedCompilation=false");
            }
        Write("App/Program.cs", "#if DEBUG\nSystem.Console.WriteLine(Api.Value);\n#else\n#error Expected Debug\n#endif");
        string Declarations(string version, bool complete = true)
        {
            string text = "load(\"@rules_msbuild//msbuild:defs.bzl\",\"msbuild_nuget_package\",\"msbuild_package_lock\",\"msbuild_graph_binary\")\nload(\"@rules_msbuild//msbuild:sync.bzl\",\"msbuild_sync\")\n";
            foreach (string name in new[] { "Core", "Api" })
            {
                string archive = $"packages/{name}.{version}.nupkg";
                text += $"msbuild_nuget_package(name=\"{name}\",package_id=\"{name}\",version=\"{version}\",archive=\"{archive}\",archive_sha256=\"{Hash(archive)}\",content_hash=\"{Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(archive)))}\"," +
                    (name == "Api" && complete ? "deps=[\":Core\"]" : "") + ")\n";
            }
            return text + "msbuild_package_lock(name=\"packages\",packages=[\":Api\"])\nmsbuild_sync(name=\"sync\",projects=[\"App/App.csproj\"],configuration=\"Debug\",framework=\"net11.0\",package_lock=\":packages\")\n";
        }
        const string graph = "load(\":graph.generated.bzl\",\"app_graph\")\napp_graph(name=\"graph\")\nmsbuild_graph_binary(name=\"app\",graph=\":graph\",project=\"App/App.csproj\")\n";
        const string other = "msbuild_graph_binary(name=\"other\",graph=\":graph\",project=\"Other/Other.csproj\")\n";
        void App(int value, string target = "app") => Check(BazelStdout("run", "//:" + target).Split('\n', StringSplitOptions.TrimEntries).Contains(value.ToString()), target);
        foreach (var (version, value) in new[] { ("1.0.0", 11), ("2.0.0", 22) })
        {
            Write("App/App.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><PackageReference Include=\"Api\" Version=\"{version}\" /></ItemGroup></Project>");
            Write(BuildFile, Declarations(version));
            Bazel("run", "//:sync");
            Bazel("run", "//:sync", "--", "--check");
            Check(JsonNode.DeepEquals(Json(Contract)["Properties"], JsonNode.Parse("""{"Configuration":"Debug","TargetFramework":"net11.0"}""")), "Selected configuration");
            Check(Json(Contract)["Projects"]!["App/App.csproj"]!["Configurations"]!.AsArray().Count == 1, "Selected framework");
            Append(BuildFile, graph);
            App(value);
        }
        Write("Other/Other.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><PackageReference Include="Api" Version="1.0.0" /></ItemGroup></Project>""");
        Write("Other/Code.cs", "System.Console.WriteLine(Api.Value);");
        string old = string.Join('\n', Declarations("1.0.0").Split('\n').Where(l => l.StartsWith("msbuild_nuget_package(", StringComparison.Ordinal)))
            .Replace("name=\"Core\"", "name=\"Core_v1\"").Replace("name=\"Api\"", "name=\"Api_v1\"").Replace("deps=[\":Core\"]", "deps=[\":Core_v1\"]");
        string multiple = Declarations("2.0.0").Replace("packages=[\":Api\"]", "packages=[\":Api\",\":Api_v1\"],allow_multiple_versions=True")
            .Replace("projects=[\"App/App.csproj\"]", "projects=[\"App/App.csproj\",\"Other/Other.csproj\"]") + old + "\n";
        Write(BuildFile, multiple);
        Bazel("run", "//:sync");
        Append(BuildFile, graph + other);
        App(22); App(11, "other");
        foreach (var (name, version) in new[] { ("App", "2.0.0"), ("Other", "1.0.0") })
        {
            var libraries = Json($"{GraphWorkspace}/{name}/bin/Debug/net11.0/{name}.deps.json")["libraries"]!.AsObject();
            Check(libraries.ContainsKey("Api/" + version) && libraries.ContainsKey("Core/" + version), name + " closure");
        }
        Replace("Other/Other.csproj", "Version=\"1.0.0\"", "Version=\"2.0.0\"");
        Bazel("run", "//:sync"); App(22, "other");
        Write(BuildFile, Declarations("2.0.0"));
        Bazel("run", "//:sync"); Append(BuildFile, graph);
        string valid = Read(BuildFile);
        Write(BuildFile, valid.Replace(Hash("packages/Api.2.0.0.nupkg"), new string('0', 64)));
        Contains(Fails("build", "//:graph"), "Package archive differs from locked archive hash");
        Write(BuildFile, Declarations("2.0.0", complete: false) + graph);
        Contains(Fails("build", "//:graph"), "Graph package set changed");
        Contains(Fails("run", "//:sync"), "Unable to find package Core");
        Write("NuGet.Config", $"<configuration><packageSources><add key=\"ambient\" value=\"{archives}\"/></packageSources></configuration>");
        string missing = Fails("run", "//:sync");
        Check(missing.Contains("NU1101") || missing.Contains("NU1102"), missing);
        using (var package = ZipFile.Open("packages/Api.2.0.0.nupkg", ZipArchiveMode.Update))
            foreach (var (path, text) in new[] {
                ("buildTransitive/Api.props", "<Project><PropertyGroup><DefineConstants>$(DefineConstants);PACKAGE_BUILD</DefineConstants></PropertyGroup></Project>"),
                ("buildTransitive/Api.targets", """
                    <Project><ItemGroup><Content Include="$(MSBuildThisFileDirectory)message.txt" Link="message.txt" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>
                    <Target Name="GeneratePackageCode" BeforeTargets="CoreCompile">
                    <Error Condition="!Exists('$(MSBuildProjectDirectory)/../shared/value.txt')" Text="Missing declared package input value.txt"/>
                    <ReadLinesFromFile File="$(MSBuildProjectDirectory)/../shared/value.txt"><Output TaskParameter="Lines" PropertyName="GeneratedValue"/></ReadLinesFromFile>
                    <WriteLinesToFile File="$(IntermediateOutputPath)Package.g.cs" Lines="public static class Generated { public static int Value =&gt; $(GeneratedValue)%3B }" Overwrite="true"/>
                    <ItemGroup><Compile Include="$(IntermediateOutputPath)Package.g.cs" /></ItemGroup></Target></Project>
                    """), ("buildTransitive/message.txt", "package-content") })
            {
                using var writer = new StreamWriter(package.CreateEntry(path).Open()); writer.Write(text);
            }
        Write(BuildFile, Declarations("2.0.0").Replace("name=\"sync\",", "name=\"sync\",package_build=False,resolve_references=False,"));
        Contains(Fails("run", "//:sync"), "build/content assets");
        Write("shared/value.txt", "42");
        Write("App/Program.cs", "#if !PACKAGE_BUILD\n#error Missing restored package props\n#endif\nSystem.Console.WriteLine(Generated.Value); System.Console.WriteLine(System.IO.File.ReadAllText(\"message.txt\"));");
        Write(BuildFile, Declarations("2.0.0").Replace("name=\"sync\",", "name=\"sync\",package_build=True,package_inputs=[\"shared/value.txt\"],"));
        var before = FileHashes("App").ToArray();
        Bazel("run", "//:sync"); Bazel("run", "//:sync", "--", "--check");
        Check(before.SequenceEqual(FileHashes("App")), "Package sync changed authored inputs");
        Append(BuildFile, graph);
        string[] output = BazelStdout("run", "//:app").Split('\n', StringSplitOptions.TrimEntries);
        Check(output.Contains("42") && output.Contains("package-content"), "Generated package output");
        Write("shared/value.txt", "43"); App(43);
        Replace(BuildFile, "package_inputs=[\"shared/value.txt\"],", "");
        Bazel("run", "//:sync"); Contains(Fails("build", "//:graph"), "value.txt");
    }
}
