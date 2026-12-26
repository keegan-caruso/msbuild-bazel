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
using RulesMSBuild;

internal static class Program
{
    internal const string RestorePhase = "_BazelCppRestore";
    internal const string CppCliTarget = "CppCliHelper";
    internal const string CppTarget = "CppHelper";

    internal static readonly string[] TrackedFileItemKinds = new[]
    {
        "Compile",
        "EmbeddedResource",
        "Content",
        "None",
        "AdditionalFiles",
        "Analyzer",
        "EditorConfigFiles",
        "GlobalAnalyzerConfigFiles",
        "RazorGenerate",
        "ClCompile",
        "ClInclude"
    };

    private static Dictionary<string, string> Properties(XElement node, Dictionary<string, string> overrides)
    {
        var properties = node.Elements("Property").ToDictionary(p => (string)p.Attribute("Name"), p => p.Value, StringComparer.OrdinalIgnoreCase);
        properties.Remove("TaskFactoryToUse");
        properties.Remove("TaskFactoryAssemblyToUse");
        foreach (var pair in overrides)
        {
            properties[pair.Key] = pair.Value;
        }
        return properties;
    }

    private static string NormalizePath(string path) =>
        string.IsNullOrEmpty(path) ? string.Empty : Path.GetFullPath(path);

    private static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: DesktopGraphHost REQUEST OUTPUT");
            return 2;
        }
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
        // Standalone helper requests are Restore invocations (matching ProjectSync
        // and portable GraphBuild). Graph Build requests clear the marker so
        // native initial targets always execute during compilation.
        var nativeRestore = request.Name == "Helper";
        Environment.SetEnvironmentVariable(RestorePhase, nativeRestore ? "true" : null);
        var expected = request.Elements("Node").ToArray();
        var entries = expected.Where(n => (bool)n.Attribute("Entry")).ToArray();
        if (entries.Length != 1)
        {
            throw new InvalidDataException("Expected one desktop graph entry");
        }
        var root = entries[0];
        var extensions = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\.."));
        foreach (var key in new[] { "MSBuildExtensionsPath", "MSBuildExtensionsPath32", "MSBuildExtensionsPath64" })
        {
            Environment.SetEnvironmentVariable(key, extensions);
        }
        var sdk = NormalizePath((string)request.Attribute("Sdk"));
        var sdkPrefix = sdk.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MSBuildFrameworkToolsPath"] = Path.Combine(extensions, "Framework"),
            ["NetCoreRoot"] = sdkPrefix,
            ["NetCoreTargetingPackRoot"] = Path.Combine(sdk, "packs"),
            ["DOTNET_HOST_PATH"] = Path.Combine(sdk, "dotnet.exe"),
            ["BuildWithNetFrameworkHostedCompiler"] = "false",
            ["MSBuildEnableWorkloadResolver"] = "false"
        };
        var globals = Properties(root, overrides);
        using var collection = new ProjectCollection();
        var loggers = new List<ILogger> { new ConsoleLogger(LoggerVerbosity.Minimal) };
        var binlog = (string)request.Attribute("Binlog");
        if (!string.IsNullOrEmpty(binlog))
        {
            loggers.Add(new BinaryLogger
            {
                Parameters = binlog + ";ProjectImports=None"
            });
        }
        var parameters = new BuildParameters(collection)
        {
            MaxNodeCount = 1,
            EnableNodeReuse = false,
            Loggers = loggers
        };
        using var manager = new BuildManager();
        if (nativeRestore)
        {
            return RunHelperRestore(request, root, globals, manager, parameters, output);
        }
        var graph = new ProjectGraph((string)root.Attribute("Path"), globals, collection);
        var nodes = ValidateGraph(request, graph, expected, overrides, sdkPrefix);
        return ExecuteGraph(graph, nodes, manager, parameters, output);
    }

    private static int RunHelperRestore(XElement request, XElement root, Dictionary<string, string> globals,
        BuildManager manager, BuildParameters parameters, string output)
    {
        var target = (string)request.Attribute("Target") ?? CppCliTarget;
        if (target != CppCliTarget && target != CppTarget)
        {
            throw new InvalidDataException("Unknown desktop helper target");
        }
        var restore = manager.Build(parameters, new BuildRequestData((string)root.Attribute("Path"), globals, null,
            new[] { target }, null));
        if (restore.OverallResult != BuildResultCode.Success)
        {
            if (restore.Exception != null)
            {
                Console.Error.WriteLine(restore.Exception);
            }
            return 1;
        }
        new XElement("Restored").Save(output);
        return 0;
    }

    private static Dictionary<ProjectGraphNode, XElement> ValidateGraph(XElement request, ProjectGraph graph,
        XElement[] expected, Dictionary<string, string> overrides, string sdkPrefix)
    {
        var workspace = Path.GetFullPath((string)request.Attribute("Root"));
        if (graph.ProjectNodes.Count != expected.Length)
        {
            throw new InvalidDataException("Desktop graph size changed");
        }
        var shared = new HashSet<string>(request.Elements("File").Select(f => NormalizePath(f.Value)), StringComparer.OrdinalIgnoreCase);
        var nodes = new Dictionary<ProjectGraphNode, XElement>();
        var matched = new HashSet<XElement>();
        foreach (var node in graph.ProjectNodes)
        {
            var instance = node.ProjectInstance;
            AnalyzerConfigs.Bound(instance, workspace, sdkPrefix);
            var instancePath = NormalizePath(instance.FullPath);
            var values = instance.GlobalProperties;
            var matches = expected
                .Where(n => string.Equals(NormalizePath((string)n.Attribute("Path")), instancePath, StringComparison.OrdinalIgnoreCase))
                .Where(n =>
                {
                    var properties = Properties(n, overrides);
                    return properties.Count == values.Count && properties.All(p => values.TryGetValue(p.Key, out var v) && p.Value == v);
                }).Take(2).ToArray();
            if (matches.Length != 1 || !matched.Add(matches[0]))
            {
                throw new InvalidDataException("Expected one desktop graph configuration: " + instance.FullPath);
            }
            var match = matches[0];
            var expectedTarget = NormalizePath((string)match.Attribute("Target"));
            var actualTarget = NormalizePath(instance.GetPropertyValue("TargetPath"));
            if (!string.Equals(expectedTarget, actualTarget, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Desktop graph configuration changed: " + instance.FullPath);
            }
            var allowed = new HashSet<string>(match.Elements("File").Select(f => NormalizePath(f.Value)), StringComparer.OrdinalIgnoreCase);
            void Check(string rawPath)
            {
                var path = NormalizePath(rawPath);
                if (!path.StartsWith(sdkPrefix, StringComparison.OrdinalIgnoreCase) && !shared.Contains(path) && !allowed.Contains(path))
                {
                    throw new InvalidDataException("Undeclared desktop input: " + path);
                }
            }
            foreach (var path in instance.ImportPaths)
            {
                Check(path);
            }
            foreach (var kind in TrackedFileItemKinds)
            {
                foreach (var item in instance.GetItems(kind))
                {
                    var path = item.GetMetadataValue("FullPath");
                    if (File.Exists(path))
                    {
                        Check(path);
                    }
                }
            }
            var projectDir = Path.GetDirectoryName(instancePath);
            var signingKey = instance.GetPropertyValue("AssemblyOriginatorKeyFile");
            if (!string.IsNullOrEmpty(signingKey))
            {
                Check(Path.Combine(projectDir, signingKey));
            }
            var assets = instance.GetPropertyValue("ProjectAssetsFile");
            if (!string.IsNullOrEmpty(assets))
            {
                var assetsPath = Path.Combine(projectDir, assets);
                if (File.Exists(assetsPath))
                {
                    Check(assetsPath);
                }
            }
            nodes.Add(node, match);
        }
        foreach (var pair in nodes)
        {
            var references = pair.Key.ProjectReferences.Select(n => (int)nodes[n].Attribute("Id")).OrderBy(i => i);
            if (!references.SequenceEqual(pair.Value.Elements("Edge").Select(e => (int)e).OrderBy(i => i)))
            {
                throw new InvalidDataException("Desktop graph edges changed: " + pair.Key.ProjectInstance.FullPath);
            }
        }
        return nodes;
    }

    private static int ExecuteGraph(ProjectGraph graph, Dictionary<ProjectGraphNode, XElement> nodes,
        BuildManager manager, BuildParameters parameters, string output)
    {
        var flags = nodes.Values.Any(n => (bool)n.Attribute("References")) ?
            BuildRequestDataFlags.ProvideProjectStateAfterBuild : BuildRequestDataFlags.None;
        var result = manager.Build(parameters, new GraphBuildRequestData(graph, new[] { "Build" }, null, flags));
        if (result.OverallResult != BuildResultCode.Success)
        {
            if (result.Exception != null)
            {
                Console.Error.WriteLine(result.Exception);
            }
            foreach (var pair in result.ResultsByNode)
            {
                if (pair.Value.Exception != null)
                {
                    Console.Error.WriteLine(pair.Key.ProjectInstance.FullPath + ": " + pair.Value.Exception);
                }
            }
            return 1;
        }
        var response = new XElement("Results");
        foreach (var node in graph.ProjectNodes)
        {
            var definition = nodes[node];
            var build = result.ResultsByNode[node];
            var item = new XElement("Node", definition.Attribute("Id"));
            if ((bool)definition.Attribute("References"))
            {
                if (build.ProjectStateAfterBuild == null)
                {
                    throw new InvalidDataException("Missing post-build compiler state: " + node.ProjectInstance.FullPath);
                }
                foreach (var reference in build.ProjectStateAfterBuild.GetItems("ReferencePathWithRefAssemblies"))
                {
                    item.Add(new XElement("Reference", reference.EvaluatedInclude));
                }
            }
            response.Add(item);
        }
        response.Save(output);
        return 0;
    }
}
