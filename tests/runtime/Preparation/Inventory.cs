using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using static System.IO.Path;

internal static partial class Preparation
{
    const string Traversal = "src/libraries/sfx-src.proj";
    record Producer(string project, string framework, bool singleTarget);

    // Query upstream MSBuild for all framework and BinPlace choices. Keep the scratch
    // restore isolated from the source update and bound to the verified package feed.
    static (string[] Entries, JsonObject Overrides) Inventory(string source, string feed, string sdk,
        string destination, string mappings, string logs, string architecture)
    {
        string dotnet = Combine(sdk, "dotnet");
        var required = JsonNode.Parse(Run(dotnet, ["msbuild", Combine(source, "src/libraries/NetCoreAppLibrary.props"),
            "-nologo", "-getItem:NetCoreAppLibrary"]))!;
        var assemblies = required["Items"]!["NetCoreAppLibrary"]!.AsArray().Select(item => item!["Identity"] + ".dll")
            .Order(StringComparer.Ordinal).ToArray();
        Require(assemblies.Length == 172 && assemblies.Distinct().Count() == 172, "Pinned upstream framework membership changed");

        var temporary = Directory.CreateTempSubdirectory("runtime-product-inventory-");
        try
        {
            string scratch = temporary.FullName, root = Combine(scratch, "source");
            CopyTree(source, root, name => name is ".git" or ".nuget" or "artifacts" || name.StartsWith("bazel-"));
            var config = new XElement("configuration", new XElement("packageSources", new XElement("clear"),
                new XElement("add", new XAttribute("key", "closed"), new XAttribute("value", feed))));
            File.WriteAllText(Combine(root, "NuGet.config"), config.ToString(SaveOptions.DisableFormatting));
            var env = new Dictionary<string, string>
            {
                ["DOTNET_ROOT"] = sdk, ["DOTNET_CLI_HOME"] = Combine(scratch, "home"), ["HOME"] = Combine(scratch, "home"),
                ["NUGET_PACKAGES"] = Combine(scratch, "packages"), ["NUGET_HTTP_CACHE_PATH"] = Combine(scratch, "http"),
                ["MSBUILDDISABLENODEREUSE"] = "1", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1",
            };
            string[] properties = ["-p:Configuration=Release", "-p:TargetOS=linux", "-p:TargetArchitecture=" + architecture,
                "-p:UseLocalTargetingRuntimePack=false", "-p:RestoreUseStaticGraphEvaluation=false"];
            Run(dotnet, ["restore", Traversal, .. properties, "-p:NuGetAudit=false", "-p:RestoreLockedMode=true",
                "-p:RestoreFallbackFolders=", "-p:RestoreAdditionalProjectFallbackFolders="], root, env, Combine(logs, "product-restore.log"));

            JsonNode Query(string project, string target, string items, string? framework = null)
            {
                List<string> args = ["msbuild", project, "-nologo", "-verbosity:quiet", .. properties, "-t:" + target, "-getItem:" + items];
                if (framework != null)
                    args.AddRange(["-getProperty:TargetFileName,GenerateDocumentationFile,DebugType",
                        "-p:TargetFramework=" + framework, "-p:BuildAllProjects=true"]);
                return JsonNode.Parse(Run(dotnet, args, root, env))!;
            }
            var resolved = Query(Traversal, "ResolveP2PReferences", "ProjectReference");
            Write(Combine(logs, "product-selection.json"), resolved);
            return SelectProducers(root, assemblies, resolved, destination, mappings, (project, framework) =>
                Query(project, project.StartsWith("src/coreclr/") ? "GetTargetPath" : "GetBinPlaceTargetFramework", "BinPlaceDir", framework),
                architecture);
        }
        finally { temporary.Delete(true); }
    }

    static string Relative(string root, string path)
    {
        string result = GetRelativePath(root, path);
        Require(!IsPathRooted(result) && result != ".." && !result.StartsWith("../"), "Outside workspace: " + path);
        return result;
    }

    static (string[] Entries, JsonObject Overrides) SelectProducers(string root, string[] assemblies, JsonNode resolved,
        string destination, string mappings, Func<string, string, JsonNode> query, string architecture)
    {
        var references = resolved["Items"]!["ProjectReference"]!.AsArray();
        var rows = references.AsParallel().AsOrdered().WithDegreeOfParallelism(2).Select(reference =>
        {
            var path = reference!["FullPath"]!.ToString();
            var project = Relative(root, path);
            var framework = (string?)reference["NearestTargetFramework"];
            if (string.IsNullOrEmpty(framework))
                framework = (string?)reference["TargetFrameworks"] ?? "";
            Require(framework.Length > 0 && !framework.Contains(';'), "Upstream did not select one framework: " + project);
            Require(bool.TryParse((string?)reference["HasSingleTargetFramework"], out bool single), "Missing single-target classification: " + project);
            var result = query(project, framework);
            var props = result["Properties"]!;
            string name = props["TargetFileName"]!.ToString();
            List<string> extensions = [".dll"];
            if ((string?)props["DebugType"] is not ("none" or "embedded"))
                extensions.Add(".pdb");
            if (string.Equals((string?)props["GenerateDocumentationFile"], "true", StringComparison.OrdinalIgnoreCase))
                extensions.Add(".xml");
            var copies = new List<string>();
            foreach (var placement in result["Items"]!["BinPlaceDir"]!.AsArray())
            {
                string directory = GetFullPath(placement!["Identity"]!.ToString().Replace('\\', '/'), GetDirectoryName(path)!);
                string output = Relative(root, directory) + "/" + GetFileNameWithoutExtension(name);
                copies.AddRange(extensions.Select(extension => output + extension));
            }
            return (name, producer: new Producer(project, framework, single), copies);
        }).ToArray();
        Require(rows.Select(row => row.name).Order(StringComparer.Ordinal).SequenceEqual(assemblies),
            "Resolved product producers differ from upstream framework membership");

        var mapping = Read(mappings);
        var overrides = new JsonObject();
        foreach (var (_, producer, copies) in rows)
        {
            var binding = mapping["projects"]![producer.project] ??= new JsonObject();
            var configured = (binding["frameworkOverrides"] ??= new JsonObject())[producer.framework] ??= new JsonObject();
            var outputs = Strings(configured["outputFiles"] ?? binding["outputFiles"] ?? mapping["projectDefaults"]!["outputFiles"]);
            configured["outputFiles"] = JsonSerializer.SerializeToNode(outputs.Union(copies).Order(StringComparer.Ordinal));
            Require(!overrides.ContainsKey(producer.project), "Ambiguous source product project roots");
            var properties = new JsonObject { ["BuildAllProjects"] = "true" };
            if (!producer.singleTarget)
                properties["TargetFramework"] = producer.framework;
            overrides.Add(producer.project, properties);
        }
        mapping["entryProperties"] = overrides;
        Write(mappings, mapping);
        Write(destination, new
        {
            version = RuntimeVersion, platform = "linux-" + architecture, root = Traversal, assemblies,
            producers = rows.ToDictionary(row => row.name, row => row.producer),
        });
        return (overrides.Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray(), overrides);
    }
}
