using System.Text.Json.Nodes;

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
