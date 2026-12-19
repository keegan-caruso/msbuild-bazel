using System.Text.Json;
using Microsoft.Build.Evaluation;

namespace RulesMSBuild.ProjectSync;

internal static class WorkspaceInit
{
    internal static void Run(string root, string sdk, string[] args)
    {
        string[] outputs = ["graph.generated.json", "graph.generated.bzl", "BUILD.bazel"];
        foreach (var name in outputs.Append("BUILD"))
        {
            var target = Path.Combine(root, name);
            if (Path.Exists(target) || new FileInfo(target).LinkTarget is not null)
            {
                throw new InvalidDataException($"Refusing to replace {name}. For an initialized workspace run bazel run //:sync instead.");
            }
        }
        var entries = new List<string>();
        for (var index = 0; index < args.Length; index += 2)
        {
            if (args[index] != (index == 0 ? "--project" : "--test") || index + 1 == args.Length)
            {
                throw new ArgumentException("Usage: bazel run @rules_msbuild//:init -- [--project App/App.csproj] [--test Tests/Tests.csproj ...]");
            }
            entries.Add(WorkspaceView.Safe(args[index + 1]));
        }
        var global = File.Exists(Path.Combine(root, "global.json"));
        if (global)
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "global.json")),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (json.RootElement.TryGetProperty("sdk", out var settings) && settings.TryGetProperty("version", out var pin) &&
                pin.GetString() != Path.GetFileName(sdk))
            {
                throw new InvalidDataException($"global.json requests {pin.GetString()} but Bazel selected {Path.GetFileName(sdk)}. Match the SDK declaration in MODULE.bazel before initializing.");
            }
        }
        Console.WriteLine($"Using registered SDK {Path.GetFileName(sdk)}");
        using var collection = new ProjectCollection(new Dictionary<string, string> { ["Configuration"] = "Release" });
        var explicitSelection = entries.Count != 0;
        var candidates = explicitSelection ? entries.ToArray() : Discover(root).Order(StringComparer.Ordinal).ToArray();
        var applications = new List<string>();
        var tests = new List<string>();
        foreach (var path in candidates)
        {
            if (Path.GetExtension(path) is not (".csproj" or ".fsproj" or ".vbproj"))
            {
                throw new ArgumentException("Expected a workspace-relative .csproj, .fsproj or .vbproj path");
            }
            var project = collection.LoadProject(Path.Combine(root, path));
            var executable = project.GetPropertyValue("OutputType") is "Exe" or "WinExe";
            var name = Path.GetFileNameWithoutExtension(path);
            var test = explicitSelection ? path != entries[0] : name == "Tests" || name.EndsWith(".Tests", StringComparison.Ordinal);
            if (project.GetPropertyValue("IsTestProject").Equals("true", StringComparison.OrdinalIgnoreCase) || test && !executable)
            {
                throw new InvalidDataException($"Use explicit test adapter declarations for {path}. Init supports executable tests only.");
            }
            if (test)
            {
                tests.Add(path);
            }
            else if (executable)
            {
                applications.Add(path);
            }
        }
        if (!explicitSelection)
        {
            if (applications.Count == 1)
            {
                entries.Add(applications[0]);
                entries.AddRange(tests);
            }
            else if (candidates.Length == 1 && tests.Count == 0)
            {
                entries.Add(candidates[0]);
            }
            else
            {
                throw new InvalidDataException($"Found {applications.Count} apps among {candidates.Length} projects. Select an entry with --project App/App.csproj and optional --test Tests/Tests.csproj.");
            }
        }
        if (entries.Distinct(StringComparer.Ordinal).Count() != entries.Count)
        {
            throw new ArgumentException("Each project can be selected only once");
        }
        var build = """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_app")
            load(":graph.generated.bzl", "app_graph")

            """ + "\n";
        if (global)
        {
            build += "exports_files([\"global.json\"])\n\n";
        }
        build += "msbuild_app(\n    name = \"app\",\n    graph = app_graph,\n";
        if (applications.Count == 0)
        {
            build += "    library = True,\n";
        }
        build += $"    project = {JsonSerializer.Serialize(entries[0])},\n";
        if (tests.Count != 0)
        {
            build += $"    tests = {JsonSerializer.Serialize(tests)},\n";
        }
        build += ")\n";

        var stage = Directory.CreateTempSubdirectory("msbuild-init-");
        try
        {
            using var view = WorkspaceView.Create(root, null, null);
            GraphGenerator.Run(view.Root, sdk, entries.ToArray(), false, root, view: view, publicationRoot: stage.FullName);
            File.WriteAllText(Path.Combine(stage.FullName, "BUILD.bazel"), build);
            foreach (var name in outputs)
            {
                File.Copy(Path.Combine(stage.FullName, name), Path.Combine(root, name), overwrite: false);
            }
        }
        finally
        {
            stage.Delete(recursive: true);
        }
        Console.WriteLine($"Created {string.Join(", ", outputs)} for {entries[0]}.");
        Console.WriteLine(applications.Count == 0 ? "bazel build //:app" : "bazel run //:app");
        if (tests.Count != 0)
        {
            Console.WriteLine("bazel test //:tests");
        }
    }

    private static IEnumerable<string> Discover(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (item.Name.StartsWith('.') || item.Name.StartsWith("bazel-", StringComparison.Ordinal) || item.LinkTarget is not null)
                {
                    continue;
                }
                if (item is DirectoryInfo)
                {
                    if (item.Name is not ("bin" or "obj" or "node_modules"))
                    {
                        pending.Push(item.FullName);
                    }
                }
                else if (item.Extension is ".csproj" or ".fsproj" or ".vbproj")
                {
                    yield return WorkspaceView.Safe(Path.GetRelativePath(root, item.FullName).Replace('\\', '/'));
                }
            }
        }
    }
}
