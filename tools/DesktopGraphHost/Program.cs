// Compile beside the declared x64 desktop MSBuild with its Roslyn compiler.
// This process owns one fresh graph. Restore and publication stay in GraphBuild.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Graph;
using Microsoft.Build.Logging;

internal static class Program
{
    private static Dictionary<string, string> Properties(XElement node) =>
        node.Elements("Property").ToDictionary(p => (string)p.Attribute("Name"), p => p.Value, StringComparer.OrdinalIgnoreCase);

    private static int Main(string[] args)
    {
        try
        {
            return Build(XElement.Load(args[0]), args[1]);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static int Build(XElement request, string output)
    {
        var expected = request.Elements("Node").ToArray();
        var root = expected.Single(n => (bool)n.Attribute("Entry"));
        var globals = Properties(root);
        var extensions = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\.."));
        foreach (var key in new[] { "MSBuildExtensionsPath", "MSBuildExtensionsPath32", "MSBuildExtensionsPath64" })
        {
            Environment.SetEnvironmentVariable(key, extensions);
        }
        var sdk = (string)request.Attribute("Sdk");
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MSBuildFrameworkToolsPath"] = Path.Combine(extensions, "Framework"),
            ["NetCoreRoot"] = sdk + @"\",
            ["NetCoreTargetingPackRoot"] = Path.Combine(sdk, "packs"),
            ["DOTNET_HOST_PATH"] = Path.Combine(sdk, "dotnet.exe"),
            ["BuildWithNetFrameworkHostedCompiler"] = "false",
            ["MSBuildEnableWorkloadResolver"] = "false"
        };
        globals.Remove("TaskFactoryToUse");
        globals.Remove("TaskFactoryAssemblyToUse");
        foreach (var pair in overrides) globals[pair.Key] = pair.Value;
        using var collection = new ProjectCollection();
        var parameters = new BuildParameters(collection)
        {
            MaxNodeCount = 1,
            EnableNodeReuse = false,
            Loggers = new ILogger[] { new ConsoleLogger(LoggerVerbosity.Minimal) }
        };
        using var manager = new BuildManager();
        if (request.Name == "Helper")
        {
            var restore = manager.Build(parameters, new BuildRequestData((string)root.Attribute("Path"), globals, null,
                new[] { "CppCliHelper" }, null));
            if (restore.OverallResult != BuildResultCode.Success)
            {
                Console.Error.WriteLine(restore.Exception);
                return 1;
            }
            new XElement("Restored").Save(output);
            return 0;
        }
        var graph = new ProjectGraph((string)root.Attribute("Path"), globals, collection);
        if (graph.ProjectNodes.Count != expected.Length) throw new InvalidDataException("Desktop graph size changed");
        var shared = new HashSet<string>(request.Elements("File").Select(f => f.Value), StringComparer.OrdinalIgnoreCase);
        var nodes = new Dictionary<ProjectGraphNode, XElement>();
        foreach (var node in graph.ProjectNodes)
        {
            var instance = node.ProjectInstance;
            var values = instance.GlobalProperties;
            var match = expected.Where(n => (string)n.Attribute("Path") == instance.FullPath).SingleOrDefault(n =>
            {
                var properties = Properties(n);
                properties.Remove("TaskFactoryToUse");
                properties.Remove("TaskFactoryAssemblyToUse");
                foreach (var pair in overrides) properties[pair.Key] = pair.Value;
                return properties.Count == values.Count && properties.All(p => values.TryGetValue(p.Key, out var v) && p.Value == v);
            });
            if (match == null || nodes.ContainsValue(match) || (string)match.Attribute("Target") != instance.GetPropertyValue("TargetPath"))
                throw new InvalidDataException("Desktop graph configuration changed: " + instance.FullPath);
            var allowed = new HashSet<string>(match.Elements("File").Select(f => f.Value), StringComparer.OrdinalIgnoreCase);
            void Check(string path)
            {
                if (!path.StartsWith(sdk + @"\", StringComparison.OrdinalIgnoreCase) && !shared.Contains(path) && !allowed.Contains(path))
                    throw new InvalidDataException("Undeclared desktop input: " + path);
            }
            foreach (var path in instance.ImportPaths) Check(path);
            foreach (var kind in new[] { "Compile", "ClCompile", "ClInclude", "EmbeddedResource", "Content", "None", "AdditionalFiles",
                "Analyzer", "EditorConfigFiles", "GlobalAnalyzerConfigFiles", "RazorGenerate" })
            {
                foreach (var item in instance.GetItems(kind))
                {
                    var path = item.GetMetadataValue("FullPath");
                    if (File.Exists(path)) Check(path);
                }
            }
            nodes.Add(node, match);
        }
        foreach (var pair in nodes)
        {
            var references = pair.Key.ProjectReferences.Select(n => (int)nodes[n].Attribute("Id")).OrderBy(i => i);
            if (!references.SequenceEqual(pair.Value.Elements("Edge").Select(e => (int)e).OrderBy(i => i)))
                throw new InvalidDataException("Desktop graph edges changed: " + pair.Key.ProjectInstance.FullPath);
        }
        var flags = expected.Any(n => (bool)n.Attribute("References")) ?
            BuildRequestDataFlags.ProvideProjectStateAfterBuild : BuildRequestDataFlags.None;
        var result = manager.Build(parameters, new GraphBuildRequestData(graph, new[] { "Build" }, null, flags));
        if (result.OverallResult != BuildResultCode.Success)
        {
            Console.Error.WriteLine(result.Exception);
            return 1;
        }
        var response = new XElement("Results");
        foreach (var node in graph.ProjectNodes)
        {
            var definition = nodes[node];
            var build = result.ResultsByNode[node];
            var item = new XElement("Node", definition.Attribute("Id"));
            if ((bool)definition.Attribute("References"))
                foreach (var reference in build.ProjectStateAfterBuild.GetItems("ReferencePathWithRefAssemblies"))
                    item.Add(new XElement("Reference", reference.EvaluatedInclude));
            response.Add(item);
        }
        response.Save(output);
        return 0;
    }
}
