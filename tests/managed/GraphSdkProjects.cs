using System.Security.Cryptography;
using System.Text.Json.Nodes;

public sealed class GraphSigning : SyncFixture
{
    [Fact]
    public void ExternalSigningKeysAreDeclaredAndInvalidateProducts()
    {
        Write("Library/Library.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><SignAssembly>true</SignAssembly><AssemblyOriginatorKeyFile>../keys/test.snk</AssemblyOriginatorKeyFile></PropertyGroup></Project>""");
        Write("Library/Code.cs", "public class Library {}");
        void Key()
        {
            using var rsa = new RSACryptoServiceProvider(2048);
            var bytes = rsa.ExportCspBlob(true);
            BitConverter.GetBytes(0x2400).CopyTo(bytes, 4);
            Directory.CreateDirectory(PathOf("keys"));
            File.WriteAllBytes(PathOf("keys/test.snk"), bytes);
        }
        byte[] Build()
        {
            RemoveDirectories("Library/bin", "Library/obj");
            GraphAction().Check();
            return Bytes("Library/bin/Release/net11.0/Library.dll");
        }
        Key();
        Sync(entry: "Library/Library.csproj");
        Assert.Contains("keys/test.snk", Read("graph.generated.json"));
        var before = Build();
        Assert.Equal(before, Build());
        Key();
        Sync(entry: "Library/Library.csproj", flags: ["--check"]);
        var after = Build();
        Assert.NotEqual(before, after);
        Assert.Equal(after, Build());
        File.Delete(PathOf("keys/test.snk"));
        Assert.Contains("Missing signing key input", Sync(entry: "Library/Library.csproj", success: false));
    }
}

public sealed class GraphWeb : SyncFixture
{
    [Fact]
    public void WebRazorAndAssemblyAttributesKeepSdkSemantics()
    {
        foreach (string name in new[] { "Views", "App" })
        {
            string sdk = name == "Views" ? "Microsoft.NET.Sdk.Razor" : "Microsoft.NET.Sdk.Web";
            string extra = name == "Views" ? "<AddRazorSupportForMvc>true</AddRazorSupportForMvc>" : "";
            string reference = name == "Views" ? """<FrameworkReference Include="Microsoft.AspNetCore.App" />""" : """<ProjectReference Include="../Views/Views.csproj" />""";
            Write($"{name}/{name}.csproj", $"""<Project Sdk="{sdk}"><PropertyGroup><TargetFramework>net11.0</TargetFramework>{extra}</PropertyGroup><ItemGroup>{reference}<AssemblyAttribute Include="System.Reflection.AssemblyMetadataAttribute"><_Parameter1>probe</_Parameter1><_Parameter2>retained</_Parameter2></AssemblyAttribute></ItemGroup></Project>""");
        }
        Write("App/Program.cs", "System.Console.WriteLine(\"web graph\");");
        Write("Views/Page.cshtml", "@{ var message = \"first\"; }<p>@message</p>");
        Write("Views/Marker.cs", "public class Marker {}");
        Sync(entry: "App/App.csproj");
        byte[] Build()
        {
            RemoveDirectories("App/bin", "App/obj", "Views/bin", "Views/obj");
            GraphAction().Check();
            Assert.Equal(2, ReadJson("report.json")["evaluatedProjects"]!.GetValue<int>());
            Assert.Equal("web graph", Command(PathOf("App/bin/Release/net11.0/App.dll")));
            return Bytes("Views/bin/Release/net11.0/Views.dll");
        }
        var original = Build();
        Assert.Equal(original, Build());
        Write("Views/Page.cshtml", "@{ var message = \"second\"; }<p>@message</p>");
        Assert.NotEqual(original, Build());
    }
}

public sealed class GraphConfigurations : GraphFixture
{
    public GraphConfigurations() : base(0) { }

    [Fact]
    public void MultitargetSelectionAndRestoreLayout()
    {
        Write("Library.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks></PropertyGroup></Project>""");
        Write("Code.cs", "public class Library { public static int Value() => 1; }");
        Command("restore", PathOf("Library.csproj"), "--source", Root, "-p:NuGetAudit=false");
        Contract = new JsonObject
        {
            ["RestorePlan"] = "ProjectOnly", ["RestoreLockedMode"] = new JsonArray(), ["ExecutionEngine"] = "InProcess",
            ["Version"] = 2,
            ["Entry"] = "Library.csproj",
            ["SdkVersion"] = SdkVersion,
            ["Properties"] = new JsonObject { ["Configuration"] = "Release" },
            ["SharedInputs"] = new JsonArray(),
            ["Projects"] = new JsonObject
            {
                ["Library.csproj"] = new JsonObject
                {
                    ["Inputs"] = new JsonArray(Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories).Select(p => (JsonNode?)JsonValue.Create(Path.GetRelativePath(Root, p).Replace('\\', '/'))).ToArray()),
                    ["OutputDirectories"] = new JsonArray(),
                    ["Configurations"] = new JsonArray(new[] { "", "net11.0", "net11.0-windows" }.Select(framework => (JsonNode)new JsonObject
                    {
                        ["Properties"] = new JsonObject { ["TargetFramework"] = framework },
                        ["Inputs"] = new JsonArray(),
                        ["OutputDirectories"] = framework == "" ? new JsonArray() : new JsonArray($"bin/Release/{framework}", $"obj/Release/{framework}")
                    }).ToArray())
                }
            }
        };
        Build();
        foreach (string framework in new[] { "net11.0", "net11.0-windows" }) Assert.True(File.Exists(PathOf($"bin/Release/{framework}/Library.dll")));
        RemoveDirectories("bin", "obj/Release");
        Build();
        var baseline = Contract.DeepClone();
        void Reject(Action<JsonNode> change, string message)
        {
            Contract = baseline.DeepClone();
            change(Contract);
            Assert.Contains(message, Build("inspect", success: false).GetValue<string>());
        }
        Reject(c => c["Projects"]!["Library.csproj"]!["Configurations"]!.AsArray().Add(new JsonObject { ["Properties"] = new JsonObject { ["Configuration"] = "Release" }, ["Inputs"] = new JsonArray(), ["OutputDirectories"] = new JsonArray() }), "matched 2");
        Reject(c => c["Projects"]!["Library.csproj"]!["Configurations"]!.AsArray().RemoveAt(2), "matched 0");
        Reject(c => c["Projects"]!["Library.csproj"]!["Configurations"]![2]!["OutputDirectories"] = new JsonArray("bin/Release/net11.0"), "Overlapping output");
        Reject(c => c["Version"] = 1, "require version 2");
        Contract = baseline;
        RemoveDirectories("bin", "obj");
        Write("Directory.Build.props", "<Project><PropertyGroup><MSBuildProjectExtensionsPath>$(MSBuildThisFileDirectory)restore/$(MSBuildProjectName)/</MSBuildProjectExtensionsPath><DefaultItemExcludes>$(DefaultItemExcludes);restore/**</DefaultItemExcludes></PropertyGroup></Project>");
        Contract["SharedInputs"] = new JsonArray("Directory.Build.props");
        Contract["Projects"]!["Library.csproj"]!["Inputs"] = new JsonArray("Library.csproj", "Code.cs");
        Build("action");
        Assert.True(File.Exists(PathOf("restore/Library/project.assets.json")));
        RemoveDirectories("bin", "obj");
        Build("action");
    }
}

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
        Contract = JsonNode.Parse("""{"Version":1,"Entry":"App.csproj","SdkVersion":"11.0.101","Properties":{"Configuration":"Release"},"RestorePlan":"PackageStore","RestoreLockedMode":[],"ExecutionEngine":"InProcess","SharedInputs":[],"Projects":{"App.csproj":{"Inputs":["App.csproj","Program.cs"],"OutputDirectories":["bin/Release/net11.0","obj/Release/net11.0"]}}}""")!;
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
