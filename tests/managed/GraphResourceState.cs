public sealed class GraphResourceState : GraphFixture
{
    [Fact]
    public void ResourcesRegenerateStateAndOwnedCacheOutputs()
    {
        Write("P0/P0.csproj", Read("P0/P0.csproj").Replace("</Project>", """<ItemGroup><EmbeddedResource Include="Resource.resx" /></ItemGroup><PropertyGroup><EnableDefaultEmbeddedResourceItems>false</EnableDefaultEmbeddedResourceItems></PropertyGroup><Target Name="ExplicitCache" AfterTargets="Build"><WriteLinesToFile File="$(OutputPath)custom.GenerateResource.cache" Lines="owned" Overwrite="true" /></Target></Project>"""));
        Write("P0/Code.cs", "public class P0 { public static int Value() => int.Parse(new System.Resources.ResourceManager(\"P0.Resource\", typeof(P0).Assembly).GetString(\"Value\")!); }");
        Write("P0/Resource.resx", """<root><resheader name="resmimetype"><value>text/microsoft-resx</value></resheader><resheader name="version"><value>2.0</value></resheader><data name="Value" xml:space="preserve"><value>1</value></data></root>""");
        var project = Contract["Projects"]!["P0/P0.csproj"]!;
        project["Inputs"]!.AsArray().Add("P0/Resource.resx");
        project["OutputFiles"] = new System.Text.Json.Nodes.JsonArray("P0/bin/Release/net11.0/custom.GenerateResource.cache");
        byte[] Check(int value)
        {
            Clean(true);
            Build("action");
            Execute(value);
            Assert.Equal("owned", Read("P0/bin/Release/net11.0/custom.GenerateResource.cache").Trim());
            Assert.True(File.Exists(PathOf("P0/obj/Release/net11.0/P0.csproj.GenerateResource.cache")));
            return Bytes("P0/bin/Release/net11.0/P0.dll");
        }
        var original = Check(1);
        Assert.Equal(original, Check(1));
        Write("P0/Resource.resx", Read("P0/Resource.resx").Replace("<value>1</value>", "<value>2</value>"));
        Assert.NotEqual(original, Check(2));
        Check(2);
    }
}
