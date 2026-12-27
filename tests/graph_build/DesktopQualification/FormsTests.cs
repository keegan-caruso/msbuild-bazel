internal static partial class Desktop
{
    static void TestFormsPack(string root, Selection request, Contract contract)
    {
        string output = Parent(request.Contract);
        foreach (bool targeting in new[] { true, false })
        {
            string pack = Combine(output, targeting ? "forms_packs.ref" : "forms_packs.runtime");
            string prefix = targeting ? Ref : Lib, xml = targeting ? "data/FrameworkList.xml" : "data/RuntimeList.xml";
            var list = new XElement("FileList");
            foreach (string name in (targeting ? contract.References : contract.Runtime).Keys.Where(n => n != "source.assets.json"))
            {
                Copy(Combine(request.Root, targeting ? "ref" : "runtime", name), Combine(pack, prefix + name));
                var file = new XElement("File", new XAttribute("Path", prefix + name), new XAttribute("AssemblyName", GetFileNameWithoutExtension(name)),
                    new XAttribute("Type", name.Contains('/') ? "Resources" : "Managed"));
                if (name.Contains('/')) file.SetAttributeValue("Culture", name.Split('/')[0]);
                list.Add(file);
            }
            list.Save(Target(Combine(pack, xml)));
        }
        var records = VerifiedRuntime(output);
        Require(records.Count == 74, "Expected 74 runtime DLLs");
        var rows = new Map(StringComparer.OrdinalIgnoreCase);
        var owners = Owners(true);
        foreach (var (path, sha) in records)
        {
            string name = GetFileNameWithoutExtension(path).Replace(".resources", "");
            string owner = owners.GetValueOrDefault(name, "ScratchProject");
            rows.Add($"artifacts/bin/{owner}/Release/net11.0/" + (owner == "ScratchProject" ? "win-x64/" : "") + path, sha);
        }
        var groups = JsonSerializer.SerializeToNode(CompareForms(rows, output))!["groups"]!;
        Require(groups["source"]!.AsArray().Count == 13 && groups["packages"]!.AsArray().Count == 9 && groups["satellites"]!.AsArray().Count == 52,
            "Unexpected ownership counts");
        rows.Add("artifacts/bin/System.Windows.Forms/native/other.dll", "tamper");
        Reject(() => CompareForms(rows, output), "native");
        rows.Remove(rows.Keys.First());
        Reject(() => CompareForms(rows, output), "Missing control");
        Put(Combine(root, Primitives + ".Tests/Release/net11.0-windows7.0/de/System.Windows.Forms.resources.dll"), "control");
        var suites = Suites(root, output, false).ToArray();
        Require(suites is [{ Owners.Count: 6, Replacements.Count: 7, Baseline.Succeeded: 1323 }, { Replacements.Count: 1, Baseline: null }] &&
            suites[0].Replacements.ContainsKey("de/System.Windows.Forms.resources.dll") && suites[1].Replacements.ContainsKey(Core + ".dll"), "Incorrect suite closure");
        string extra = Put(Combine(output, "forms_packs.runtime/other.dll"), "extra");
        Reject(() => VerifiedRuntime(output), "inventory");
        File.Delete(extra);
        string metadata = Combine(output, "forms_packs.runtime/data/RuntimeList.xml");
        string original = File.ReadAllText(metadata);
        Put(metadata, original.Replace("Type=\"Managed\"", "Type=\"Native\""));
        Reject(() => VerifiedRuntime(output), "file role");
        Put(metadata, "<FileList/>");
        Reject(() => VerifiedRuntime(output), "file list");
        Put(metadata, original);
        Put(Combine(output, "forms_packs.runtime", Lib, "System.Windows.Forms.dll"), "tamper");
        Reject(() => VerifiedRuntime(output), "digest");
    }

    static JsonObject FormsReceipt(Manifest manifest, string root) => JsonSerializer.SerializeToNode(new
    {
        directory = root, dotnet = Host, manifest.SourceCommit,
        assemblies = manifest.Assemblies.ToDictionary(p => p.Key, p => new { path = Combine(root, p.Key + ".dll"), p.Value.Runtime.Sha256 }),
        controls = new { apartment = "STA", form = true, button = true, clicks = 2 }
    }, Json)!.AsObject();
    static string FormsText(JsonObject receipt) => "SOURCE-RECEIPT:" + receipt.ToJsonString() + "\nWINFORMS-SOURCE:STA:2\n";

    static void TestForms(string root, Selection request, string selector)
    {
        string producer = Fresh(Combine(root, "forms-producer"));
        string build = Put(Combine(producer, "BUILD.bazel"), "# producer\n");
        Write(Combine(producer, "global.json"), new { sdk = new { version = "11.0.999" } });
        string direct = Combine(root, "direct");
        PrepareDirect(producer, direct);
        string declaration = File.ReadAllText(Combine(direct, "BUILD.bazel"));
        Require(Sdk(direct) == "11.0.999" && declaration.Contains("winforms_products_tool(") && declaration.Contains("winforms_products(")
            && declaration.Contains("@winforms_live//:forms_workspace") && declaration.Contains("winforms_packs(") && !declaration.Contains("py_binary"),
            "Direct consumer must use declared source products");
        var project = XElement.Load(Combine(direct, "Consumer.csproj"));
        Require(project.Descendants("Reference").Where(e => (bool)e.Element("Private")!).Select(e => (string)e.Attribute("Include")!)
            .SequenceEqual(["Microsoft.VisualBasic", "System.Drawing"]), "Incorrect facade selection");
        string exports = File.ReadAllText(build);
        PrepareDirect(producer, Combine(root, "again"));
        Require(File.ReadAllText(build) == exports, "Duplicate producer exports");
        Put(build, "filegroup(name=\"forms_workspace\")");
        Reject(() => PrepareDirect(producer, Combine(root, "partial")), "Incomplete");
        Put(Combine(producer, ".git"), "gitdir: fixture");
        Reject(() => PrepareDirect(producer, Combine(root, "checkout")), "Git checkout");
        string products = Combine(root, "products"), file = Combine(products, "manifest.json");
        var manifest = Read<Manifest>(file);
        string app = Combine(root, "snapshot");
        PrepareSnapshot(manifest, products, app, false, false);
        var snapshot = XElement.Load(Combine(app, "Consumer.csproj"));
        Require(!snapshot.Descendants("FrameworkReference").Any() && !snapshot.Descendants("UseWindowsForms").Any() &&
            snapshot.Descendants("HintPath").All(e => e.Value.StartsWith("source/ref/", StringComparison.Ordinal)), "Unexpected desktop reference");
        Require(File.ReadAllText(Combine(app, "Directory.Build.targets")).Contains("/source/ref/"), "Incorrect compiler selection");
        Reject(() => PrepareSnapshot(manifest, products, app, false, false), "exists");
        string name = "System.Windows.Forms";
        var pair = manifest.Assemblies[name];
        string runtime = Combine(app, "assets/runtime");
        var staged = new Products(runtime, null, manifest);
        VerifyOutput(staged);
        Require(Hash(Combine(app, "assets/ref", name + ".dll")) == pair.Reference.Sha256 && Hash(Combine(runtime, name + ".dll")) != pair.Reference.Sha256,
            "Runtime must not replace reference");
        var receipt = FormsReceipt(manifest, runtime);
        Launch(FormsText(receipt), staged);
        Reject(() => Launch("WINFORMS-SOURCE:STA:2", staged));
        foreach (string key in new[] { "path", "sha256" })
        {
            var invalid = receipt.DeepClone().AsObject();
            invalid["assemblies"]![name]![key] = "wrong";
            Reject(() => Launch(FormsText(invalid), staged));
        }
        receipt["controls"]!["clicks"] = 1;
        Reject(() => Launch(FormsText(receipt), staged), "receipt");
        string readOnly = Combine(runtime, name + ".dll");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        try { TestCopies(root, staged); }
        finally { File.SetAttributes(readOnly, FileAttributes.Normal); }

        string lines = string.Join('\n', manifest.Assemblies.Select(p => $"/w/assets/ref/{p.Key}.dll|{p.Value.Reference.Sha256}"));
        string inventory = Put(Combine(root, "inventory.txt"), lines);
        string output = InvokeHost(root, null, typeof(Desktop).Assembly.Location, "winforms-source", "verify-references", file, inventory);
        Require(output.Contains("Compiler references match"), "Compiler inventory CLI failed");
        foreach (string invalid in new[] { "", lines + "\n" + lines, lines.Replace("/assets/", "/sdk/"), lines.Replace(pair.Reference.Sha256, "bad"), "malformed" })
            Reject(() => VerifyFormsReferences(Put(inventory, invalid), manifest), "Compiler");
        TestLayouts(root, selector, products, manifest);

        Reject(() => Validate(manifest with { SourceCommit = "short" }, products), "schema");
        Reject(() => Validate(manifest with { SchemaVersion = 2 }, products), "schema");
        var json = Read<JsonObject>(file);
        json["extra"] = true;
        Reject(() => Read<Manifest>(Put(Combine(root, "extra.json"), json.ToJsonString())), "extra");
        manifest.Assemblies.Remove(name);
        Reject(() => Validate(manifest, products), "required");
        manifest.Assemblies.Add(name, pair);
        string lower = name.ToLowerInvariant();
        string path = lower + ".dll";
        Copy(Combine(products, pair.Runtime.Path), Combine(products, path));
        var duplicate = pair.Runtime with { Path = path };
        manifest.Assemblies.Add(lower, new(duplicate, duplicate));
        Reject(() => Validate(manifest, products), "Duplicate");
        manifest.Assemblies.Remove(lower);
        foreach (var asset in new[] { pair.Reference with { Sha256 = "bad" }, pair.Reference with { Path = "Different.dll" },
            pair.Reference with { Path = "../System.Windows.Forms.dll" }, pair.Reference with { Path = "C:/System.Windows.Forms.dll" } })
        {
            manifest.Assemblies[name] = pair with { Reference = asset };
            Reject(() => Validate(manifest, products));
        }
        manifest.Assemblies[name] = pair;
        var resource = manifest.Resources.First();
        foreach (string bad in new[] { "../bad", "de/Unknown.resources.dll", "de/other/file.resources.dll", "bad_culture/System.Windows.Forms.resources.dll" })
        {
            manifest.Resources[0] = resource with { Destination = bad };
            Reject(() => Validate(manifest, products));
        }
        manifest.Resources[0] = resource;
        Put(Combine(runtime, resource.Destination), "changed");
        Reject(() => VerifyOutput(staged), "mismatch");
        Put(Combine(runtime, name + ".dll"), "changed");
        Reject(() => VerifyOutput(staged), name);
        string reference = Combine(products, pair.Reference.Path);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Target(Combine(products, "link", name + ".dll")), reference);
            Directory.CreateSymbolicLink(Combine(products, "dirlink"), Parent(reference));
            foreach (string folder in new[] { "link", "dirlink" })
            {
                manifest.Assemblies[name] = pair with { Reference = pair.Reference with { Path = folder + "/" + name + ".dll" } };
                Reject(() => Validate(manifest, products), "symlink");
            }
            manifest.Assemblies[name] = pair;
        }
        Put(reference, "changed");
        Reject(() => Validate(manifest, products), "digest");
        File.Delete(reference);
        string missing = Combine(root, "missing");
        Reject(() => PrepareSnapshot(manifest, products, missing, false, false));
        Require(!Exists(missing), "Workspace created before validation");
    }

    static void TestLayouts(string root, string selector, string products, Manifest manifest)
    {
        string work = Combine(root, "layout");
        PrepareSnapshot(manifest, products, work, true, true);
        string build = File.ReadAllText(Combine(work, "BUILD.bazel"));
        Require(!Exists(Combine(work, "assets")) && build.Contains(FormsSync) && File.ReadAllText(Combine(work, "MODULE.bazel")).Contains("osx-arm64") &&
            File.ReadAllText(Combine(work, "Directory.Build.targets")).Contains("/assets/ref/") &&
            File.ReadAllText(Combine(work, "handoff.json")).Contains("Manual verified snapshot"), "Incorrect layout bindings");
        string file = Combine(work, "expected-layouts.json"), refs = Combine(work, "refs"), runtime = Combine(work, "runtime");
        var contract = Read<Contract>(file);
        foreach (bool targeting in new[] { true, false })
        {
            string source = Combine(work, targeting ? "producer/ref" : "producer/runtime"), dest = targeting ? refs : runtime;
            CopyTree(source, dest);
            var entries = Files(source).Select(p => new Member(Combine(source, p), p)).ToArray();
            var request = new Verification(file, targeting ? "references" : "runtime", entries);
            string path = Combine(work, "request.json"), marker = Combine(dest, ".verified.json");
            Write(path, request);
            InvokeHost(work, null, selector, path, marker);
            string expected = VerifyLayout(request);
            Require(!expected.Contains('\r') && Encoding.UTF8.GetBytes(expected).SequenceEqual(File.ReadAllBytes(marker)), "Marker bytes");
            Reject(() => VerifyLayout(request with { Entries = entries[..^1] }), "Missing");
            Reject(() => VerifyLayout(request with { Entries = [.. entries, entries[0] with { Path = entries[0].Path.ToUpperInvariant() }] }), "Duplicate");
            Put(entries[0].Source, "changed");
            Reject(() => VerifyLayout(request), "digest");
            File.Delete(entries[0].Source);
            Reject(() => VerifyLayout(request));
        }
        var counts = CheckLayouts(contract, refs, runtime);
        Require(counts["references"] == 20 && counts["runtime"] == 73, "Layout counts");
        string extra = Put(Combine(refs, "extra.dll"), "extra");
        Reject(() => CheckLayouts(contract, refs, runtime), "inventory");
        File.Delete(extra);
        string member = Combine(refs, contract.References.Keys.First());
        var bytes = File.ReadAllBytes(member);
        Put(member, "changed");
        Reject(() => CheckLayouts(contract, refs, runtime), "digest");
        File.Delete(member);
        Reject(() => CheckLayouts(contract, refs, runtime), "inventory");
        File.WriteAllBytes(member, bytes);
        Put(Combine(runtime, ".verified.json"), "changed");
        Reject(() => CheckLayouts(contract, refs, runtime), "digest");
    }
}
