internal static partial class Desktop
{
    static void TestInventory(string root)
    {
        var props = XElement.Parse("""
            <Project><PropertyGroup>
              <ExternalShippingProjects>WindowsBase;PresentationBuildTasks;DirectWriteForwarder;System.Printing;wpfgfx</ExternalShippingProjects>
              <ExternalHandCraftedReferenceProjects>PresentationFramework.Fluent-ref</ExternalHandCraftedReferenceProjects>
              <WindowsDesktopSdkProject>PresentationBuildTasks</WindowsDesktopSdkProject>
              <CycleBreakerProjects>System.Printing-PresentationFramework-api-cycle</CycleBreakerProjects>
            </PropertyGroup></Project>
            """);
        const string fluent = "PresentationFramework.Fluent-ref/Release/net11.0/Fluent.dll", owner = "WindowsBase/x64/Release/net11.0/WindowsBase.dll",
            host = "System.Printing/x64/Release/net11.0/Ijwhost.dll";
        var rows = new Map
        {
            [owner] = "a", ["WindowsBase.Tests/x64/Release/net11.0/WindowsBase.dll"] = "a", [fluent] = "a",
            ["PresentationBuildTasks/x64/Release/net11.0/WindowsBase.dll"] = "a",
            ["System.Printing-PresentationFramework-api-cycle/x64/Release/net11.0/System.Printing.dll"] = "b",
            ["PresentationNative/x64/Release/PresentationNative_cor3.dll"] = "a", ["wpfgfx/x64/Release/wpfgfx_cor3.dll"] = "a"
        };
        var (items, forbidden) = SelectWpf(rows, props);
        Require(forbidden.ContainsKey("b") && items.Count == 4 && items["Fluent.dll"].Group == "reference" &&
            items["native/PresentationNative_cor3.dll"].Origin == DncEng && items["native/wpfgfx_cor3.dll"].Origin.Contains("bilinearspan.lib"), "Owner selection");
        rows[host] = rows["DirectWriteForwarder/x64/Release/net11.0/Ijwhost.dll"] = "a";
        Require(SelectWpf(rows, props).Selected["native/Ijwhost.dll"].Paths.Count == 2, "Missing IJW copy");
        rows[host] = "b";
        Reject(() => SelectWpf(rows, props), "Conflicting");
        Reject(() => SelectWpf(new Map { ["WindowsBase/x64/Release/net11.0/de/WindowsBase.resources.dll"] = "a" }, props), "Incomplete");
        string refs = Fresh(Combine(root, "refs"));
        string extra = Put(Combine(refs, "Other.dll"), "bytes");
        var result = CompareWpf(items, [], refs, "references");
        Require(result.Missing is ["Fluent.dll"] && result.Extra is ["Other.dll"], "Incorrect missing/extra DLLs");
        string target = Combine(refs, "Fluent.dll");
        File.Move(extra, target);
        Require(CompareWpf(items, [], refs, "references").Identical.Count == 0, "Changed control DLL");
        Reject(() => CompareWpf(items, new Map { [Hash(target)] = "cycle" }, refs, "references"), "cycle");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Combine(refs, "sub"), Combine(root, "graph"));
            Reject(() => CompareWpf(items, [], refs, "references"), "symlink");
        }
        string workspace = Fresh(Combine(root, "workspace")), runtime = Fresh(Combine(root, "runtime"));
        Put(Combine(workspace, "artifacts/bin", owner), "new");
        string file = Put(Combine(runtime, "lib/net11.0/WindowsBase.dll"), "new");
        var selected = SelectWpf(new Map { [owner] = "a" }, props).Selected;
        var hashes = CompareWpf(selected, [], workspace, "workspace").Sha256;
        Require(CompareWpf(selected, [], runtime, "runtime", hashes) is { Missing.Length: 0, Extra.Length: 0 }, "Unexpected runtime inventory");
        Put(file, "bad");
        Reject(() => CompareWpf(selected, [], runtime, "runtime", hashes), "differs");
    }

    static void TestSuites(string root)
    {
        var contract = Read<WpfContract>(Combine(Packs, "wpf.json"));
        Require(contract.Cultures.Length == 13 && contract.Native["Ijwhost.dll"].Length == 2 &&
            contract.Managed.ToHashSet().IsSupersetOf(contract.References.Concat(contract.Satellites)), "Unexpected WPF owner sets");
        string work = Fresh(Combine(root, "suite-fixture"));
        string pack = Combine(work, "wpf_packs.runtime");
        var manifest = new Dictionary<string, Owner>();
        var list = new XElement("FileList");
        void ProductFile(string file, string[] owners, string kind, string? culture = null)
        {
            string key = (kind == "Native" ? Native : Lib) + file;
            var item = new XElement("File", new XAttribute("Type", kind), new XAttribute("Path", key));
            if (kind != "Native") item.SetAttributeValue("AssemblyName", GetFileNameWithoutExtension(file));
            if (culture != null) item.SetAttributeValue("Culture", culture);
            list.Add(item);
            foreach (string owner in owners)
            {
                Put(Combine(work, "graph.graph/workspace/artifacts/bin", owner), file);
                Put(Combine(work, owner), "control");
            }
            manifest.Add(key, new(owners, Hash(Put(Combine(pack, key), file))));
        }
        foreach (string name in contract.Managed)
        {
            string prefix = name + "/x64/Release/net11.0/";
            ProductFile(name + ".dll", [prefix + name + ".dll"], "Managed");
            if (contract.Satellites.Contains(name))
                foreach (string c in Cultures)
                {
                    string file = $"{c}/{name}.resources.dll";
                    ProductFile(file, [prefix + file], "Resources", c);
                }
        }
        foreach (var (file, paths) in contract.Native) ProductFile(file, paths, "Native");
        string xml = Target(Combine(pack, "data/RuntimeList.xml"));
        list.Save(xml);
        Write(Combine(work, "wpf_packs.manifest.json"), manifest);
        var suites = Suites(work, work, true).ToList();
        Require(suites is [{ Owners.Count: 19, Baseline.Total: 2394 }, { Owners.Count: 78, Baseline.Skipped: 2 }, { Owners.Count: 51 }]
            && suites.All(s => s.Owners.ContainsKey("Ijwhost.dll") == (s.Product != "System.Xaml")), "WPF suite ownership");
        var suite = suites[0];
        foreach (var (file, path) in suite.Owners) Copy(path, Combine(suite.Source, file));
        const string nameDll = "System.Xaml.dll", key = Lib + nameDll;
        Put(Combine(suite.Source, "System.Xaml.Tests.dll"), "same");
        string own = suite.Owners[nameDll];
        StageSuite(suite, Combine(root, "copy"), true);
        void ValidateSuite() => WpfSuite(work, work, contract, manifest, "System.Xaml", ["System.Xaml"]);
        Put(xml, "<FileList/>");
        Reject(ValidateSuite, "file list");
        list.Save(xml);
        contract.ExcludedCycles.Add(manifest[key].Sha256, "cycle");
        Reject(ValidateSuite, "owner");
        contract.ExcludedCycles.Clear();
        manifest[key] = manifest[key] with { Paths = ["System.Xaml-ref/Release/net11.0/System.Xaml.dll"] };
        Reject(ValidateSuite, "owner");
        string summary = "Test run summary: OK - D:/x/System.Xaml.Tests.dll (net11.0|x64)\r\n total: 9\r\n failed: 0\r\n succeeded: 9\r\n skipped: 0\r\n";
        Require(ParseCounts(summary.Replace("total: 9", "total: 10"), "System.Xaml.Tests").Unrun == 1, "Incomplete results");
        Reject(() => ParseCounts(summary + "total: 9\n", "System.Xaml.Tests"));
        Reject(() => ParseCounts(summary.Replace("total: 9", "total: 8"), "System.Xaml.Tests"), "Inconsistent");
        Reject(() => Probe("System.Xaml", suite.Source, suite.Owners, []), "No load");
        Reject(() => Probe("System.Xaml", suite.Source, suite.Owners, [own]), "Unexpected");
        Result Fake(ProcessStartInfo command, int seconds)
        {
            File.WriteAllText(command.Environment["DESKTOP_PROBE"]!, Combine(command.WorkingDirectory, nameDll));
            return new(0, 1, summary, "");
        }
        string pathOut = Combine(root, "suite-run");
        Reject(() => RunSuites([], Host, "hook", pathOut, Fake), "at least one");
        Reject(() => RunSuites([suite], Host, "hook", pathOut, Fake), "comparison failed");
        Require(Read<JsonObject>(Combine(pathOut, "results.json")).All(p => (string?)p.Value!["status"] == "failed"), "Expected baseline drift");
        RunSuites([suite with { Baseline = null }], Host, "hook", pathOut + "-ok", Fake);
        Put(Combine(pack, key), "changed");
        Reject(() => StageSuite(suite, Combine(root, "bad-stage"), true), "Changed pack");
        Put(own, "wrong");
        Reject(() => StageSuite(suite, Combine(root, "bad-control"), false), "Wrong upstream");
        Reject(() => RunSuites([suite], Host, "hook", pathOut + "-bad", Fake), "comparison failed");
        var status = Read<JsonObject>(Combine(pathOut + "-bad", "results.json"));
        Require((string?)status["System.Xaml.Tests.control"]!["status"] == "unrun" &&
            (string?)status["System.Xaml.Tests.graph"]!["status"] == "skipped", "Broken control must skip graph comparison");
    }

    static void TestEdits(string root)
    {
        string path = Put(Combine(root, "edit"), "abc");
        var edit = new Edit("probe", path, "b", "z");
        Reject(() => edit.Apply(() => throw new InvalidOperationException("failed")), "failed");
        Require(File.ReadAllText(path) == "abc", "Edit did not revert");
        Reject(() => edit.Apply(() => Put(path, "new")), "concurrent");
        Require(File.ReadAllText(path) == "new", "Overwrote concurrent edit");
        Reject(() => edit.Apply(() => { }), "one edit");
        const string line = "EDIT-RECEIPT:title-v1|desktop-v1:2|System.Windows.Forms.Button, Text: Source Forms";
        FormsBehavior("first", line);
        FormsBehavior("resource", line.Replace("title-v1", "title-v2"));
        FormsBehavior("shared", line.Replace("desktop-v1", "desktop-v2"));
        FormsBehavior("framework", line.Replace("Text:", "Label:"));
        foreach (string phase in new[] { "resource", "shared", "framework" }) Reject(() => FormsBehavior(phase, line));
        Reject(() => FormsBehavior("first", line.Replace(":2", ":1")));
        string seed = Fresh(Combine(root, "seed")), receipt = Combine(seed, "receipts.json");
        Step[] steps = [new("sync", 0, 1), new("build", 0, 1), new("sync-check", 0, 1), new("app", 0, 1), new("copied-app", 0, 1)];
        Write(receipt, steps);
        Reject(() => CheckSeed(seed, true), "missing-product");
        Write(receipt, steps.Append(new("missing-product", 1, 1)));
        const string app = """{"mnemonic":"MSBuildGraph","targetLabel":"//:graph"}""";
        const string framework = """{"mnemonic":"MSBuildGraph","targetLabel":"@@wpf_graph+//:graph"}""";
        Put(Combine(seed, "sync.execution.json"), framework);
        string trace = Put(Combine(seed, "build.execution.json"), app);
        CheckSeed(seed, true);
        Put(trace, app.Replace("{", "{\"cacheHit\":true,"));
        Reject(() => CheckSeed(seed, true), "uncached");
        var baseline = new Map { ["app"] = "1", ["logic"] = "1", ["wpf"] = "1", ["baml"] = "1" };
        var appOnly = new Stats(1, 0, new Map { ["app"] = "built" });
        var both = Summary(Put(trace, app + framework));
        CheckPhase("framework", both, new Map(baseline) { ["wpf"] = "2" }, baseline);
        CheckPhase("warm", new(0, 0, []), baseline, baseline);
        CheckPhase("xaml", appOnly, new Map(baseline) { ["baml"] = "2", ["app"] = "2" }, baseline);
        CheckPhase("recovery", new(3, 3, new Map { ["framework"] = "hit", ["app"] = "hit" }), baseline, baseline);
        Reject(() => CheckPhase("warm", appOnly, baseline, baseline), "Warm");
        Reject(() => CheckPhase("xaml", both, baseline, baseline), "scope");
        Reject(() => CheckPhase("xaml", appOnly, new Map(baseline) { ["baml"] = "2" }, baseline), "app");
        Reject(() => CheckPhase("xaml", appOnly, new Map(baseline) { ["app"] = "2" }, baseline), "xaml");
        Reject(() => CheckPhase("framework", both, baseline, baseline), "Unchanged");
        Reject(() => CheckPhase("recovery", both, baseline, baseline), "scope");
        Reject(() => CheckPhase("xaml-revert", new(2, 1, new Map { ["app"] = "hit" }), baseline, baseline), "hit cache");
        Reject(() => CheckPhase("shared-revert", new(1, 1, new Map { ["app"] = "hit" }), new Map(baseline) { ["logic"] = "2" }, baseline), "baseline");
        string? sdk = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_ROOT", null);
            Reject(() => CheckProducer(root, root, "first"), "DOTNET_ROOT");
        }
        finally { Environment.SetEnvironmentVariable("DOTNET_ROOT", sdk); }
    }
}
