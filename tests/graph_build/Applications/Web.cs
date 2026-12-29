internal sealed partial class Qualification
{
    private void Blazor()
    {
        string temp = Directory.CreateTempSubdirectory("graph-blazor-").FullName;
        try
        {
            string root = Combine(temp, "workspace");
            string app = Directory.CreateDirectory(Combine(root, "App")).FullName;
            string page = Combine(app, "Page.razor");
            File.WriteAllText(Combine(app, "App.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>
                """);
            File.WriteAllText(Combine(app, "_Imports.razor"), "@using Microsoft.AspNetCore.Components.Web\n@using static Microsoft.AspNetCore.Components.Web.RenderMode\n");
            File.WriteAllText(page, """
                @page "/"
                @rendermode InteractiveServer
                <h1>blazor-v1</h1>
                <button @onclick="() => count++">Count: @count</button>
                @code { int count; }
                """);
            File.Copy(Combine(Here, "BlazorProbe.cs.txt"), Combine(app, "Program.cs"));
            const string id = "microsoft.aspnetcore.app.internal.assets";
            const string name = id + ".11.0.0.nupkg";
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            string source = Directory.CreateDirectory(Combine(root, ".package-source")).FullName;
            string archive = Combine(source, name);
            File.WriteAllBytes(archive, client.GetByteArrayAsync($"https://api.nuget.org/v3-flatcontainer/{id}/11.0.0/{name}").GetAwaiter().GetResult());
            Require(Digest(archive) == "1a918b5f5ed0122736b51f2357453f7d4b6ccaa75e8a7a8711a2919466c3e237", "Unexpected static asset package");
            CopyTree(source, Combine(temp, "package"));
            string inputs = Combine(temp, "inputs.json");
            Write(inputs, new { Inputs = Array.Empty<string>(), Packages = new[] { new { Id = "Microsoft.AspNetCore.App.Internal.Assets", Version = "11.0.0", Runfile = "package" } }, PackageLock = "//:packages" });
            string Tool(string name) => Env("RULES_MSBUILD_" + name.ToUpperInvariant(), Combine(Rules, $"tools/{name}/bin/Release/net11.0/{name}.dll"));
            Run(Rules, [Tool("ProjectSync"), root, Combine(Sdk, "sdk/11.0.101"), "App/App.csproj", "--inputs", inputs,
                "--runfiles", temp, "--package-build"], executable: Dotnet);
            string Build(string marker)
            {
                foreach (string directory in new[] { "bin", "obj" })
                    if (Directory.Exists(Combine(app, directory))) Directory.Delete(Combine(app, directory), true);
                string report = Combine(temp, "report.json");
                Run(Rules, [Tool("GraphBuild"), "action", root, Combine(root, "graph.generated.json"), report], executable: Dotnet);
                Require((int)Read(report)["evaluatedProjects"]! == 1, "Expected one evaluated project");
                string dll = Combine(app, "bin/Release/net11.0/App.dll");
                string output = Run(Rules, [dll, marker], executable: Dotnet).Output;
                Require(output.Contains($"PASS: SSR {marker}; server circuit opened"), output);
                return Digest(dll);
            }
            string original = Build("blazor-v1");
            Require(Build("blazor-v1") == original, "Clean rebuild changed bytes");
            Replace(page, "blazor-v1", "blazor-v2");
            Require(Build("blazor-v2") != original, "Razor edit did not change bytes");
            Console.WriteLine("Passed SSR, StartCircuit, fresh rebuild and Razor edit");
        }
        finally { Directory.Delete(temp, true); }
    }

    // The SDK records absolute sandbox roots. Only materialize assets inside the retained tree.
    private static void StageAssets(string workspace, string site, string assets, string intermediates)
    {
        string output = Combine(workspace, "App/bin/Release/net11.0");
        var manifest = Read(Combine(output, "App.staticwebassets.runtime.json"));
        var roots = manifest["ContentRoots"]!.Deserialize<string[]>()!;
        string original = roots.Single(r => r.EndsWith("/App/wwwroot/", StringComparison.Ordinal))[..^"App/wwwroot/".Length];
        CopyTree(Combine(output, "wwwroot"), site);
        string Relative(string path)
        {
            Require(!IsPathRooted(path) && !path.Split('/', '\\').Contains(".."), path);
            return path;
        }

        void Visit(JsonNode node, string target)
        {
            if (node["Asset"] is JsonNode asset)
            {
                string root = roots[(int)asset["ContentRootIndex"]!];
                Require(root.StartsWith(original, StringComparison.Ordinal), root);
                string relative = Relative(root[original.Length..]);
                string tree = relative.StartsWith("App/obj/", StringComparison.Ordinal) ? intermediates : assets;
                string prefix = Resolved(tree) + DirectorySeparatorChar;
                string source = Resolved(Combine(tree, relative, Relative((string)asset["SubPath"]!)));
                Require(source.StartsWith(prefix, StringComparison.Ordinal), source);
                Directory.CreateDirectory(GetDirectoryName(target)!);
                if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
                File.Copy(source, target, true);
            }
            if (node["Children"] is JsonObject children)
                foreach (var (name, child) in children) Visit(child!, Combine(target, Relative(name)));
        }
        Visit(manifest["Root"]!, site);
    }
}
