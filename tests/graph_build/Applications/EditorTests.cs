using System.Xml.Linq;

internal sealed partial class Qualification
{
    private void CheckExport(string temp, Action<Action> reject)
    {
        var root = Resolved(Directory.CreateDirectory(Combine(temp, "graph editor")).FullName);
        var workspace = Combine(root, "producer");
        var directory = Directory.CreateDirectory(Combine(workspace, "P")).FullName;
        var source = Combine(directory, "Code.cs");
        File.WriteAllText(source, "public class C {}");
        File.WriteAllText(Combine(directory, "P.csproj"), """<Project><Import Project="missing-authored.targets"/></Project>""");
        File.WriteAllText(Combine(workspace, "Directory.Build.props"), "invalid XML: must never be imported");
        string[] arguments = ["/noconfig", "/target:library", "/define:FIRST;SECOND",
            "/pathmap:{workspace}=/source with spaces/$literal@(name)", "/reference:{sdk}/A%3BB.dll", "Code.cs"];
        object Project(string project = "P/P.csproj", string configuration = "Release", params string[] references) => new
        {
            project, properties = new { Configuration = configuration }, projectReferences = references, compilerArguments = arguments,
            targetPath = "{workspace}/P/bin/P.dll", targetRefPath = "{workspace}/P/obj/ref/P.dll",
            compile = new[] { "Code.cs" }, references = Array.Empty<string>(),
        };
        var report = Combine(root, "report.json");
        var output = Combine(root, "snapshot");
        string Export(string path, params object[] projects)
        {
            Write(report, new { version = 1, designTimeBuild = true, projects });
            return ExportSnapshot(report, workspace, Sdk, path);
        }
        void Invalid(string path, params object[] projects)
        {
            reject(() => Export(path, projects));
            Require(!Path.Exists(path), "Invalid export created " + path);
        }
        Invalid(output);
        Invalid(output, Project(), Project("p/p.csproj"));
        Invalid(output, Project(), Project("Q.csproj", "Debug"));
        Invalid(output, Project(configuration: "Release|unexpected"));
        Invalid(output, Project(references: ["Outside/Other.csproj"]));
        foreach (var name in new[] { "../P.csproj", "/P.csproj", "P/quote\".csproj", "a\\b.csproj", "P//P.csproj", "P/./P.csproj" })
            Invalid(output, Project(name));
        Invalid(Combine(workspace, "new/nested"), Project());
        if (!OperatingSystem.IsWindows())
        {
            var link = Directory.CreateSymbolicLink(Combine(root, "alias"), workspace);
            Invalid(Combine(link.FullName, "export"), Project());
        }
        File.SetAttributes(source, FileAttributes.ReadOnly);
        try
        {
            string solution = Export(output, Project());
            reject(() => Export(output, Project()));
            var xml = XElement.Load(solution);
            Require(solution == Combine(output, "graph.slnx") &&
                (string?)xml.Element("Configurations")!.Element("BuildType")!.Attribute("Name") == "Release" &&
                (string?)xml.Elements("Project").Single().Attribute("Path") == "workspace/P/P.csproj", "Unexpected solution");
            CheckEditorArguments(output, "P/P.csproj", arguments);
            Require(!Directory.EnumerateFiles(output, "*.dll", SearchOption.AllDirectories).Any(), "Static export compiled an assembly");
            string copied = Combine(output, "workspace/P/Code.cs");
            var manifest = Read(Combine(output, "graph-editor.json"));
            Require((string?)manifest["sourceReportSHA256"] == Digest(report) &&
                (string?)manifest["files"]!["workspace/P/Code.cs"] == Digest(source), "Unexpected snapshot hashes");
            File.WriteAllText(copied, "public class Edited {}");
            Require(File.ReadAllText(source) == "public class C {}" && File.GetAttributes(source).HasFlag(FileAttributes.ReadOnly),
                "Export modified producer");
            if (OperatingSystem.IsWindows()) return;

            string server = Combine(root, "server.dll"), log = Combine(root, "rpc log");
            File.WriteAllText(server, "");
            ConfigureZed(output, Sdk, server, log);
            string settings = Combine(output, ".zed/settings.json");
            var launch = Read(settings)["lsp"]!["csharp-ls"]!["binary"]!;
            Require(launch["arguments"]!.Deserialize<string[]>()!.SequenceEqual([Resolved(Sdk), server, "--solution", solution, "--rpclog", log]),
                "Unexpected Zed arguments");
            try { ConfigureZed(output, Sdk, server, null); }
            catch (IOException) { return; }
            throw new InvalidDataException("Overwrote existing Zed settings");
        }
        finally { File.SetAttributes(source, FileAttributes.Normal); }
    }
}
