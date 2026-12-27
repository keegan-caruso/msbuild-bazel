internal static partial class Desktop
{
    static JsonObject WpfReceipt(Products products, string dir)
    {
        var loaded = new JsonObject();
        foreach (var (file, sha) in RuntimeFiles(products.Wpf!).Where(p => !p.Key.Contains('/')))
            loaded[file] = new JsonObject { ["path"] = Combine(dir, file), ["sha256"] = sha };
        return new()
        {
            ["directory"] = dir, ["dotnet"] = Host, ["loaded"] = loaded,
            ["controls"] = new JsonObject
            {
                ["apartment"] = "STA", ["mode"] = "SoftwareOnly", ["label"] = "compiled-xaml-v1",
                ["text"] = "desktop-v1:2", ["pixel"] = "A06020FF"
            }
        };
    }
    static string WpfText(JsonObject receipt) => "WPF-RECEIPT:" + receipt.ToJsonString() + "\n";

    static void TestCopies(string root, Products products)
    {
        var calls = new List<string>();
        string RunCopy(string name, ProcessStartInfo command, bool success)
        {
            calls.Add(name);
            string dir = command.WorkingDirectory;
            bool forms = products.Wpf == null || name.EndsWith("-forms", StringComparison.Ordinal);
            string dll = forms ? "System.Windows.Forms.dll" : "PresentationFramework.dll";
            Require(command.FileName == Host && File.Exists(Combine(dir, dll)) == success && command.Environment["DOTNET_ROOT"] == Parent(Host),
                "Unexpected copy invocation");
            if (!success)
            {
                if (products.Wpf != null && products.Forms != null)
                    Require(File.Exists(Combine(dir, forms ? "PresentationFramework.dll" : "System.Windows.Forms.dll")), "Independent removal required");
                return forms ? "Missing source runtime product: System.Windows.Forms" : "Missing WPF product: PresentationFramework.dll";
            }
            return (products.Wpf == null ? "" : WpfText(WpfReceipt(products, dir))) +
                (products.Forms == null ? "" : FormsText(FormsReceipt(products.Forms, dir)));
        }
        VerifyCopy(RunCopy, products, Combine(root, products.Wpf == null ? "forms-copy" : "combined-copy"), Host);
        Require(calls.SequenceEqual(products.Wpf == null ? ["copied-app", "missing-product"] :
            ["copied-app", "missing-product", "copied-app-forms", "missing-product-forms"]), "Missing negative control");
    }

    static void TestWpf(string root)
    {
        string fixture = Combine(root, "fixture"), producer = Fresh(Combine(root, "wpf-producer"));
        Put(Combine(fixture, "Logic/Logic.csproj"), "<Project/>");
        Put(Combine(fixture, "Logic/Message.cs"), "public class Message {}");
        Put(Combine(fixture, "WpfApp/MainWindow.xaml"), "<Window><StackPanel></StackPanel></Window>");
        Put(Combine(fixture, "WpfApp/MainWindow.xaml.cs"), "public partial class MainWindow {}");
        Put(Combine(fixture, "WpfApp/WpfApp.csproj"), "<Project><PropertyGroup/><ItemGroup/></Project>");
        Put(Combine(fixture, "mapping.json"), """{"projects":{"WpfApp/WpfApp.csproj":{}}}""");
        string lockFile = Combine(producer, "nuget.lock.json");
        var packages = Support.Append("Microsoft.Private.Winforms").Select(id => new { id = id.ToLowerInvariant(), version = SupportVersion }).ToArray();
        string single = Combine(root, "single");
        Write(lockFile, new { packages = packages.Skip(1) });
        Reject(() => PrepareWpf(producer, single, fixture), "producer lock");
        Write(lockFile, new { packages = packages.Skip(1).Append(new { id = Support[0], version = "11.0.0" }) });
        Reject(() => PrepareWpf(producer, single, fixture), "producer lock");
        Write(lockFile, new { packages });
        PrepareWpf(producer, single, fixture);
        var refs = XElement.Load(Combine(single, "WpfApp/WpfApp.csproj")).Descendants("PackageReference").Select(e => (string)e.Attribute("Include")!);
        Require(refs.ToHashSet().SetEquals(Support.Append("Microsoft.Private.Winforms")) && !Exists(Combine(single, "WpfApp/Forms.cs")) &&
            File.ReadAllText(Combine(single, "WpfApp/MainWindow.xaml")).Contains("Swatch"), "Standalone WPF inputs");
        string forms = Fresh(Combine(root, "combined-producer")), combined = Combine(root, "combined");
        Put(Combine(forms, "BUILD.bazel"), "");
        PrepareWpf(producer, combined, fixture, forms);
        var ext = XElement.Load(Combine(combined, "WpfApp/WpfApp.csproj")).Descendants("PackageReference")
            .Single(e => (string?)e.Attribute("Include") == "System.Windows.Extensions");
        Require((string?)ext.Attribute("ExcludeAssets") == "all" && Exists(Combine(combined, "WpfApp/Forms.cs"))
            && File.ReadAllText(Combine(combined, "WpfApp/Directory.Build.targets")).Contains("SelectSourceReferences"), "Combined inputs");

        string output = Fresh(Combine(root, "wpf-bin"));
        string app = Fresh(Combine(output, "graph.graph/workspace/WpfApp/bin/Release/net11.0-windows"));
        Put(Combine(output, "graph.graph/intermediates", Baml), "baml");
        var contract = Read<WpfContract>(Combine(Packs, "wpf.json"));
        Require(contract is { References.Length: 23, Managed.Length: 29, Satellites.Length: 13, Native.Count: 6, ExcludedCycles.Count: 8 }, "WPF contract");
        var manifest = new Dictionary<string, Owner>();
        var lines = new List<string>();
        var libs = new JsonObject();
        var targets = new JsonObject();
        foreach (string name in contract.References)
        {
            string dll = (name == "PresentationFramework.Fluent" ? "Fluent" : name) + ".dll";
            manifest[Ref + dll] = new([], new string('a', 64));
            if (WpfReferences.Contains(name)) lines.Add($"C:/w/WpfApp/assets/ref/{Ref}{dll}|{new string('A', 64)}");
        }
        void StageProduct(string prefix, string file) => manifest[prefix + file] = new([], Hash(Put(Combine(app, file), file)));
        foreach (string name in contract.Managed)
        {
            StageProduct(Lib, name + ".dll");
            targets[name] = new JsonObject { ["runtime"] = new JsonObject { [name + ".dll"] = new JsonObject() } };
            libs[name] = new JsonObject { ["type"] = "reference" };
        }
        foreach (string name in contract.Satellites)
        foreach (string culture in contract.Cultures) StageProduct(Lib, $"{culture}/{name}.resources.dll");
        foreach (string dll in contract.Native.Keys) StageProduct(Native, dll);
        string source = Target(Combine(output, "external/wpf_graph+/wpf_packs.manifest.json"));
        Write(source, manifest);
        Copy(source, Combine(app, "wpf.selection.json"));
        string text = string.Join('\n', lines);
        string file = Put(Combine(app, "source.references.txt"), text);
        var deps = new JsonObject
        {
            ["libraries"] = libs, ["runtimeTarget"] = new JsonObject { ["name"] = "app" }, ["targets"] = new JsonObject { ["app"] = targets }
        };
        Write(Combine(app, "WpfApp.deps.json"), deps);
        Write(Combine(app, "WpfApp.runtimeconfig.json"), new { runtimeOptions = new { framework = new { name = "Microsoft.NETCore.App" } } });
        var products = VerifyBuild(output, true);
        foreach (string invalid in new[] { string.Join('\n', lines.Skip(1)), text + "\n" + lines[0], text.Replace("assets/ref", "sdk"),
            text.Replace(new string('A', 64), "bad"), text + "\nmalformed" })
            Reject(() => VerifyWpfReferences(Put(file, invalid), manifest));
        VerifyWpfReferences(Put(file, text.Replace("WindowsBase.dll", "windowsbase.dll")), manifest);

        foreach (string path in new[] { "DirectWriteForwarder.dll", "directwriteforwarder.dll", "runtimes/win/lib/net11.0/DirectWriteForwarder.dll" })
        {
            string group = path.Contains('/') ? "runtimeTargets" : "runtime";
            targets["other"] = new JsonObject { [group] = new JsonObject { [path] = new JsonObject() } };
            Reject(() => VerifyBindings(deps, ["DirectWriteForwarder"]), "single");
        }
        targets.Remove("other");
        libs["DirectWriteForwarder"]!["type"] = "package";
        Reject(() => VerifyBindings(deps, ["DirectWriteForwarder"]), "single");
        Reject(() => VerifyBindings(deps, ["Unknown"]), "Missing");
        targets["Forms"] = new JsonObject { ["runtimeTargets"] = new JsonObject { ["runtimes/win/lib/net11.0/System.Windows.Extensions.dll"] = new JsonObject() } };
        Reject(() => VerifyBindings(deps, ["System.Windows.Extensions"]), "single");

        var receipt = WpfReceipt(products, app);
        Launch(WpfText(receipt), products);
        foreach (var key in receipt["controls"]!.AsObject().Select(p => p.Key))
        {
            var wrong = receipt.DeepClone().AsObject();
            wrong["controls"]![key] = "wrong";
            Reject(() => Launch(WpfText(wrong), products), "rendered");
        }
        foreach (string name in new[] { "WindowsBase.dll", "DirectWriteForwarder.dll", "wpfgfx_cor3.dll" })
        foreach (string key in new[] { "path", "sha256", "missing" })
        {
            var wrong = receipt.DeepClone().AsObject();
            if (key == "missing") wrong["loaded"]!.AsObject().Remove(name);
            else wrong["loaded"]![name]![key] = "wrong";
            Reject(() => Launch(WpfText(wrong), products), "load");
        }
        foreach (string phase in new[] { "xaml", "shared", "framework", "xaml-revert", "recovery" })
        {
            var edit = receipt.DeepClone().AsObject();
            edit["controls"]!["peer"] = phase == "framework" ? "EditedButton" : "Button";
            if (phase == "shared") edit["controls"]!["text"] = "desktop-v2:2";
            if (phase == "xaml") edit["controls"]!["pixel"] = "802040FF";
            Launch(WpfText(edit), products, phase);
            Reject(() => Launch(WpfText(edit), products, phase == "framework" ? "shared" : "framework"));
        }
        var formsManifest = Read<Manifest>(Combine(root, "packs-bin/manifest.json"));
        var both = products with { Forms = formsManifest };
        foreach (string path in Files(Combine(root, "packs-bin/selected/runtime")))
            Copy(Combine(root, "packs-bin/selected/runtime", path), Combine(app, path));
        var formsReceipt = FormsReceipt(formsManifest, app);
        Launch(WpfText(receipt) + FormsText(formsReceipt), both);
        formsReceipt["dotnet"] = Combine(root, "different");
        Reject(() => Launch(WpfText(receipt) + FormsText(formsReceipt), both), "same app");
        Reject(() => Launch(WpfText(receipt) + FormsText(FormsReceipt(formsManifest, root)), both), "same app");
        TestCopies(root, both);
        Put(Combine(app, "WindowsBase.dll"), "tamper");
        Reject(() => VerifyOutput(products), "mismatch");
        manifest.Remove(Native + "wpfgfx_cor3.dll");
        Reject(() => RuntimeFiles(manifest), "Incomplete");
        manifest["unexpected"] = new([], "");
        Reject(() => RuntimeFiles(manifest), "Unexpected");
    }
}
