using System.Diagnostics;
using System.Xml.Linq;
using Microsoft.Build.Graph;

namespace RulesMSBuild.GraphBuild;

internal static class DesktopGraph
{
    internal static string? Host(GraphContract contract)
    {
        if (contract.ToolProperties?.Keys.Any(key => key.Equals("DesktopGraphHost", StringComparison.OrdinalIgnoreCase)) != true)
        {
            return null;
        }
        if (contract.CppCliHelpers is not { Count: > 0 } || contract.TemporaryDirectories is { Length: > 0 } ||
            contract.Entries is { Length: > 1 } || !OperatingSystem.IsWindows())
        {
            throw new InvalidDataException("DesktopGraphHost requires a single-entry Windows C++/CLI graph without temporary outputs");
        }
        return contract.Properties["DesktopGraphHost"];
    }

    internal static Dictionary<ProjectGraphNode, string[]> Build(string host, GraphInputs inputs, string sdkVersion)
    {
        var files = inputs.Files;
        var nodes = inputs.Graph.ProjectNodes.ToArray();
        var ids = nodes.Select((node, id) => (node, id)).ToDictionary(pair => pair.node, pair => pair.id);
        var entry = inputs.Graph.EntryPointNodes.Single();
        var request = new XElement("Graph", new XAttribute("Sdk", files.Sdk),
            inputs.SharedFiles.Select(path => new XElement("File", path)), nodes.Select(node =>
            new XElement("Node", new XAttribute("Id", ids[node]), new XAttribute("Entry", node == entry),
                new XAttribute("Path", node.ProjectInstance.FullPath),
                new XAttribute("Target", node.ProjectInstance.GetPropertyValue("TargetPath")),
                new XAttribute("References", inputs.For(node).CompilerReferencesComplete),
                inputs.ProjectFiles(node).Select(path => new XElement("File", path)),
                node.ProjectInstance.GlobalProperties.Select(p => new XElement("Property", new XAttribute("Name", p.Key), p.Value)),
                node.ProjectReferences.Select(reference => new XElement("Edge", ids[reference])))));
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var input = Path.Combine(directory.FullName, "graph.xml");
            var output = Path.Combine(directory.FullName, "results.xml");
            request.Save(input);
            var start = new ProcessStartInfo(host)
            {
                UseShellExecute = false,
                WorkingDirectory = files.Root,
                ArgumentList = { input, output }
            };
            var env = start.Environment;
            // A desktop override leaks into nested .NET task hosts and selects MSBuild.exe inside the SDK.
            env.Remove("MSBUILD_EXE_PATH");
            env["MSBuildEnableWorkloadResolver"] = "false";
            env["DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR"] = files.Sdk;
            env["DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR"] = Path.Combine(files.Sdk, "sdk", sdkVersion, "Sdks");
            env["DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER"] = sdkVersion;
            if (entry.ProjectInstance.GlobalProperties.TryGetValue("IjwHostSourcePath", out var ijw))
            {
                env["LIB"] = Path.GetDirectoryName(ijw);
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot launch DesktopGraphHost");
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException("DesktopGraphHost failed: " + process.ExitCode);
            }
            var results = XElement.Load(output).Elements("Node").ToDictionary(
                item => nodes[(int)item.Attribute("Id")!], item => item.Elements("Reference").Select(r => r.Value).ToArray());
            if (results.Count != nodes.Length)
            {
                throw new InvalidDataException("Incomplete DesktopGraphHost results");
            }
            return results;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
