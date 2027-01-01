internal static partial class Desktop
{
    record Stats(int Spawns, int Hits, Map Graphs);
    record Edit(string Name, string Path, string Before, string After)
    {
        public void Apply(Action run)
        {
            var original = File.ReadAllBytes(Path);
            var anchor = Encoding.UTF8.GetBytes(Before);
            int start = original.AsSpan().IndexOf(anchor);
            Require(start >= 0 && original.AsSpan(start + 1).IndexOf(anchor) < 0, "Expected one edit site: " + Path);
            byte[] changed = [.. original[..start], .. Encoding.UTF8.GetBytes(After), .. original[(start + anchor.Length)..]];
            try
            {
                File.WriteAllBytes(Path, changed);
                run();
            }
            finally
            {
                Require(File.ReadAllBytes(Path).SequenceEqual(changed), "Refusing to overwrite a concurrent edit: " + Path);
                File.WriteAllBytes(Path, original);
            }
        }
    }

    static Stats Summary(string trace)
    {
        int spawns = 0, hits = 0;
        var graphs = new Map();
        foreach (var action in ExecutionLogs.ExecutionLog(trace, [], ["mnemonic", "targetLabel", "cacheHit"]))
        {
            spawns++;
            bool hit = (bool?)action["cacheHit"] == true;
            if (hit) hits++;
            if ((string?)action["mnemonic"] != "MSBuildGraph") continue;
            string target = (string)action["targetLabel"]!;
            string role = target.Contains("winforms_live") || target.Contains("wpf_graph") ? "framework" : "app";
            Require(graphs.TryAdd(role, hit ? "hit" : "built"), "Multiple graph actions for " + role);
        }
        return new(spawns, hits, graphs);
    }

    static void CheckPhase(string phase, Stats stats, Map hashes, Map baseline)
    {
        bool revert = phase.EndsWith("-revert", StringComparison.Ordinal) || phase == "recovery";
        bool both = phase is "framework" or "framework-revert" or "recovery";
        string expected = revert ? "hit" : "built";
        if (phase == "warm") Require(stats.Spawns == 0, "Warm build spawned work");
        else Require(stats.Graphs.Count == (both ? 2 : 1) && stats.Graphs.GetValueOrDefault("app") == expected
            && (!both || stats.Graphs.GetValueOrDefault("framework") == expected), $"Unexpected graph scope during {phase}: {Encode(stats)}");
        if (revert) Require(stats.Hits == stats.Spawns, "Expected all actions to hit cache during " + phase);
        if (phase is "first" or "warm" || revert)
        {
            Require(hashes.ToHashSet().SetEquals(baseline), "Output hashes differ from baseline after " + phase);
            return;
        }
        string framework = baseline.ContainsKey("wpf") ? "wpf" : "forms";
        string key = phase switch { "resource" => "app", "xaml" => "baml", "shared" => "logic", "framework" => framework, _ => throw new ArgumentException(phase) };
        Require(hashes[key] != baseline[key], "Unchanged output for " + phase);
        if (phase != "framework") Require(hashes[framework] == baseline[framework], "Consumer edit changed framework output");
        if (phase == "xaml") Require(hashes["app"] != baseline["app"], "Unchanged app after XAML edit");
    }

    static string FormsBehavior(string phase, string text)
    {
        string line = Lines(text).Single(l => l.StartsWith("EDIT-RECEIPT:", StringComparison.Ordinal));
        string title = phase == "resource" ? "title-v2" : "title-v1";
        string message = phase == "shared" ? "desktop-v2" : "desktop-v1";
        string label = phase == "framework" ? "Label" : "Text";
        Require(line.StartsWith($"EDIT-RECEIPT:{title}|{message}:2|", StringComparison.Ordinal)
            && line.EndsWith($", {label}: Source Forms", StringComparison.Ordinal), "Unexpected edit behavior: " + line);
        return line;
    }

    static void CheckSeed(string app, bool wpf)
    {
        var exits = Read<Step[]>(Combine(app, "receipts.json")).ToDictionary(s => s.Name, s => s.ExitCode);
        Require(exits.GetValueOrDefault("missing-product") != 0 &&
            new[] { "sync", "build", "sync-check", wpf ? "app" : "consumer", "copied-app" }.All(k => exits.GetValueOrDefault(k, -1) == 0),
            "Expected successful consumer and missing-product control");
        foreach (var (name, role) in new[] { ("sync", "framework"), ("build", "app") })
        {
            var stats = Summary(Combine(app, name + ".execution.json"));
            Require(stats.Graphs.Count == 1 && stats.Graphs.GetValueOrDefault(role) == "built", $"Expected an uncached {role} graph");
        }
    }

    static void PrepareEdits(string producer, string app)
    {
        PrepareDirect(producer, app);
        string mappings = Combine(app, "mappings.json");
        var config = Read<JsonObject>(mappings);
        config["projectDefaults"]!.AsObject().Remove("outputFiles");
        config["projects"] = new JsonObject { ["Consumer.csproj"] = new JsonObject { ["outputFiles"] = new JsonArray(Output) } };
        Write(mappings, config);
        Logic(Fixture, app);
        string file = Combine(app, "Consumer.csproj");
        var project = XElement.Load(file);
        project.Element("PropertyGroup")!.Add(new XElement("DefineConstants", "$(DefineConstants);WINFORMS_EDITS"));
        project.Add(XElement.Parse("""<ItemGroup><Compile Remove="Logic/**/*.cs"/><ProjectReference Include="Logic/Logic.csproj"/></ItemGroup>"""));
        File.WriteAllText(file, project + "\n");
        File.WriteAllText(Combine(app, "Resources.resx"), """<root><data name="Caption" xml:space="preserve"><value>title-v1</value></data></root>""");
    }

    static void CheckProducer(string producer, string work, string phase)
    {
        string parent = Parent(producer);
        string rc = Combine(parent, "rc");
        string? dotnet = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        Require(!string.IsNullOrWhiteSpace(dotnet), "Set DOTNET_ROOT to the 11.0.101 SDK root");
        string sync = Combine(parent, "sync-bin/ProjectSync.dll");
        if (!File.Exists(sync)) sync = Combine(Root, "tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll");
        var command = Command(producer, Combine(dotnet!, "dotnet.exe"), sync, producer, Combine(rc, "sdk", SdkRc), "driver/Runtime.proj",
            "--package-build", "--inputs", Combine(parent, "inputs.json"), "--runfiles", Combine(producer, "inputs"), "--mappings", "map.json", "--check");
        var env = command.Environment;
        env["DOTNET_ROOT"] = rc;
        env["PATH"] = rc + PathSeparator + env["PATH"];
        env["MSBuildEnableWorkloadResolver"] = "false";
        env["MSBUILDDISABLENODEREUSE"] = "1";
        env["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false";
        env.Remove("VCTargetsPath");
        foreach (string key in new[] { "NUGET_PACKAGES", "NUGET_HTTP_CACHE_PATH", "NUGET_PLUGINS_CACHE_PATH", "DOTNET_CLI_HOME" })
            env[key] = Combine(parent, "sync", key);
        var result = Execute(command, 2400);
        File.WriteAllText(Combine(work, phase + "-producer-check.log"), result.Text);
        Console.WriteLine($"producer-check {phase} {result.ExitCode} {result.Seconds}");
        Require(result.ExitCode == 0, "Producer Sync failed: " + phase);
    }

    static void Measure(string producer, string work, bool wpf)
    {
        string seed = Combine(work, "app"), cache = Combine(work, "cache");
        if (!wpf)
        {
            Fresh(work);
            Fresh(cache);
            PrepareDirect(producer, seed);
            RunConsumer(seed, null, trace: true, cache: cache);
        }
        CheckSeed(seed, wpf);
        if (!wpf)
        {
            string app = Combine(work, "edits");
            PrepareEdits(producer, app);
            Matrix(producer, work, app, false);
            return;
        }
        CheckProducer(producer, work, "first");
        const string pixel = "pixel = Convert.ToHexString(pixel)";
        var peer = new Edit("peer", Combine(seed, "WpfApp/Program.cs"), pixel,
            "peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(window.Counter).GetClassName(), " + pixel);
        peer.Apply(() => Matrix(producer, work, seed, true));
        CheckProducer(producer, work, "recovery");
    }

    static void Matrix(string producer, string work, string app, bool wpf)
    {
        var flags = Flags(Combine(work, "cache"), wpf ? Parent(producer) : null);
        string[] targets = wpf ? WpfTargets : [.. FormsTargets, "//:manifest.json"];
        var report = new Dictionary<string, object>();
        Map? baseline = null;
        void Phase(Workspace ws, string name)
        {
            ws.Bazel(name, ["build", .. targets], true);
            double buildSeconds = ws.Seconds;
            var stats = Summary(Combine(work, name + ".execution.json"));
            string output = ws.Bin(name + "-bin");
            var products = VerifyBuild(output, wpf);
            var hashes = new Map
            {
                ["app"] = Hash(Combine(products.Directory, wpf ? "WpfApp.dll" : "Consumer.dll")),
                ["logic"] = Hash(Combine(products.Directory, "Logic.dll")),
                [wpf ? "wpf" : "forms"] = Hash(Combine(products.Directory, wpf ? "PresentationFramework.dll" : "System.Windows.Forms.dll"))
            };
            if (wpf) hashes.Add("baml", Hash(Combine(output, "graph.graph/intermediates", Baml)));
            string text = ws.Bazel(name + "-app", ["run", "//:app"]);
            double launchSeconds = ws.Seconds;
            var receipt = Launch(text, products, name);
            object behavior = wpf ? receipt["controls"]! : FormsBehavior(name, text);
            ws.Bazel(name + "-check", ["run", "//:sync", "--", "--check"]);
            report[name] = new { stats.Spawns, stats.Hits, stats.Graphs, buildSeconds, launchSeconds, syncSeconds = ws.Seconds, hashes, behavior };
            Write(Combine(work, "measurements.json"), report);
            Console.WriteLine($"{name} {buildSeconds} {Encode(stats)} {behavior}");
            CheckPhase(name, stats, hashes, baseline ??= hashes);
        }

        const string button = "src/System.Windows.Forms/System/Windows/Forms/Controls/Buttons/Button.cs";
        const string peer = "src/Microsoft.DotNet.Wpf/src/PresentationFramework/System/Windows/Automation/Peers/ButtonAutomationPeer.cs";
        Edit[] edits =
        [
            wpf ? new("xaml", Combine(app, "WpfApp/MainWindow.xaml"), "#FF2060A0", "#FF402080")
                : new("resource", Combine(app, "Resources.resx"), "title-v1", "title-v2"),
            new("shared", Combine(app, "Logic/Message.cs"), "desktop-v1", "desktop-v2"),
            wpf ? new("framework", Combine(producer, peer), "return \"Button\";", "return \"EditedButton\";")
                : new("framework", Combine(producer, button), "{base.ToString()}, Text: {Text}", "{base.ToString()}, Label: {Text}")
        ];
        using (var ws = new Workspace(app, Combine(work, wpf ? "o" : "b"), flags, work))
        {
            if (!wpf)
            {
                ws.Bazel("sync", ["run", "//:sync"]);
                DeclareApp(app, false);
            }
            Phase(ws, "first");
            Phase(ws, "warm");
            foreach (var edit in edits)
            {
                edit.Apply(() =>
                {
                    Phase(ws, edit.Name);
                    if (edit.Name != "framework") return;
                    if (wpf) CheckProducer(producer, work, "framework");
                    else ws.Bazel("producer-check", ["run", "//:sync", "--", "--check"], producer: producer);
                });
                Phase(ws, edit.Name + "-revert");
            }
        }
        string fresh = Combine(work, "fresh");
        Require(!Exists(fresh), "Recovery requires a fresh output base");
        using var recovery = new Workspace(app, fresh, flags, work);
        Phase(recovery, "recovery");
    }
}
