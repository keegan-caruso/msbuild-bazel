using WpfManifest = System.Collections.Generic.Dictionary<string, Desktop.Owner>;

internal static partial class Desktop
{
    record Products(string Directory, WpfManifest? Wpf, Manifest? Forms);
    const string Baml = "WpfApp/obj/Release/net11.0-windows/MainWindow.baml";
    // VerifyBuild reads the composed tree even when the C# graph publishes split outputs.
    static readonly string[] FormsTargets = ["//:graph", "--output_groups=+workspace,+diagnostics"];
    static readonly string[] WpfTargets = ["//:graph", "@wpf_graph//:wpf_manifest", "--output_groups=+diagnostics,+intermediates"];

    static IEnumerable<(string File, string Path, string Sha)> References(string file)
    {
        foreach (string line in File.ReadLines(file).Select(l => l.Trim()).Where(l => l != ""))
        {
            int separator = line.LastIndexOf('|');
            Require(separator > 0, "Compiler inventory requires path and SHA-256");
            string path = Slash(line[..separator]);
            yield return (GetFileName(path), path, line[(separator + 1)..].ToLowerInvariant());
        }
    }

    static void VerifyFormsReferences(string file, Manifest manifest, string? prefix = null, string folder = "ref")
    {
        var lines = References(file).ToLookup(r => r.File, StringComparer.OrdinalIgnoreCase);
        string[] prefixes = prefix == null ? ["source", "assets"] : [prefix];
        foreach (var (name, pair) in manifest.Assemblies)
        {
            var refs = lines[name + ".dll"].ToArray();
            Require(refs.Length == 1 && refs[0].Sha == pair.Reference.Sha256 &&
                prefixes.Any(p => refs[0].Path.EndsWith($"/{p}/{folder}/{name}.dll", StringComparison.Ordinal)),
                "Compiler did not select the declared source reference: " + name);
        }
    }

    static void VerifyWpfReferences(string file, WpfManifest manifest)
    {
        var refs = manifest.Where(p => p.Key.StartsWith(Ref, StringComparison.Ordinal))
            .ToDictionary(p => p.Key[Ref.Length..], p => p.Value.Sha256, StringComparer.OrdinalIgnoreCase);
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, path, sha) in References(file))
            if (refs.TryGetValue(name, out string? expected))
                Require(selected.Add(name) && path.EndsWith("/WpfApp/assets/ref/" + Ref + name, StringComparison.OrdinalIgnoreCase) &&
                    sha == expected, "Unexpected WPF compiler reference: " + path);
        Require(selected.SetEquals(WpfReferences.Select(n => n + ".dll")), "Missing or extra WPF compiler references");
    }

    static void VerifyBindings(JsonObject deps, IEnumerable<string> names)
    {
        var expected = names.ToDictionary(n => n + ".dll", n => n + ".dll", StringComparer.OrdinalIgnoreCase);
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string target = (string)deps["runtimeTarget"]!["name"]!;
        foreach (var (library, item) in deps["targets"]![target]!.AsObject())
        foreach (string group in new[] { "runtime", "runtimeTargets" })
            if (item![group] is JsonObject entries)
                foreach (var (path, _) in entries)
                {
                    string name = GetFileName(path);
                    if (!expected.TryGetValue(name, out string? file)) continue;
                    Require(path == file && selected.Add(name) && group == "runtime" &&
                        (string?)deps["libraries"]![library]!["type"] == "reference", "Expected a single app-local host binding for " + file);
                }
        Require(selected.SetEquals(expected.Keys), "Missing app-local host bindings: " + string.Join(", ", expected.Keys.Except(selected)));
    }

    static Map RuntimeFiles(WpfManifest manifest)
    {
        var files = new Map(StringComparer.OrdinalIgnoreCase);
        int references = 0, managed = 0, satellites = 0, native = 0;
        foreach (var (name, item) in manifest)
        {
            if (name.StartsWith(Ref, StringComparison.Ordinal)) { references++; continue; }
            if (name.StartsWith(Native, StringComparison.Ordinal))
            {
                native++;
                files.Add(Relative(name[Native.Length..]), item.Sha256);
            }
            else
            {
                Require(name.StartsWith(Lib, StringComparison.Ordinal), "Unexpected WPF pack path: " + name);
                string relative = Relative(name[Lib.Length..]);
                if (relative.Contains('/')) satellites++; else managed++;
                files.Add(relative, item.Sha256);
            }
        }
        Require((references, managed, satellites, native) == (23, 29, 169, 6), "Incomplete WPF product set");
        return files;
    }

    static void VerifyOutput(Products products)
    {
        void Match(string file, string sha) => Require(Hash(Combine(products.Directory, Relative(file))) == sha, "Staged product mismatch: " + file);
        if (products.Wpf != null)
            foreach (var (file, sha) in RuntimeFiles(products.Wpf)) Match(file, sha);
        if (products.Forms is Manifest forms)
        {
            foreach (var (name, pair) in forms.Assemblies) Match(name + ".dll", pair.Runtime.Sha256);
            foreach (var resource in forms.Resources) Match(resource.Destination, resource.Sha256);
        }
    }

    static Products VerifyBuild(string output, bool wpf, Manifest? snapshot = null, bool combined = false)
    {
        string graph = Combine(output, "graph.graph");
        string products = wpf ? Combine(graph, "workspace/WpfApp/bin/Release/net11.0-windows")
            : Parent(Directory.GetFiles(Combine(graph, "workspace"), "source.references.txt", SearchOption.AllDirectories).Single());
        string refs = Combine(products, "source.references.txt");
        Manifest? forms = wpf && !combined ? null : snapshot ?? Read<Manifest>(Combine(output, "manifest.json"));
        if (forms != null)
            VerifyFormsReferences(refs, forms, combined ? "WpfApp/assets/formsRef" : snapshot == null ? "assets" : "source",
                combined ? Ref.TrimEnd('/') : "ref");
        WpfManifest? manifest = null;
        if (wpf)
        {
            Require(new FileInfo(Combine(graph, "intermediates", Baml)).Length > 0, "Expected compiled MainWindow BAML");
            string source = Directory.GetDirectories(Combine(output, "external"), "wpf_graph*")
                .Select(d => Combine(d, "wpf_packs.manifest.json")).Single(File.Exists);
            Require(Hash(Combine(products, "wpf.selection.json")) == Hash(source), "WPF owner receipt differs from producer");
            manifest = Read<WpfManifest>(source);
            VerifyWpfReferences(refs, manifest);
            var deps = Read<JsonObject>(Combine(products, "WpfApp.deps.json"));
            var runtime = Read<JsonObject>(Combine(products, "WpfApp.runtimeconfig.json"))["runtimeOptions"]!.AsObject();
            Require((string?)runtime["framework"]?["name"] == "Microsoft.NETCore.App" && !runtime.ContainsKey("frameworks")
                && deps["libraries"]!.AsObject().Select(p => p.Key.Split('/')[0]).ToHashSet().IsSupersetOf(WpfReferences),
                "Expected .NETCore.App and app-local WPF dependencies");
            var names = manifest.Keys.Where(p => p.StartsWith(Lib, StringComparison.Ordinal) && !p[Lib.Length..].Contains('/'))
                .Select(p => GetFileNameWithoutExtension(p));
            VerifyBindings(deps, forms == null ? names : names.Concat(forms.Assemblies.Keys));
        }
        var result = new Products(products, manifest, forms);
        VerifyOutput(result);
        return result;
    }

    static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    static JsonObject Receipt(string text, string tag)
    {
        string line = Lines(text).Single(l => l.StartsWith(tag, StringComparison.Ordinal));
        return JsonSerializer.Deserialize<JsonObject>(line[tag.Length..], Json)!;
    }

    static void VerifyLoaded(JsonObject receipt, string field, Map expected, IEnumerable<string> required, bool forms)
    {
        string root = (string)receipt["directory"]!;
        Require(IsPathFullyQualified(root), "Expected absolute directory");
        var seen = new HashSet<string>(forms ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var (name, item) in receipt[field]!.AsObject())
        {
            string file = forms ? name + ".dll" : name;
            string path = (string)item!["path"]!;
            Require(IsPathFullyQualified(path) && seen.Add(name) && Same(path, Combine(root, Relative(file)))
                && expected.TryGetValue(name, out string? sha) && sha == (string?)item["sha256"], "Unexpected loaded product: " + name);
        }
        Require(seen.IsSupersetOf(required), "Missing loaded products: " + string.Join(", ", required.Where(p => !seen.Contains(p))));
    }

    static JsonObject Launch(string text, Products products, string? phase = null)
    {
        JsonObject? forms = null;
        if (products.Forms is Manifest manifest)
        {
            Require(text.Contains("WINFORMS-SOURCE:STA:2"), "Missing STA success receipt");
            forms = Receipt(text, "SOURCE-RECEIPT:");
            Require((string?)forms["sourceCommit"] == manifest.SourceCommit && JsonNode.DeepEquals(forms["controls"],
                JsonSerializer.SerializeToNode(new { apartment = "STA", form = true, button = true, clicks = 2 })), "Unexpected Forms receipt");
            VerifyLoaded(forms, "assemblies", manifest.Assemblies.ToDictionary(p => p.Key, p => p.Value.Runtime.Sha256), manifest.Assemblies.Keys, true);
        }
        if (products.Wpf == null) return forms!;
        var wpf = Receipt(text, "WPF-RECEIPT:");
        var controls = new JsonObject
        {
            ["apartment"] = "STA", ["mode"] = "SoftwareOnly", ["label"] = "compiled-xaml-v1",
            ["text"] = phase == "shared" ? "desktop-v2:2" : "desktop-v1:2", ["pixel"] = phase == "xaml" ? "802040FF" : "A06020FF"
        };
        if (phase != null) controls["peer"] = phase == "framework" ? "EditedButton" : "Button";
        Require(JsonNode.DeepEquals(wpf["controls"], controls), "Expected STA, XAML events and a rendered swatch");
        VerifyLoaded(wpf, "loaded", RuntimeFiles(products.Wpf), ["WindowsBase.dll", "PresentationCore.dll", "PresentationFramework.dll",
            "System.Xaml.dll", "DirectWriteForwarder.dll", "wpfgfx_cor3.dll"], false);
        if (forms != null)
        {
            foreach (string key in new[] { "directory", "dotnet" })
                Require(Same((string)forms[key]!, (string)wpf[key]!), "Expected both frameworks in the same app directory and host");
            wpf["forms"] = forms;
        }
        return wpf;
    }

    delegate string Invoke(string name, ProcessStartInfo command, bool success);
    static void VerifyCopy(Invoke run, Products products, string directory, string dotnet)
    {
        bool wpf = products.Wpf != null;
        foreach (bool forms in new[] { false, true })
        {
            if (forms ? products.Forms == null : !wpf) continue;
            string suffix = wpf && forms ? "-forms" : "";
            string copy = directory + suffix;
            CopyTree(products.Directory, copy);
            VerifyOutput(products with { Directory = copy });
            var command = Command(copy, dotnet, Combine(copy, wpf ? "WpfApp.dll" : "Consumer.dll"));
            command.Environment["DOTNET_ROOT"] = Parent(dotnet);
            command.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            string text = run("copied-app" + suffix, command, true);
            Require(Same((string)Launch(text, products)["directory"]!, copy), "Expected the copy to load from its own directory");
            string file = forms ? "System.Windows.Forms.dll" : "PresentationFramework.dll";
            File.Delete(Combine(copy, file));
            text = run("missing-product" + suffix, command, false);
            Require(text.Contains(forms ? "Missing source runtime product: System.Windows.Forms" : "Missing WPF product: PresentationFramework.dll")
                && !text.Contains("WPF-RECEIPT:") && !text.Contains("SOURCE-RECEIPT:"), "Missing DLL did not trigger the guard: " + file);
        }
    }

    static void DeclareApp(string app, bool wpf)
    {
        string args = wpf ? ",retain_intermediates=True" : "";
        string project = wpf ? "WpfApp/WpfApp.csproj" : "Consumer.csproj";
        File.AppendAllText(Combine(app, "BUILD.bazel"), $"""
            load(":graph.generated.bzl","app_graph")
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_binary")
            app_graph(name="graph"{args})
            msbuild_graph_binary(name="app",graph=":graph",project="{project}")
            """ + "\n");
    }

    static string[] Flags(string? cache, string? producerWork) =>
        ["--jobs=2", "--remote_cache=", "--disk_cache=" + cache, .. producerWork == null ? Array.Empty<string>() :
            new[] { "--@rules_msbuild//msbuild:single_node=true", "--distdir=" + producerWork }];

    static void RunConsumer(string app, string? producerWork, Manifest? snapshot = null, bool combined = false,
        bool buildOnly = false, bool trace = false, string? cache = null)
    {
        bool wpf = producerWork != null;
        if (wpf) cache ??= Combine(Parent(app), "cache");
        string outputBase = wpf ? Combine(Parent(app), "o") : app + "-bazel";
        using var ws = new Workspace(app, outputBase, Flags(cache, producerWork));
        ws.Bazel("sync", ["run", "//:sync"], trace);
        DeclareApp(app, wpf);
        string[] targets = wpf ? [.. WpfTargets, .. combined ? new[] { "//:manifest.json" } : Array.Empty<string>()]
            : snapshot == null ? [.. FormsTargets, "//:manifest.json", "//:forms_reference_pack", "//:forms_runtime_pack"]
            : FormsTargets;
        ws.Bazel("build", ["build", .. targets], trace);
        string bin = ws.Bin("bin");
        var products = VerifyBuild(bin, wpf, snapshot, combined);
        if (combined || !wpf && snapshot == null) Copy(Combine(bin, "manifest.json"), Combine(app, combined ? "forms-selection.json" : "selection.json"));
        Copy(Combine(products.Directory, "source.references.txt"), Combine(app, "compiler-references.txt"));
        if (wpf) Copy(Combine(products.Directory, "wpf.selection.json"), Combine(app, "selection.json"));
        ws.Bazel("sync-check", ["run", "//:sync", "--", "--check"]);
        if (buildOnly) return;
        var loaded = Launch(ws.Bazel(wpf ? "app" : "consumer", ["run", "//:app"]), products);
        Write(Combine(app, "loaded.json"), loaded);
        VerifyCopy((name, cmd, success) => ws.Run(name, cmd, success), products, wpf ? Combine(Parent(app), "copy") : app + "-missing-product",
            (string)loaded["dotnet"]!);
    }
}
