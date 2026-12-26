using System.Text.Json.Nodes;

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
            foreach (string project in new[] { "App", "Views" })
                foreach (string directory in new[] { "bin", "obj" })
                    if (Directory.Exists(PathOf(project, directory))) Directory.Delete(PathOf(project, directory), true);
            var result = Run(Dotnet, [GraphRunner, "action", Root, PathOf("graph.generated.json"), PathOf("report.json")]);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            Assert.Equal(2, JsonNode.Parse(Read("report.json"))!["evaluatedProjects"]!.GetValue<int>());
            result = Run(Dotnet, [PathOf("App/bin/Release/net11.0/App.dll")]);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            Assert.Equal("web graph", result.Stdout.Trim());
            return File.ReadAllBytes(PathOf("Views/bin/Release/net11.0/Views.dll"));
        }
        var original = Build();
        Assert.Equal(original, Build());
        Write("Views/Page.cshtml", "@{ var message = \"second\"; }<p>@message</p>");
        Assert.NotEqual(original, Build());
    }
}
