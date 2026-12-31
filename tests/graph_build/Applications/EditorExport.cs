using System.Xml.Linq;

internal sealed partial class Qualification
{
    private static void EditorCommand(Options options, bool zed)
    {
        string Required(string key) => options.Value(key) ?? throw new ArgumentException("Missing --" + key);
        string sdk = Required("sdk");
        if (zed)
        {
            string snapshot = Required("export"), server = Required("server");
            var log = options.Value("rpc-log");
            options.Paths(0);
            Console.WriteLine(ConfigureZed(snapshot, sdk, server, log));
        }
        else
        {
            string report = Required("report"), workspace = Required("workspace"), output = Required("output");
            options.Paths(0);
            Console.WriteLine(ExportSnapshot(report, workspace, sdk, output));
        }
    }

    private static string ExportSnapshot(string report, string workspace, string sdk, string output)
    {
        var bytes = File.ReadAllBytes(report);
        var data = JsonNode.Parse(bytes)!;
        Require((int?)data["version"] == 1 && (bool?)data["designTimeBuild"] == true &&
            data["projects"] is JsonArray { Count: > 0 }, "Expected a nonempty version 1 DesignTimeBuild report");
        var projects = data["projects"]!.AsArray();
        var names = projects.Select(p => (string)p!["project"]!).ToArray();
        Require(names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length,
            "Export one configured instance per unique project path");
        foreach (var name in names)
            Require(name.EndsWith(".csproj", StringComparison.Ordinal) && !name.Any(c => c < 32 || "\\:\"".Contains(c)) &&
                !name.Split('/').Any(part => part is "" or "." or ".."), "Unsupported relative C# project path: " + name);
        var configurations = projects.Select(p => (string?)p!["properties"]!["Configuration"] ?? "Debug").Distinct().ToArray();
        Require(configurations.Length == 1 && configurations[0].Length > 0 && !configurations[0].Any(c => c < 32 || c is '|' or '"'),
            "Export one valid graph configuration at a time");
        foreach (var project in projects)
            Require(project!["projectReferences"]!.AsArray().All(p => names.Contains((string)p!)), "Reference outside exported graph");

        workspace = Resolved(workspace);
        sdk = Resolved(sdk);
        Require(Directory.Exists(workspace), "Missing staged graph workspace");
        // Resolve the nearest existing parent before creating even the first missing directory.
        var parent = new DirectoryInfo(GetFullPath(output));
        while (!parent.Exists && parent.Parent != null) parent = parent.Parent;
        string relative = GetRelativePath(workspace, Resolved(parent.FullName));
        Require(IsPathRooted(relative) || relative.Split(DirectorySeparatorChar)[0] == "..", "Output overlaps staged graph workspace");
        output = NewRoot(output);
        string tree = Combine(output, "workspace");
        void Copy(DirectoryInfo directory, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                // Never expose authored project imports, even while copying the staged workspace.
                if (entry.Extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)) continue;
                var target = Combine(destination, entry.Name);
                if (entry is DirectoryInfo child)
                {
                    Require(child.LinkTarget == null, "Unexpected directory link " + child.FullName);
                    Copy(child, target);
                }
                else
                {
                    File.Copy(entry.FullName, target);
                    File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
                }
            }
        }
        Copy(new DirectoryInfo(workspace), tree);

        // Each compiler argument must survive MSBuild evaluation as a single literal item.
        static string Escape(string value) => string.Concat(value.Select(c => "%$@';?*()".Contains(c) ? $"%{(int)c:X2}" : c.ToString()));
        string Remap(JsonNode? value) => ((string)value!).Replace("{workspace}", tree).Replace("{sdk}", sdk);
        foreach (var p in projects)
        {
            string target = Remap(p!["targetPath"]);
            var items = new XElement("ItemGroup");
            void Include(string kind, string path) => items.Add(new XElement(kind, new XAttribute("Include", Escape(path))));
            foreach (var (field, kind) in new[] { ("compile", "Compile"), ("references", "ReferencePath"), ("compilerArguments", "CscCommandLineArgs") })
                foreach (var item in p[field]!.AsArray()) Include(kind, Remap(item));
            foreach (var reference in p["projectReferences"]!.AsArray()) Include("ProjectReference", Combine(tree, (string)reference!));
            new XElement("Project", new XAttribute("DefaultTargets", "Compile"),
                new XElement("PropertyGroup", new XElement("TargetPath", Escape(target)),
                    new XElement("TargetRefPath", Escape(Remap(p["targetRefPath"]))),
                    new XElement("AssemblyName", Escape(GetFileNameWithoutExtension(target)))),
                items,
                new XElement("Target", new XAttribute("Name", "CoreCompile")),
                new XElement("Target", new XAttribute("Name", "Compile"), new XAttribute("DependsOnTargets", "CoreCompile")),
                new XElement("Target", new XAttribute("Name", "ResolveReferences")),
                new XElement("Target", new XAttribute("Name", "GetTargetPath"), new XAttribute("Returns", "$(TargetPath)")))
                .Save(Combine(tree, (string)p["project"]!));
        }
        var solution = new XElement("Solution",
            new XElement("Configurations", new XElement("BuildType", new XAttribute("Name", configurations[0]))),
            names.Select(name => new XElement("Project", new XAttribute("Path", "workspace/" + name))));
        string path = Combine(output, "graph.slnx");
        File.WriteAllText(path, solution + "\n");
        File.WriteAllBytes(Combine(output, "design-time.json"), bytes);
        var files = Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories)
            .Select(file => GetRelativePath(output, file).Replace('\\', '/')).Where(file => !file.Split('/').Contains(".zed"))
            .Order(StringComparer.Ordinal).ToDictionary(file => file, file => Digest(Combine(output, file)));
        Write(Combine(output, "graph-editor.json"), new { version = 1, sourceReportSHA256 = files["design-time.json"], projects = names, files });
        return path;
    }

    private static string ConfigureZed(string snapshot, string sdk, string server, string? log)
    {
        sdk = Resolved(sdk);
        snapshot = Resolved(snapshot);
        server = Resolved(server);
        string solution = Combine(snapshot, File.Exists(Combine(snapshot, "graph.slnx")) ? "graph.slnx" : "graph.sln");
        string wrapper = Combine(Rules, "examples/graph-editor/server.sh");
        foreach (string file in new[] { Combine(sdk, "dotnet"), Combine(sdk, "sdk/11.0.101/MSBuild.dll"), server, solution, wrapper })
            Require(File.Exists(file), "Missing input: " + file);
        List<string> arguments = [sdk, server, "--solution", solution];
        if (log != null) arguments.AddRange(["--rpclog", GetFullPath(log)]);
        var settings = new
        {
            languages = new { CSharp = new { language_servers = new[] { "csharp-ls", "!roslyn", "!omnisharp" }, format_on_save = "off" } },
            lsp = new Dictionary<string, object> { ["csharp-ls"] = new { binary = new { path = wrapper, arguments } } },
        };
        var directory = new DirectoryInfo(Combine(snapshot, ".zed"));
        Require(directory.LinkTarget == null, "Refusing linked Zed directory");
        directory.Create();
        using var fileStream = new FileStream(Combine(directory.FullName, "settings.json"), FileMode.CreateNew);
        JsonSerializer.Serialize(fileStream, settings, Format);
        return snapshot;
    }
}
