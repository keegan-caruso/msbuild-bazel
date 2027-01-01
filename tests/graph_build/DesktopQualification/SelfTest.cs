using System.IO.Compression;
using System.Runtime.CompilerServices;

internal static partial class Desktop
{
    static string Host => Environment.ProcessPath!;
    static void Reject(Action action, string error = "", [CallerArgumentExpression(nameof(action))] string? label = null)
    {
        try { action(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or JsonException or ArgumentException)
        {
            Require(ex.Message.Contains(error, StringComparison.OrdinalIgnoreCase), $"Unexpected failure {label}: {ex.Message}");
            return;
        }
        throw new InvalidOperationException("Expected rejection: " + label);
    }

    static string Put(string file, string text)
    {
        File.WriteAllText(Target(file), text);
        return file;
    }

    static string InvokeHost(string dir, string? expectedError, params string[] args)
    {
        var result = Execute(Command(dir, Host, args), 120);
        Require(expectedError == null ? result.ExitCode == 0 : result.ExitCode != 0 && result.Text.Contains(expectedError),
            $"Unexpected {string.Join(' ', args)} exit {result.ExitCode} (expected {expectedError ?? "success"}): {result.Text}");
        return result.Text;
    }

    static string Compile(string dir, string project, string? error = null)
    {
        InvokeHost(dir, error, "build", project + ".csproj", "-c", "Release", "-p:UseSharedCompilation=false", "-p:NuGetAudit=false", "-v:q");
        return Combine(dir, "bin/Release/net11.0", project + ".dll");
    }

    static void SelfTest()
    {
        using var temp = new TemporaryDirectory("desktop-");
        string root = temp.FullName;
        Put(Combine(root, "NuGet.Config"), ClearNuget);
        TestHarness(root);
        TestFixtureHost(root);
        string selector = CheckToolBuild(root);
        string graph = Fresh(Combine(root, "graph"));
        var request = CreateSelection(graph, root);
        TestSelection(root, request, selector);
        TestForms(root, request, selector);
        Console.WriteLine("PASS WinForms source, live selection, layout and pack controls");
        TestWpf(root);
        TestInventory(root);
        TestSuites(root);
        TestEdits(root);
        Console.WriteLine("PASS desktop receipts, bindings, pack ownership, suites and edits");
        CheckGuards(root);
        CheckWpfPack(root);
        Console.WriteLine("PASS managed startup guards, WPF drivers and PE controls");
    }

    static void TestHarness(string root)
    {
        Require(Relative("ref/Foo.dll") == "ref/Foo.dll", "Expected a regular asset");
        foreach (string bad in new[] { "", "/abs", "a\\b", "C:/x", "../up", "a/./b", "a//b" }) Reject(() => Relative(bad));
        string csv = "Algorithm,Hash,Path\n", row = $"SHA256,{new string('A', 64)},D:/d11/src/File.dll\n";
        Map ReadRows(string entries) => Csv(csv + entries, "D:/d11/src");
        Require(ReadRows(row)["file.dll"] == new string('a', 64), "Expected SHA256 inventory");
        Reject(() => ReadRows(row + row), "Duplicate");
        Reject(() => ReadRows(row + row.ToLowerInvariant()), "Duplicate");
        Reject(() => ReadRows(row.Replace(new string('A', 64), "bad")), "SHA256");
        foreach (string bad in new[] { "D:/other/file.dll", "D:/d11/src/../outside.dll", "D:/d11/src/ref//file.dll" })
            Reject(() => ReadRows(row.Replace("D:/d11/src/File.dll", bad)));
        var workspace = new Workspace(root, Combine(root, "base"), ["--jobs=2"]);
        var run = workspace.BazelCommand("sync", ["run", "//:sync", "--", "--check"], true);
        Require(run.ArgumentList.TakeLast(4).SequenceEqual(["--jobs=2", "--execution_log_json_file=" + Combine(root, "sync.execution.json"), "--", "--check"]),
            "Flags must precede the separator");
        Require(workspace.BazelCommand("info", ["info", "bazel-bin"]).ArgumentList.Contains("--jobs=2")
            && !workspace.BazelCommand("shutdown", ["shutdown"]).ArgumentList.Contains("--jobs=2"), "Unexpected Bazel flags");
        workspace.Run("host", Command(root, Host, "--version"));
        Reject(() => workspace.Run("fail", Command(root, Host, "missing-desktop-command.dll")), "fail returned");
        Require(Read<Step[]>(Combine(root, "receipts.json")) is [{ ExitCode: 0 }, { ExitCode: not 0 }], "Missing receipt");
    }

    static XElement PackEntry(string path, string kind, string? culture)
    {
        var item = new XElement("File", new XAttribute("Type", kind), new XAttribute("Path", path));
        if (kind != "Native") item.SetAttributeValue("AssemblyName", GetFileNameWithoutExtension(path));
        if (culture != null) item.SetAttributeValue("Culture", culture);
        return item;
    }

    static string CompilePackTool(string dir, string project, string helper, bool checkImports = false)
    {
        foreach (string file in new[] { project + ".csproj", project + ".cs.txt", helper })
            Copy(Combine(Packs, file), Combine(dir, file));
        if (checkImports) Compile(dir, project, "unexpected consumer import");
        Copy(Combine(Packs, "Directory.Build.props"), Combine(dir, "Directory.Build.props"));
        return Compile(dir, project);
    }

    static string CheckToolBuild(string root)
    {
        string consumer = Fresh(Combine(root, "consumer"));
        Put(Combine(consumer, "Directory.Build.targets"), """
            <Project><Target Name="ConsumerOnly" BeforeTargets="CoreCompile"><Error Text="unexpected consumer import" /></Target></Project>
            """);
        string dir = Fresh(Combine(consumer, "external/rules/tests/desktop/packs"));
        CompilePackTool(dir, "WinFormsPacks", "PackMetadata.cs.txt", checkImports: true);
        return CompilePackTool(Fresh(Combine(consumer, "selector")), "WinFormsProducts", "Select.cs.txt");
    }

    static Selection CreateSelection(string graph, string root)
    {
        var recipe = DirectRecipe();
        var archives = new List<string>();
        var packages = new List<object>();
        foreach (var (name, package) in recipe.Packages)
        {
            string file = Combine(root, $"{name}.{package.Version}.nupkg".ToLowerInvariant());
            archives.Add(file);
            using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
                foreach (string path in new[] { package.Reference, package.Runtime }.Concat(recipe.RuntimeOnlyAssemblies.GetValueOrDefault(name, [])).Distinct())
                {
                    using var entry = new StreamWriter(zip.CreateEntry(path).Open());
                    entry.Write(path);
                }
            packages.Add(new { id = name, package.Version, sha256 = Hash(file) });
        }
        foreach (var (name, owner) in Owners(true))
        {
            string folder = Combine(graph, $"artifacts/bin/{owner}/Release/net11.0");
            Put(Combine(folder, name + ".dll"), name);
            if (recipe.SourceReferences[name] is string reference) Put(Combine(graph, reference), "reference " + name);
            var runtime = new JsonObject { [name + ".dll"] = new JsonObject() };
            var runtimeTargets = new JsonObject();
            if (name == "System.Windows.Forms")
            {
                foreach (var package in recipe.Packages.Values)
                {
                    runtime[package.Reference] = new JsonObject();
                    if (package.Reference != package.Runtime) runtimeTargets[package.Runtime] = new JsonObject { ["assetType"] = "runtime" };
                }
                foreach (string path in recipe.RuntimeOnlyAssemblies.Values.SelectMany(v => v)) runtimeTargets[path] = new JsonObject { ["assetType"] = "runtime" };
            }
            Write(Combine(folder, name + ".deps.json"), new { targets = new { tfm = new { product = new { runtime, runtimeTargets } } } });
            if (Localized.Contains(name))
                foreach (string culture in Cultures) Put(Combine(folder, culture, name + ".resources.dll"), name + culture);
        }
        string output = Fresh(Combine(root, "packs-bin"));
        var request = new Selection(graph, Combine(root, "lock.json"), [.. archives], Combine(root, "recipe.json"),
            Combine(output, "selected"), Combine(output, "expected-layouts.json"), Combine(output, "manifest.json"));
        Write(request.Lock, new { packages });
        Write(request.Recipe, recipe);
        return request;
    }

    static void TestSelection(string root, Selection request, string selector)
    {
        var recipe = Read<Recipe>(RecipePath);
        string products = Combine(root, "products");
        var manifest = Materialize(request.Workspace, request.Lock, request.Archives, products, recipe, false);
        var provenance = Read<JsonObject>(Combine(products, "provenance.json"));
        Require(manifest.Assemblies.Count == 19 && manifest.Assemblies["System.Windows.Forms"] is var forms && forms.Reference != forms.Runtime &&
            manifest.Assemblies["System.Diagnostics.EventLog.Messages"] is var messages && messages.Reference == messages.Runtime &&
            provenance["sourceReferenceFallback"]!.AsArray().Select(n => (string)n!).SequenceEqual(["Accessibility", "Microsoft.VisualBasic", "System.Drawing"]) &&
            (string?)provenance["runtimeOnlyReferenceFallback"]!.AsArray().Single() == "System.Diagnostics.EventLog.Messages", "Incorrect live product roles");

        string file = Combine(root, "request.json");
        Write(file, request);
        InvokeHost(root, null, selector, file);
        var contract = Read<Contract>(request.Contract);
        Require(contract.References.Count == 22 && contract.Runtime.Count == 75, "Unexpected selection");
        TestFormsPack(root, request, contract);

        foreach (var (name, owner) in Design)
        {
            string filePath = Combine(request.Workspace, $"artifacts/bin/{owner}/Release/net11.0/{name}.deps.json");
            string content = File.ReadAllText(filePath);
            File.Delete(filePath);
            Reject(() => Select(request), $"Missing {owner} dependency manifest");
            Put(filePath, content);
        }
        string deps = Combine(request.Workspace, "artifacts/bin/System.Windows.Forms/Release/net11.0/System.Windows.Forms.deps.json");
        string original = File.ReadAllText(deps);
        foreach (string role in new[] { "native", "runtime", "runtimeTargets" })
        {
            var data = Read<JsonObject>(deps);
            data["targets"]!["tfm"]!["product"]![role] = new JsonObject { ["other.dll"] = new JsonObject() };
            Write(deps, data);
            Reject(() => Select(request), role == "runtime" ? "Unmatched" : "Unexpected");
            Put(deps, original);
        }
        string facade = Put(Combine(request.Workspace, "artifacts/obj/Accessibility/Release/net11.0/ref/Accessibility.dll"), "unexpected");
        Reject(() => Select(request), "reference assembly");
        File.Delete(facade);
        Reject(() => Select(request with { Archives = [.. request.Archives.Skip(1)] }), "one producer archive");
        Reject(() => Select(request with { Archives = [.. request.Archives, request.Archives[0]] }), "one producer archive");
        string satellite = Combine(request.Workspace, "artifacts/bin/System.Windows.Forms/Release/net11.0/de/System.Windows.Forms.resources.dll");
        File.Delete(satellite);
        Reject(() => Select(request), "satellite inventory");
        Put(satellite, "System.Windows.Formsde");
        string archive = request.Archives.First();
        var bytes = File.ReadAllBytes(archive);
        Put(archive, "tampered");
        Reject(() => Select(request), "archive digest");
        File.WriteAllBytes(archive, bytes);
        string reference = Combine(request.Workspace, recipe.SourceReferences["System.Windows.Forms"]!);
        File.Delete(reference);
        Reject(() => Select(request), "reference assembly");
        Put(reference, "reference System.Windows.Forms");
        var runtimeOnly = recipe.RuntimeOnlyAssemblies.Single();
        recipe.RuntimeOnlyAssemblies[runtimeOnly.Key] = [.. runtimeOnly.Value, .. runtimeOnly.Value];
        Reject(() => Materialize(request.Workspace, request.Lock, request.Archives, Combine(root, "duplicate"), recipe, false), "Duplicate");
    }
}
