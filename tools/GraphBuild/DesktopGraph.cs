using System.Diagnostics;
using System.Xml.Linq;
using Microsoft.Build.Graph;

namespace RulesMSBuild.GraphBuild;

internal static class DesktopGraph
{
    internal static string Host(GraphContract contract)
    {
        if (contract.ToolProperties?.Keys.Any(key => key.Equals("DesktopGraphHost", StringComparison.OrdinalIgnoreCase)) != true)
        {
            throw new InvalidDataException("DesktopGraphHost requires a declared host binding");
        }
        if (contract.CppCliHelpers is not { Count: > 0 } || contract.TemporaryDirectories is { Length: > 0 } ||
            contract.Entries is { Length: > 1 } || !OperatingSystem.IsWindows())
        {
            throw new InvalidDataException("DesktopGraphHost requires a single-entry Windows C++/CLI graph without temporary outputs");
        }
        foreach (var name in new[] { "VSInstallDir", "VCTargetsPath", "WindowsSdkDir", "UniversalCRTSdkDir", "IjwHostSourcePath" })
        {
            if (!contract.ToolProperties.Keys.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("DesktopGraphHost requires a declared binding for " + name);
            }
        }
        return contract.Properties["DesktopGraphHost"];
    }

    internal static Dictionary<ProjectGraphNode, string[]>? Build(string host, GraphInputs inputs, string sdkVersion, string? binlog = null)
    {
        var files = inputs.Files;
        var nodes = inputs.Graph.ProjectNodes.ToArray();
        var ids = nodes.Select((node, id) => (node, id)).ToDictionary(pair => pair.node, pair => pair.id);
        var entry = inputs.Graph.EntryPointNodes.Single();
        var request = new XElement("Graph", new XAttribute("Sdk", files.Sdk), new XAttribute("Root", files.Root),
            binlog is null ? null : new XAttribute("Binlog", binlog),
            inputs.SharedFiles.Select(path => new XElement("File", path)), nodes.Select(node =>
            new XElement("Node", new XAttribute("Id", ids[node]), new XAttribute("Entry", node == entry),
                new XAttribute("Path", node.ProjectInstance.FullPath),
                new XAttribute("Target", node.ProjectInstance.GetPropertyValue("TargetPath")),
                new XAttribute("References", inputs.For(node).CompilerReferencesComplete),
                inputs.ProjectFiles(node).Select(path => new XElement("File", path)),
                node.ProjectInstance.GlobalProperties.Select(p => new XElement("Property", new XAttribute("Name", p.Key), p.Value)),
                node.ProjectReferences.Select(reference => new XElement("Edge", ids[reference])))));
        var platformVersion = ResolvePlatformVersion(entry.ProjectInstance.GlobalProperties, nodes);
        var response = Run(host, files, sdkVersion, request, entry.ProjectInstance.GlobalProperties, platformVersion);
        if (response is null)
        {
            return null;
        }
        var results = response.Elements("Node").ToDictionary(
            item => nodes[(int)item.Attribute("Id")!], item => item.Elements("Reference").Select(r => r.Value).ToArray());
        if (results.Count != nodes.Length)
        {
            throw new InvalidDataException("Incomplete DesktopGraphHost results");
        }
        return results;
    }

    // NuGet's dependency spec and cache depend on the restore host. Run both
    // helper invocations under the same engine so the byte checks stay strict.
    internal static void Restore(string host, ContractFiles files, string sdkVersion, string native, Dictionary<string, string> properties, string target)
    {
        var request = new XElement("Helper", new XAttribute("Sdk", files.Sdk), new XAttribute("Target", target),
            new XElement("Node", new XAttribute("Entry", true), new XAttribute("Path", files.Resolve(native)),
                properties.Select(p => new XElement("Property", new XAttribute("Name", p.Key), p.Value))));
        if (Run(host, files, sdkVersion, request, properties, ResolvePlatformVersion(properties, [])) is null)
        {
            throw new InvalidOperationException("DesktopGraphHost helper Restore failed: " + native);
        }
    }

    private static string? ResolvePlatformVersion(IDictionary<string, string> properties, ProjectGraphNode[] nodes)
    {
        if (properties.TryGetValue("WindowsTargetPlatformVersion", out var platform) && Version.TryParse(platform, out _))
        {
            return platform;
        }
        foreach (var node in nodes)
        {
            var evaluated = node.ProjectInstance.GetPropertyValue("WindowsTargetPlatformVersion");
            if (Version.TryParse(evaluated, out _))
            {
                return evaluated;
            }
        }
        return null;
    }

    private static XElement? Run(string host, ContractFiles files, string sdkVersion, XElement request, IDictionary<string, string> properties, string? platformVersion)
    {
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
            // Arcade uses OS to generate the Windows version resource header.
            env["OS"] = "Windows_NT";
            // Desktop NuGet uses the Windows known folder. Without an existing
            // profile tree its migration stamp can land beside the helper.
            IsolatedDotnet.ApplyProfile(env, directory.FullName);
            // A desktop override leaks into nested .NET task hosts and selects MSBuild.exe inside the SDK.
            env.Remove("MSBUILD_EXE_PATH");
            env.Remove("INCLUDE");
            env.Remove("LIBPATH");
            env["MSBuildEnableWorkloadResolver"] = "false";
            env["DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR"] = files.Sdk;
            env["DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR"] = Path.Combine(files.Sdk, "sdk", sdkVersion, "Sdks");
            env["DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER"] = sdkVersion;
            // Tracker resolves compiler and SDK executables by name. The action
            // inherits no Visual Studio environment from the build machine.
            var search = new List<string>();
            if (properties.TryGetValue("VSInstallDir", out var vs))
            {
                var version = GraphEntryProperties.ReadVcToolsVersion(vs);
                search.Add(Path.Combine(vs, "VC", "Tools", "MSVC", version, "bin", "Hostx64", "x64"));
            }
            if (properties.TryGetValue("WindowsSdkDir", out var kits) && platformVersion is not null)
            {
                search.Add(Path.Combine(kits, "bin", platformVersion, "x64"));
            }
            search.Add(files.Sdk);
            search.Add(Environment.SystemDirectory);
            env["PATH"] = string.Join(Path.PathSeparator, search);
            if (properties.TryGetValue("IjwHostSourcePath", out var ijw))
            {
                env["LIB"] = Path.GetDirectoryName(ijw);
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot launch DesktopGraphHost");
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                Console.Error.WriteLine("DesktopGraphHost failed: " + process.ExitCode);
                return null;
            }
            return XElement.Load(output);
        }
        finally
        {
            try
            {
                directory.Delete(recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine("Warning: could not remove DesktopGraphHost temp directory: " + error.Message);
            }
        }
    }
}
