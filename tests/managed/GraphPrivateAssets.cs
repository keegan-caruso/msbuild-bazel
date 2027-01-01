using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml.Linq;

public sealed class GraphPrivateAssets : ToolFixture
{
    static XElement[] Dependencies(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        using var stream = zip.Entries.Single(e => e.FullName.EndsWith(".nuspec", StringComparison.Ordinal)).Open();
        return XDocument.Load(stream).Descendants().Where(x => x.Name.LocalName == "dependency")
            .OrderBy(x => x.Attribute("id")!.Value, StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public void PackMatchesSdkAndExposesOnlyPublicCompileAssets()
    {
        var feed = Directory.CreateDirectory(PathOf("feed")).FullName;
        foreach (var (name, value) in new[] { ("PublicDependency", 7), ("PrivateDependency", 99), ("SelectiveDependency", 23) })
        {
            string project = $"{name}/{name}.csproj";
            Write(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
            Write($"{name}/Code.cs", $"public static class {name} {{ public static int Value => {value}; }}");
            Command("pack", PathOf(project), "-c", "Release", "-o", feed, $"-p:RestoreSources={feed}", "-p:NuGetAudit=false", "-p:UseSharedCompilation=false");
        }
        Directory.CreateDirectory(PathOf("producer/.package-source"));
        foreach (var file in Directory.GetFiles(feed, "*.nupkg"))
            File.Copy(file, PathOf("producer/.package-source", Path.GetFileName(file)));
        Write("producer/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="PublicDependency" Version="1.0.0" />
                <PackageReference Include="PrivateDependency" Version="1.0.0" PrivateAssets="all" />
                <PackageReference Include="SelectiveDependency" Version="1.0.0" PrivateAssets="compile" />
              </ItemGroup>
            </Project>
            """);
        Write("producer/Code.cs", "public static class Library { public static int Value => PublicDependency.Value; public static string PrivateName => nameof(PrivateDependency); }");
        Write("producer.json", $$"""
            {"Version":1,"Entry":"Library.csproj","SdkVersion":"{{SdkVersion}}","Properties":{"Configuration":"Release"},"RestorePlan":"PackageStore","RestoreLockedMode":[],"ExecutionEngine":"InProcess","SharedInputs":[],
            "Projects":{"Library.csproj":{"Inputs":["Library.csproj","Code.cs"],
              "OutputDirectories":["bin/Release/net11.0","obj/Release/net11.0"],"OutputFiles":["bin/Release/Library.1.0.0.nupkg"]}
            }
            }
            """);
        string archive = PathOf("producer/bin/Release/Library.1.0.0.nupkg");
        void Pack() => Command(GraphRunner, "action", PathOf("producer"), PathOf("producer.json"), PathOf("report.json"), "Pack");
        Pack();
        var deps = Dependencies(archive);
        Assert.Equal(["PublicDependency", "SelectiveDependency"], deps.Select(d => d.Attribute("id")!.Value));
        Assert.All(deps, d => Assert.Equal("1.0.0", d.Attribute("version")!.Value));
        Assert.Equal(["Analyzers", "Build"], deps[0].Attribute("exclude")!.Value.Split(',').Order(StringComparer.Ordinal));
        Assert.Equal(["Analyzers", "Build", "BuildTransitive", "ContentFiles", "Native", "Runtime"], deps[1].Attribute("include")!.Value.Split(',').Order(StringComparer.Ordinal));
        Assert.Null(deps[1].Attribute("exclude"));
        Directory.Delete(PathOf("producer/bin"), true);
        Directory.Delete(PathOf("producer/obj/Release"), true);
        Pack();
        Assert.Equal(deps, Dependencies(archive), XNode.DeepEquals);
        foreach (string file in new[] { "Library.csproj", "Code.cs" }) Write($"raw/{file}", Read($"producer/{file}"));
        Command("pack", PathOf("raw/Library.csproj"), "-c", "Release", "-o", PathOf("raw/packages"),
            $"-p:RestoreSources={feed}", $"-p:RestorePackagesPath={PathOf("raw/nuget")}", "-p:NuGetAudit=false", "-p:UseSharedCompilation=false");
        Assert.Equal(deps, Dependencies(PathOf("raw/packages/Library.1.0.0.nupkg")), XNode.DeepEquals);

        // Eliminate all other feeds and producer sources before the independent restore.
        Directory.CreateDirectory(PathOf("consumer/feed"));
        File.Copy(archive, PathOf("consumer/feed", Path.GetFileName(archive)));
        foreach (string name in new[] { "PublicDependency", "SelectiveDependency" })
            File.Copy(PathOf($"feed/{name}.1.0.0.nupkg"), PathOf($"consumer/feed/{name}.1.0.0.nupkg"));
        foreach (string dir in Directory.GetDirectories(Root).Where(d => Path.GetFileName(d) != "consumer"))
            Directory.Delete(dir, true);
        Write("consumer/NuGet.Config", """<configuration><packageSources><clear/><add key="offline" value="feed"/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>""");
        Write("consumer/App.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><PackageReference Include="Library" Version="1.0.0" /></ItemGroup></Project>""");
        Write("consumer/Program.cs", """
            if (Library.PrivateName != "PrivateDependency") throw new System.Exception();
            if ((int)System.Reflection.Assembly.Load("SelectiveDependency").GetType("SelectiveDependency").GetProperty("Value").GetValue(null) != 23) throw new System.Exception();
            System.Console.WriteLine(Library.Value + PublicDependency.Value);
            """);
        string app = PathOf("consumer/App.csproj");
        Command("restore", app, "--configfile", PathOf("consumer/NuGet.Config"), "--packages", PathOf("consumer/nuget"), "-p:NuGetAudit=false");
        var assets = ReadJson("consumer/obj/project.assets.json");
        Assert.Equal(["Library/1.0.0", "PublicDependency/1.0.0", "SelectiveDependency/1.0.0"], assets["libraries"]!.AsObject().Select(p => p.Key).Order());
        var target = Assert.Single(assets["targets"]!.AsObject()).Value!;
        Assert.NotNull(target["PublicDependency/1.0.0"]!["compile"]!["lib/net11.0/PublicDependency.dll"]);
        var selective = target["SelectiveDependency/1.0.0"]!;
        Assert.Null(selective["compile"]?["lib/net11.0/SelectiveDependency.dll"]);
        Assert.NotNull(selective["runtime"]!["lib/net11.0/SelectiveDependency.dll"]);
        string[] build = ["build", app, "-c", "Release", "--no-restore", "-p:UseSharedCompilation=false"];
        Command(build);
        Assert.True(File.Exists(PathOf("consumer/bin/Release/net11.0/SelectiveDependency.dll")));
        Assert.Equal("14", Command(PathOf("consumer/bin/Release/net11.0/App.dll")));
        Assert.False(File.Exists(PathOf("consumer/bin/Release/net11.0/PrivateDependency.dll")));
        foreach (string name in new[] { "PrivateDependency", "SelectiveDependency" })
        {
            Write("consumer/Program.cs", $"System.Console.WriteLine({name}.Value);");
            var failure = DotnetRun(build);
            Assert.NotEqual(0, failure.Code);
            Assert.Contains("CS0103", failure.Stdout);
            Assert.Contains(name, failure.Stdout);
        }
    }
}
