using System.Text.Json;
using System.Text.Json.Nodes;

public sealed class GraphQualify : GraphFixture
{
    [Fact]
    public void MembershipAndPropertiesDependOnDeclaredInputs()
    {
        JsonObject Inspect() => new(Build("inspect").AsArray().Select(node =>
            KeyValuePair.Create(node!["project"]!.GetValue<string>(), node["properties"]?.DeepClone())));
        var before = Inspect();
        Assert.Equal(Contract["Projects"]!.AsObject().Select(p => p.Key).Order(), before.Select(p => p.Key).Order());
        Write("P0/Code.cs", "public class P0 { public static int Value() => 2; }");
        Assert.True(JsonNode.DeepEquals(before, Inspect()));
        Write("P0/Extra.cs", "public class Extra {}");
        Assert.Contains("Undeclared graph input", Build("inspect", success: false).ToString());
        File.Delete(PathOf("P0/Extra.cs"));
        Contract["SharedInputs"] = new JsonArray();
        Assert.Contains("Undeclared graph input", Build("inspect", success: false).ToString());
        Contract["SharedInputs"] = new JsonArray("Directory.Build.props");
        Contract["Projects"]!["P1/P1.csproj"]!["OutputDirectories"]!.AsArray().Add("P0/bin/Release/net11.0");
        Assert.Contains("Overlapping output", Build("inspect", success: false).ToString());
    }
}

public sealed class GraphDesignTime() : GraphFixture(nested: true)
{
    static string[] Strings(JsonNode project, string key) => project[key]!.AsArray().Select(v => v!.GetValue<string>()).ToArray();

    [Fact]
    public void EditorGetsFreshSourcesAndReferencesWithoutCompilation()
    {
        string parent = Directory.GetParent(Root)!.FullName;
        string ancestor = Path.Combine(parent, ".editorconfig");
        File.WriteAllText(ancestor, "[*.cs]\ndotnet_diagnostic.IDE0055.severity = error\n");
        Write("Directory.Build.props", "<Project><PropertyGroup><DefineConstants>$(DefineConstants);EDITOR_SYMBOL</DefineConstants></PropertyGroup></Project>");
        Write("P2/Code.cs", "this is incomplete editor source !!!");
        var report = Build(target: "DesignTimeBuild");
        Assert.True(report["designTimeBuild"]!.GetValue<bool>());
        Assert.Equal(1, report["version"]!.GetValue<int>());
        var projects = report["projects"]!.AsArray().Select(n => n!).ToArray();
        Assert.Equal(3, projects.Length);
        var outputs = projects.SelectMany(p => new[] { p["targetPath"]!.ToString(), p["targetRefPath"]!.ToString() }).ToHashSet();
        foreach (var project in projects)
        {
            Assert.Equal("true", project["properties"]!["DesignTimeBuild"]!.ToString());
            Assert.Contains("EDITOR_SYMBOL", project["defineConstants"]!.ToString().Split(';'));
            var args = Strings(project, "compilerArguments");
            Assert.NotEmpty(args);
            Assert.DoesNotContain(args, arg => arg.Contains(ancestor, StringComparison.Ordinal));
            var sources = Strings(project, "compile");
            Assert.Contains("Code.cs", sources);
            foreach (var source in sources)
                Assert.True(File.Exists(PathOf(Path.GetDirectoryName(project["project"]!.ToString())!, source)), source);
            var references = Strings(project, "references");
            Assert.Contains(references, r => r.Contains("System.Runtime.dll", StringComparison.Ordinal));
            foreach (string reference in references)
                Assert.True(outputs.Contains(reference) || File.Exists(reference.Replace("{workspace}", Root).Replace("{sdk}", SDK)), reference);
        }
        Assert.Equal(["P0/P0.csproj", "P1/P1.csproj"], Strings(projects[2], "projectReferences"));
        var reader = new Utf8JsonReader(JsonSerializer.SerializeToUtf8Bytes(report));
        while (reader.Read())
            if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String)
                foreach (string prefix in new[] { Root, SDK })
                    Assert.DoesNotContain(prefix.Replace('\\', '/'), reader.GetString()!.Replace('\\', '/'),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(Root, "*.dll", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(parent, "cache")));

        Write("P2/Added.cs", "class Added {}");
        Contract["Projects"]!["P2/P2.csproj"]!["Inputs"]!.AsArray().Add("P2/Added.cs");
        Write("Directory.Build.props", Read("Directory.Build.props").Replace("EDITOR_SYMBOL", "EDITED_SYMBOL"));
        var edited = Build(target: "DesignTimeBuild")["projects"]![2]!;
        Assert.Contains("Added.cs", Strings(edited, "compile"));
        Assert.Contains("EDITED_SYMBOL", edited["defineConstants"]!.ToString().Split(';'));
        Contract["Version"] = 6;
        Contract["EntryProperties"] = new JsonObject { ["P2/P2.csproj"] = new JsonObject { ["SkipCompilerExecution"] = "false" } };
        Assert.Contains("cannot be overridden", Build(target: "DesignTimeBuild", success: false).ToString());
    }
}
