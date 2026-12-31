using System.IO.Compression;
using System.Xml.Linq;

internal sealed partial class Qualification
{
    private static string Symbol(string phase) => "GRAPH_" + phase.ToUpperInvariant();

    private static JsonArray CheckSnapshot(string directory, string phase, string report)
    {
        var data = Read(Combine(directory, report));
        var projects = data["projects"]!.AsArray();
        Require((bool)data["designTimeBuild"]! && projects.Count == 3 &&
            projects.All(p => ((string)p!["defineConstants"]!).Split(';').Contains(Symbol(phase))), "Incorrect design-time inputs");
        Require(!Directory.EnumerateFiles(Combine(directory, "workspace"), "*.dll", SearchOption.AllDirectories).Any(), "Editor compiled a graph assembly");
        return projects;
    }

    private static void CheckDescriptor(string file)
    {
        var project = XElement.Load(file);
        Require(project.Attribute("Sdk") == null && !project.Descendants().Any(e =>
            e.Name.LocalName is "Import" or "UsingTask" || e.Name.LocalName == "Target" && e.HasElements), file);
    }

    private void CheckEditorArguments(string output, string name, string[] arguments)
    {
        string tree = Resolved(Combine(output, "workspace")), project = Combine(tree, name), sdk = Resolved(Sdk);
        CheckDescriptor(project);
        var result = Run(output, ["msbuild", project, "-target:Compile", "-getItem:CscCommandLineArgs", "-nologo", "-verbosity:quiet"],
            executable: Dotnet, seconds: 60, environment: new() { ["MSBUILDDISABLENODEREUSE"] = "1", ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false" });
        var observed = JsonNode.Parse(result.Output)!["Items"]!["CscCommandLineArgs"]!.AsArray().Select(i => (string)i!["Identity"]!);
        Require(observed.SequenceEqual(arguments.Select(a => a.Replace("{workspace}", tree).Replace("{sdk}", sdk))),
            "Compiler arguments changed during evaluation: " + name);
    }

    private void Editor(Options options)
    {
        bool edited = options.Flag("edited");
        string path = options.Paths(1).Single(), phase = edited ? "edited" : "cold";
        string root = edited ? Resolved(path) : NewRoot(path);
        string producer = Combine(root, "producer"), source = Combine(producer, "P0/Code.cs");
        if (!edited)
        {
            Directory.CreateDirectory(producer);
            GraphChain.Create(producer, 3, "11.0.101", args => Run(producer, args, executable: Dotnet).Output);
            File.WriteAllText(source, """
                namespace Shared;
                public static class Api
                {
                #if GRAPH_EDITED
                    public static string Value => "graph edit";
                #else
                    public static int Value => 7;
                #endif
                }
                """ + "\n");
            File.WriteAllText(Combine(producer, "P1/Code.cs"), "namespace Middle; public static class Relay { public static object Value => Shared.Api.Value; }\n");
            File.WriteAllText(Combine(producer, "P2/Code.cs"), "using Shared;\nvar answer = Api.Value;\nSystem.Console.WriteLine(answer);\n");
            File.WriteAllText(Module(producer), "load(\"@rules_msbuild//msbuild:sync.bzl\",\"msbuild_sync\")\nmsbuild_sync(name=\"sync\",projects=[\"P2/P2.csproj\"])\n");
        }
        else Require(File.Exists(Combine(root, "cold-receipt.json")), "Prepare the cold snapshot first");
        File.WriteAllText(Combine(producer, "Directory.Build.props"), "<Project><PropertyGroup><LangVersion>latest</LangVersion>" +
            $"<DefineConstants>{Symbol(phase)}</DefineConstants></PropertyGroup></Project>");
        void Invoke(params string[] args) =>
            Run(producer, ["--batch", "--output_user_root=" + Combine(root, "bazel-user"), .. args], Combine(root, phase + "-" + args[0] + ".log"), 600);
        Invoke("run", "//:sync");
        if (!edited) File.AppendAllText(Combine(producer, "BUILD.bazel"), "load(\":graph.generated.bzl\",\"app_graph\")\napp_graph(name=\"editor\",target=\"DesignTimeBuild\")\n");
        var timer = Stopwatch.StartNew();
        Invoke("build", "//:editor", "--jobs=2", "--execution_log_json_file=" + Combine(root, phase + "-execution.json"));
        timer.Stop();
        string graph = Combine(producer, "bazel-bin/editor.graph"), output = Combine(root, phase), report = Combine(graph, "report.json");
        var projects = CheckSnapshot(graph, phase, "report.json");
        string solution = ExportSnapshot(report, Combine(graph, "workspace"), Sdk, output);
        string canary = Combine(output, "workspace/Directory.Build.props"), marker = Combine(output, "graph-editor.json");
        File.WriteAllText(canary, "<Project><Import Project=\"graph-editor-must-not-import.props\" /></Project>");
        var metadata = Read(marker);
        metadata["files"]!["workspace/Directory.Build.props"] = Digest(canary);
        metadata["qualificationControl"] = "Copied props imports a nonexistent file; generated project descriptors have no imports";
        Write(marker, metadata);
        foreach (var project in projects)
            CheckEditorArguments(output, (string)project!["project"]!, project["compilerArguments"]!.Deserialize<string[]>()!);
        CheckSnapshot(output, phase, "design-time.json");
        Write(Combine(root, phase + "-receipt.json"), new { phase, buildSeconds = timer.Elapsed.TotalSeconds, reportSHA256 = Digest(report),
            projects = projects.Select(p => p!["project"]), solution, sourceSHA256 = Digest(source) });
        Console.WriteLine(solution);
    }

    private static void Receipt(Options options)
    {
        string package = options.Value("package") ?? throw new ArgumentException("Missing --package");
        string server = options.Value("server-root") ?? throw new ArgumentException("Missing --server-root");
        string? cold = options.Value("cold-export"), edited = options.Value("edited-export");
        string root = Resolved(options.Paths(1).Single());
        var pin = Read(Combine(Rules, "examples/graph-editor/client-pin.json"));
        Require(Digest(package) == (string)pin["sha256"]!, "Language-server package changed");
        using var archive = ZipFile.OpenRead(package);
        foreach (var item in archive.Entries.Where(e => e.Name != ""))
        {
            using var stream = item.Open();
            using var file = File.OpenRead(Combine(server, item.FullName));
            Require(System.Security.Cryptography.SHA256.HashData(stream).SequenceEqual(System.Security.Cryptography.SHA256.HashData(file)), item.FullName);
        }
        Dictionary<string, object> phases = [];
        string? original = null;
        foreach (var (phase, type, line) in new[] { ("cold", "int", 6), ("edited", "string", 4) })
        {
            string snapshot = Resolved((phase == "cold" ? cold : edited) ?? Combine(root, phase));
            foreach (var p in CheckSnapshot(snapshot, phase, "design-time.json"))
                CheckDescriptor(Combine(snapshot, "workspace", (string)p!["project"]!));
            var binary = Read(Combine(snapshot, ".zed/settings.json"))["lsp"]!["csharp-ls"]!["binary"]!;
            string[] launch = binary["arguments"]!.Deserialize<string[]>()!;
            int index = Array.IndexOf(launch, "--solution");
            string solution = File.Exists(Combine(snapshot, "graph.slnx")) ? "graph.slnx" : "graph.sln";
            Require(index >= 0 && launch[index + 1] == Combine(snapshot, solution), "Wrong solution");
            int clients = 0, servers = 0;
            Dictionary<string, string> methods = [];
            List<string> hovers = [];
            bool definition = false, changed = false;
            foreach (string row in File.ReadLines(Combine(root, "zed-" + phase + "-rpc.log")))
            {
                if (!row.StartsWith("READ  ") && !row.StartsWith("WRITE ")) continue;
                var message = JsonNode.Parse(row[6..])!.AsObject();
                string? id = message["id"]?.ToJsonString();
                if (row.StartsWith("READ  ") && message["method"] is JsonNode request)
                {
                    var args = message["params"]!;
                    if (id != null) methods[id] = request.ToString();
                    if (request.ToString() == "initialize")
                    {
                        var client = args["clientInfo"]!;
                        Require((string)args["rootUri"]! == new Uri(snapshot).AbsoluteUri && (string)client["name"]! == "Zed" &&
                            ((string)client["version"]!).Split('+')[0] == (string)pin["qualifiedVersion"]!, "Unexpected Zed client");
                        clients++;
                    }
                    if (request.ToString() == "textDocument/didChange" && (int)args["textDocument"]!["version"]! > 0)
                        changed |= args["contentChanges"]!.AsArray().Any(c => ((string)c!["text"]!).Contains("editedAnswer"));
                }
                else if (row.StartsWith("WRITE ") && message["result"] is JsonNode result && id != null)
                {
                    if (result is JsonObject obj && obj["serverInfo"] is JsonNode info)
                    {
                        Require((string)info["name"]! == "csharp-ls" && ((string)info["version"]!).StartsWith((string)pin["version"]!), "Unexpected server");
                        servers++;
                    }
                    switch (methods.GetValueOrDefault(id))
                    {
                        case "textDocument/hover": hovers.Add((string)result["contents"]!["value"]!); break;
                        case "textDocument/definition":
                            definition |= result.AsArray().Any(d => ((string)d!["uri"]!).EndsWith("/workspace/P0/Code.cs") && (int)d["range"]!["start"]!["line"]! == line);
                            break;
                        case "textDocument/diagnostic":
                            Require(result["items"]?.AsArray().Any(i => (int?)i!["severity"] == 1) != true, result.ToString());
                            break;
                    }
                }
            }
            Require(clients > 0 && servers > 0 && definition && hovers.Contains($"```csharp\n{type} answer\n```"), "Missing editor proof in " + phase);
            if (phase == "edited") Require(changed && hovers.Contains("```csharp\nstring editedAnswer\n```") &&
                !File.ReadAllText(Combine(snapshot, "workspace/P2/Code.cs")).Contains("editedAnswer"), "Expected unsaved buffer edit");
            string hash = Digest(Combine(snapshot, "workspace/P0/Code.cs"));
            Require((original ??= hash) == hash, "Graph flag control also changed source bytes");
            phases[phase] = new { hover = type + " answer", definitionProject = "P0/P0.csproj", definitionLine = line + 1,
                reportSHA256 = Digest(Combine(snapshot, "design-time.json")), clientConnections = clients, configuredLaunch = binary, sourceSHA256 = hash };
        }
        var summary = new { client = pin["client"], clientVersion = pin["qualifiedVersion"], server = pin["server"],
            serverVersion = pin["version"], packageSHA256 = pin["sha256"], phases, liveBufferHover = "string editedAnswer" };
        Write(Combine(root, "client-receipt.json"), summary);
        Console.WriteLine(JsonSerializer.Serialize(summary, Format));
    }
}
