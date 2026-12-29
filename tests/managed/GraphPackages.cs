using System.Text.Json.Nodes;

public sealed class GraphPackages : GraphFixture
{
    public GraphPackages() : base(0) { }

    [Fact]
    public void OfflinePackageGenerationUpgradeAndFreshParity()
    {
        using var package = new TemporaryFolder();
        Directory.CreateDirectory(package.At("empty"));
        File.WriteAllText(package.At("Fixture.Tools.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><PackageId>Fixture.Tools</PackageId></PropertyGroup><ItemGroup><None Include="Fixture.Tools.targets" Pack="true" PackagePath="buildTransitive/" /></ItemGroup></Project>""");
        File.WriteAllText(package.At("Fixture.Tools.targets"), """<Project><Target Name="GeneratePackageSource" BeforeTargets="CoreCompile"><WriteLinesToFile File="$(IntermediateOutputPath)Package.g.cs" Overwrite="true" Lines="public static class GeneratedApi { public static int Extra =&gt; 3%3B }" /><ItemGroup><Compile Include="$(IntermediateOutputPath)Package.g.cs" /></ItemGroup></Target></Project>""");
        foreach (var (version, value) in new[] { ("1.0.0", 7), ("2.0.0", 8) })
        {
            File.WriteAllText(package.At("Code.cs"), $"public static class PackageApi {{ public static int Value => {value}; }}");
            Command("pack", package.At("Fixture.Tools.csproj"), "-c", "Release", "-o", package.At("archives"), $"-p:Version={version}", "-p:RestoreSources=" + package.At("empty"), "-p:NuGetAudit=false", "-p:UseSharedCompilation=false");
        }
        Contract = JsonNode.Parse("""{"Version":1,"Entry":"App.csproj","SdkVersion":"11.0.101","Properties":{"Configuration":"Release"},"SharedInputs":[],"Projects":{"App.csproj":{"Inputs":["App.csproj","Program.cs"],"OutputDirectories":["bin/Release/net11.0","obj/Release/net11.0"]}}}""")!;
        Dictionary<string, string> Check(string version, int value)
        {
            foreach (string directory in Directory.EnumerateDirectories(Root)) Directory.Delete(directory, true);
            foreach (string file in Directory.EnumerateFiles(Root)) File.Delete(file);
            Directory.CreateDirectory(PathOf(".package-source"));
            File.Copy(package.At($"archives/Fixture.Tools.{version}.nupkg"), PathOf($".package-source/Fixture.Tools.{version}.nupkg"));
            Write("App.csproj", $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><PackageReference Include="Fixture.Tools" Version="{version}" /></ItemGroup></Project>""");
            Write("Program.cs", "System.Console.WriteLine(PackageApi.Value + GeneratedApi.Extra);");
            Build("action", projects: 1);
            Assert.Equal(value.ToString(), Command(PathOf("bin/Release/net11.0/App.dll")));
            Assert.True(File.Exists(PathOf("obj/Release/net11.0/Package.g.cs")));
            Assert.True(File.Exists(PathOf("bin/Release/net11.0/Fixture.Tools.dll")));
            return Snapshot();
        }
        EqualOutputs(Check("1.0.0", 10), Check("1.0.0", 10));
        var upgraded = Check("2.0.0", 11);
        EqualOutputs(upgraded, Check("2.0.0", 11));
        EqualOutputs(upgraded, Check("2.0.0", 11));
    }
}
