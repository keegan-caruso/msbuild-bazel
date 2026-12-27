internal static partial class Desktop
{
    record Counts(int Total, int Succeeded, int Skipped, int Failed, int Unrun);
    record Suite(string Product, string Source, string[] Managed, Map Owners, Dictionary<string, Asset> Replacements, Counts? Baseline = null);
    record Loaded(string Path, string Source, string Sha256);
    sealed class Run
    {
        public string Status { get; set; } = "unrun";
        public string? TestSha256 { get; set; }
        public double? Seconds { get; set; }
        public int? ExitCode { get; set; }
        public Counts? Counts { get; set; }
        public Dictionary<string, Loaded>? Loaded { get; set; }
        public string? Error { get; set; }
    }

    const string Primitives = "System.Windows.Forms.Primitives", Core = "System.Private.Windows.Core";
    static IEnumerable<Suite> Suites(string upstream, string output, bool wpf)
    {
        if (wpf)
        {
            string[] common = ["DirectWriteForwarder", "PresentationCore", "System.Windows.Primitives", "System.Xaml", "WindowsBase"];
            var contract = Read<WpfContract>(Combine(Packs, "wpf.json"));
            var manifest = Read<Dictionary<string, Owner>>(Combine(output, "wpf_packs.manifest.json"));
            yield return WpfSuite(upstream, output, contract, manifest, "System.Xaml", ["System.Xaml"], new(2394, 2394, 0, 0, 0));
            yield return WpfSuite(upstream, output, contract, manifest, "WindowsBase", [.. common, "PresentationFramework", "UIAutomationTypes"], new(21016, 21014, 2, 0, 0));
            yield return WpfSuite(upstream, output, contract, manifest, "PresentationCore", [.. common, "PresentationFramework-SystemDrawing"]);
            yield break;
        }
        var targets = VerifiedRuntime(output);
        string pack = Combine(output, "forms_packs.runtime", Lib);
        foreach (string product in new[] { Primitives, Core })
        {
            string[] names = product == Core ? [Core] :
                [Primitives, Core, "Accessibility", "System.Drawing.Common", "System.Private.Windows.GdiPlus", "System.Windows.Forms"];
            string source = Combine(upstream, product + ".Tests/Release/net11.0-windows7.0");
            var owners = names.ToDictionary(n => n + ".dll", n => Combine(upstream, n, "Release/net11.0", n + ".dll"));
            var replacements = targets.Where(p => owners.ContainsKey(p.Key) || p.Key.Contains('/') && File.Exists(Combine(source, p.Key)))
                .ToDictionary(p => p.Key, p => new Asset(Combine(pack, p.Key), p.Value));
            yield return new(product, source, names, owners, replacements, product == Primitives ? new(1345, 1323, 22, 0, 0) : null);
        }
    }

    static Suite WpfSuite(string upstream, string output, WpfContract contract, Dictionary<string, Owner> manifest, string product, string[] names, Counts? baseline = null)
    {
        string pack = Combine(output, "wpf_packs.runtime");
        VerifyList(pack, false, manifest.Keys.Where(k => k.StartsWith(Rid, StringComparison.Ordinal)), false);
        string source = Combine(upstream, product + ".Tests/x64/Release", product == "System.Xaml" ? "net11.0" : "net11.0-windows");
        string graph = Combine(output, "graph.graph/workspace/artifacts/bin");
        var owners = new Map();
        var replacements = new Dictionary<string, Asset>();
        void Add(string name, string[] paths)
        {
            string key = (contract.Native.ContainsKey(name) ? Native : Lib) + name;
            Require(manifest.TryGetValue(key, out var owner) && owner.Paths.SequenceEqual(paths) && !contract.ExcludedCycles.ContainsKey(owner.Sha256),
                "Unexpected WPF pack owner: " + key);
            Require(paths.All(p => Hash(Combine(graph, p)) == owner!.Sha256), "WPF owner differs from graph: " + key);
            owners.Add(name, Combine(upstream, paths[0]));
            replacements.Add(name, new(Combine(pack, key), owner!.Sha256));
        }
        foreach (string name in names)
        {
            string prefix = name + "/x64/Release/net11.0/";
            Add(name + ".dll", [prefix + name + ".dll"]);
            if (contract.Satellites.Contains(name))
                foreach (string culture in contract.Cultures)
                {
                    string file = $"{culture}/{name}.resources.dll";
                    Add(file, [prefix + file]);
                }
        }
        foreach (var (file, paths) in contract.Native)
            if (file != "Ijwhost.dll" || names.Contains("DirectWriteForwarder")) Add(file, paths);
        return new(product, source, names, owners, replacements, baseline);
    }

    static Counts ParseCounts(string text, string suite)
    {
        text = Regex.Replace(text.ReplaceLineEndings("\n"), @"\x1b\[[0-9;]*m", "");
        string Extract(string pattern) => Regex.Matches(text, pattern, RegexOptions.Multiline).Single().Groups[1].Value;
        Require(Slash(Extract(@"^Test run summary: (.*)$")).EndsWith("/" + suite + ".dll (net11.0|x64)", StringComparison.Ordinal),
            "Unexpected test summary for " + suite);
        int Count(string name) => int.Parse(Extract(@"^\s*" + name + @":\s*(\d+)\s*$"));
        int total = Count("total"), succeeded = Count("succeeded"), failed = Count("failed"), skipped = Count("skipped");
        int unrun = checked(total - succeeded - failed - skipped);
        Require(unrun >= 0, "Inconsistent test totals");
        return new(total, succeeded, skipped, failed, unrun);
    }

    static Map StageSuite(Suite task, string work, bool graph)
    {
        CopyTree(task.Source, work);
        foreach (var (name, file) in task.Owners)
            Require(Hash(Combine(work, name)) == Hash(file), "Wrong upstream product: " + name);
        if (graph)
            foreach (var (name, asset) in task.Replacements)
            {
                string path = Combine(work, name);
                File.Copy(asset.Path, path, true);
                Require(Hash(path) == asset.Sha256, "Changed pack member: " + name);
            }
        return task.Managed.Select(n => n + ".dll").ToDictionary(name => name, name => graph ? task.Replacements[name].Path : task.Owners[name]);
    }

    static Dictionary<string, Loaded> Probe(string product, string work, Map files, IEnumerable<string> paths)
    {
        var records = new Dictionary<string, Loaded>();
        foreach (string path in paths)
        {
            string name = GetFileName(path);
            Require(files.TryGetValue(name, out var source) && Same(path, Combine(work, name)) && Hash(path) == Hash(source),
                "Unexpected loaded product: " + path);
            records[name] = new(path, source!, Hash(path));
        }
        Require(records.ContainsKey(product + ".dll"), "No load recorded for " + product);
        return records;
    }

    static void RunSuites(IEnumerable<Suite> suites, string dotnet, string hook, string output, Func<ProcessStartInfo, int, Result>? execute = null)
    {
        var tasks = suites.ToList();
        Require(tasks.Count > 0, "Expected at least one desktop test suite");
        Fresh(output);
        var results = new Dictionary<string, Run>();
        foreach (var task in tasks)
        foreach (string mode in new[] { "control", "graph" })
        {
            string name = task.Product + ".Tests", key = name + "." + mode, work = Combine(output, key);
            var control = results.GetValueOrDefault(name + ".control");
            var run = results[key] = new();
            if (control != null && control.Loaded == null)
            {
                run.Status = "skipped";
                run.Error = "Skipped because control did not complete";
            }
            else try
            {
                var files = StageSuite(task, work, control != null);
                string probe = Combine(output, key + ".loaded");
                string assembly = name + ".dll";
                run.Status = "incomplete";
                run.TestSha256 = Hash(Combine(work, assembly));
                Require(control == null || control.TestSha256 == run.TestSha256, "Test assembly differs from control");
                var command = Command(work, dotnet, assembly);
                command.Environment["DOTNET_STARTUP_HOOKS"] = hook;
                command.Environment["DESKTOP_PRODUCT"] = string.Join(';', task.Managed);
                command.Environment["DESKTOP_PROBE"] = probe;
                command.Environment["DOTNET_ROOT"] = Parent(dotnet);
                var result = (execute ?? Execute)(command, 600);
                File.WriteAllText(Combine(output, key + ".log"), result.Text);
                run.Seconds = result.Seconds;
                run.ExitCode = result.ExitCode;
                run.Counts = ParseCounts(result.Text, name);
                run.Loaded = Probe(task.Product, work, files, File.ReadLines(probe));
                Require(control == null || control.Loaded!.Keys.ToHashSet().SetEquals(run.Loaded.Keys), "Loaded products differ from control");
                run.Status = "failed";
                Require(result.ExitCode == 0 && run.Counts is { Succeeded: > 0, Failed: 0, Unrun: 0 }
                    && (task.Baseline == null || task.Baseline == run.Counts) && (control == null || control.Counts == run.Counts),
                    "Failed, incomplete or changed test counts");
                run.Status = "passed";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                run.Error = ex.Message;
            }
            if (execute == null) Console.WriteLine($"{key} {run.Status} {run.Counts} {run.Error}");
            Write(Combine(output, "results.json"), results);
        }
        Require(results.Values.All(v => v.Status == "passed"), "Desktop test comparison failed");
    }
}
