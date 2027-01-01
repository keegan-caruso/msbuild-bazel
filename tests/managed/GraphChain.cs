using System.Text.Json.Nodes;

internal static class GraphChain
{
    internal static void WriteProjects(string root, int count)
    {
        void Write(string path, string contents)
        {
            string file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, contents);
        }

        Write("Directory.Build.props", "<Project><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup></Project>");
        for (int i = 0; i < count; i++)
        {
            string reference = i == 0 ? "" : $"""<ItemGroup><ProjectReference Include="../P{i - 1}/P{i - 1}.csproj" /></ItemGroup>""";
            string output = i == count - 1 ? "<OutputType>Exe</OutputType>" : "";
            Write($"P{i}/P{i}.csproj", $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>{output}</PropertyGroup>{reference}</Project>""");
            Write($"P{i}/Code.cs", i == count - 1 ? $"System.Console.WriteLine(P{count - 2}.Value());" : $"public class P{i} {{ public static int Value() => {(i == 0 ? "1" : $"P{i - 1}.Value()")}; }}");
        }
    }

    internal static JsonNode Create(string root, int count, string sdkVersion, Func<string[], string> command)
    {
        string PathOf(string path) => Path.Combine(root, path);
        WriteProjects(root, count);
        var projects = new JsonObject();
        command(["restore", PathOf($"P{count - 1}/P{count - 1}.csproj"), "--source", root, "-p:NuGetAudit=false"]);
        for (int i = 0; i < count; i++)
            projects[$"P{i}/P{i}.csproj"] = new JsonObject
            {
                ["Inputs"] = new JsonArray(Directory.EnumerateFiles(PathOf($"P{i}"), "*", SearchOption.AllDirectories).Select(p => (JsonNode?)JsonValue.Create(Path.GetRelativePath(root, p).Replace('\\', '/'))).ToArray()),
                ["OutputDirectories"] = new JsonArray($"P{i}/bin/Release/net11.0", $"P{i}/obj/Release/net11.0")
            };
        return new JsonObject
        {
            ["RestorePlan"] = "ProjectOnly", ["RestoreLockedMode"] = new JsonArray(), ["ExecutionEngine"] = "InProcess",
            ["Version"] = 1,
            ["Entry"] = $"P{count - 1}/P{count - 1}.csproj",
            ["SdkVersion"] = sdkVersion,
            ["Properties"] = new JsonObject { ["Configuration"] = "Release" },
            ["SharedInputs"] = new JsonArray("Directory.Build.props"),
            ["Projects"] = projects
        };
    }
}
