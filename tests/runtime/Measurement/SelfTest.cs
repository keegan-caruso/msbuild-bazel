using System.Net;
using System.Net.Sockets;

internal static partial class Measurement
{
    static void Reject(Action operation)
    {
        try { operation(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Invalid input was accepted");
    }
    static void SelfTest()
    {
        JsonNode Result(bool remote = false, bool local = false, string status = "PASSED") =>
            Node(new { testResult = new { status, cachedLocally = local, executionInfo = new { cachedRemotely = remote } } });
        Check(Counts([Result(), Result(true), Result(local: true)], "yes", false) == (1, 1, 1), "Mixed cache counts");
        Check(Counts([Result(true)], "yes", true).Executed == 0, "Remote test count");
        foreach (var r in new[] { Result(true), Result(local: true) }) Reject(() => Counts([r], "no", false));
        foreach (var r in new[] { Result(), Result(local: true), Result(true, status: "FAILED") }) Reject(() => Counts([r], "yes", true));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = "http://" + listener.LocalEndpoint;
        foreach (var status in new[] { 404, 503 })
        {
            var server = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Reply\r\nContent-Length: 0\r\n\r\n"));
            });
            if (status == 404) Preflight(url);
            else Reject(() => Preflight(url));
            server.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
        listener.Stop();
        Reject(() => Preflight(url));
        var mutation = Node(new { implementation = "I.cs", reference = "R.cs", bodyAnchor = "return 1;", implementationAnchor = "class C {", referenceAnchor = "class C {" }).AsObject();
        Dictionary<string, byte[]> originals = new() { ["I.cs"] = "class C { int F(){return 1;} }"u8.ToArray(), ["R.cs"] = "class C { }"u8.ToArray() };
        Check(EditedSources(originals, mutation, "body", "token").Keys.Single() == "I.cs", "Body edit");
        var api = EditedSources(originals, mutation, "api", "token");
        foreach (var key in originals.Keys)
            Check(!api[key].SequenceEqual(originals[key]) && api[key].SequenceEqual(EditedSources(originals, mutation, "api", "token")[key]) &&
                !api[key].SequenceEqual(EditedSources(originals, mutation, "api", "other")[key]), "API edit");
        var raw = Node(new { @case = "body", contractSha256 = "contract", editToken = "same", sourceEdits = new { source = "edit" },
            signatures = new { suite = "cases" }, outcomes = new { passed = 1 }, executedTests = 9, commandSeconds = 10,
            files = new Dictionary<string, object> { ["Output.dll"] = new { sha256 = "bytes", mode = 420 } } }).AsObject();
        var graph = raw.DeepClone().AsObject();
        graph["remoteTestHits"] = 0;
        graph["localTestHits"] = 0;
        graph["files"]!["Output.dll"]!["mode"] = 365;
        Check((int)Compare(raw, graph)["compiledFiles"]! == 1, "Compiled files");
        foreach (var key in new[] { "sourceEdits", "files", "localTestHits", "mode" })
        {
            var changed = graph.DeepClone().AsObject();
            if (key == "mode") changed["files"]!["Output.dll"]!["mode"] = 292;
            else if (key == "localTestHits") changed[key] = 1;
            else changed[key] = new JsonObject();
            Reject(() => Compare(raw, changed));
        }
        const string method = Frozen + "FrozenFromKnownValuesTests.FrozenDictionary_Int32String";
        var signature = Signature([(method + "(a)", "passed"), (method + "(b)", "passed")]);
        Check(signature == Signature([(method + "(x)", "passed"), (method + "(x)", "passed")]) &&
            signature != Signature([(method, "passed")]) && signature != Signature([(method, "failed"), (method, "failed")]) &&
            Normalize("Other(1)") != Normalize("Other(2)"), "Case parity");
        var tmp = Directory.CreateTempSubdirectory();
        try
        {
            var root = tmp.FullName;
            string[] inputs = ["src/Code.cs", ".nuget/keep", ".qualification/Raw.dll"];
            string[] outputs = ["artifacts/obj/old", "artifacts/bin/Extra.dll", "artifacts/restore/project.assets.json"];
            foreach (var path in inputs.Concat(outputs))
            {
                Directory.CreateDirectory(GetDirectoryName(Combine(root, path))!);
                File.WriteAllText(Combine(root, path), path);
            }
            var contract = JsonNode.Parse("""
                {"SharedInputs":[],"Restore":{"Inputs":[],"Outputs":["artifacts/restore/project.assets.json"]},
                 "Projects":{"P":{"Inputs":[],"Configurations":[{"Inputs":["src/Code.cs"],"OutputDirectories":["artifacts/obj"],"OutputFiles":["artifacts/bin/Extra.dll"]}]}}}
                """)!.AsObject();
            var dirs = contract["Projects"]!["P"]!["Configurations"]![0]!["OutputDirectories"]!.AsArray();
            foreach (var bad in new[] { "src", ".nuget", "../outside" })
            {
                dirs.Add(bad);
                Reject(() => Clean(root, contract));
                Check(outputs.All(f => File.Exists(Combine(root, f))), "Partial cleanup");
                dirs.RemoveAt(1);
            }
            Clean(root, contract);
            Check(inputs.All(f => File.Exists(Combine(root, f))) && outputs.All(f => !File.Exists(Combine(root, f))), "Cleanup");
            var trace = Combine(root, "actions");
            File.WriteAllText(trace, """{"mnemonic":"Compile"}{"mnemonic":"Graph","cacheHit":true,"listedOutputs":["graph.graph"]}""");
            Check(Hit(GraphActions(trace, "Graph").Single()), "Execution log filter");
            Write(Combine(root, "runtime-proof.json"), new { entry = "testhost" });
            using (var zip = ZipFile.Open(Combine(root, "outputs.zip"), ZipArchiveMode.Create))
                zip.CreateEntryFromFile(Combine(root, "runtime-proof.json"), "runtime-proof.json");
            Check(Proofs(root).Length == 1, "Duplicate observations");
            Write(Combine(root, "runtime-proof.json"), new { entry = "other" });
            Reject(() => Proofs(root));
        }
        finally { tmp.Delete(true); }
        Console.WriteLine("Runtime measurement checks passed.");
    }
}
