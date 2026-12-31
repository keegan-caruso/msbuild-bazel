internal static partial class Desktop
{
    const string SdkRc = "11.0.100-rc.1.26425.128";
    const string SupportVersion = "11.0.0-rc.2.26461.115";
    const string Ref = "ref/net11.0/", Rid = "runtimes/win-x64/", Lib = Rid + "lib/net11.0/", Native = Rid + "native/";
    const string Sync = "load(\"@rules_msbuild//msbuild:defs.bzl\",\"msbuild_sync\")\n";
    const string FormsSync = """
        msbuild_sync(name="sync",projects=["Consumer.csproj"],mappings="mappings.json",inputs={":forms_references":"assets/ref",":forms_runtime":"assets/runtime"})
        """;
    const string Tool = """
        load("@rules_msbuild//tests/desktop:winforms_layouts.bzl","winforms_layouts","winforms_products","winforms_packs","winforms_products_tool")
        winforms_products_tool(name="forms_tool")
        """;
    const string ClearNuget = "<configuration><packageSources><clear /></packageSources></configuration>\n";
    static readonly string[] WpfReferences = ["WindowsBase", "PresentationCore", "PresentationFramework", "System.Xaml",
        "UIAutomationProvider", "UIAutomationTypes", "System.Windows.Input.Manipulations"];
    static readonly string[] Support = ["System.IO.Packaging", "System.Configuration.ConfigurationManager", "System.Security.Permissions",
        "System.Windows.Extensions", "System.Diagnostics.EventLog", "System.Security.Cryptography.Xml", "System.Drawing.Common", "System.Formats.Nrbf"];
    static string Module(string name) => $"module(name=\"{name}\")\n" + Override("rules_msbuild", Root);
    static string Override(string module, string path) =>
        $"bazel_dep(name=\"{module}\",version=\"0.0.0\")\nlocal_path_override(module_name=\"{module}\",path={Encode(Slash(path))})\n";
    static void Pin(string dir, string version)
    {
        Write(Combine(dir, "global.json"), new { sdk = new { version, rollForward = "disable" } });
        File.WriteAllText(Combine(dir, "NuGet.Config"), ClearNuget);
    }

    static void PrepareSnapshot(Manifest manifest, string source, string work, bool layout, bool mac)
    {
        var records = Validate(manifest, source);
        Fresh(work);
        var contract = Stage(manifest, records, Combine(work, layout ? "producer" : "assets"));
        Write(Combine(work, "selection.json"), new { manifest.SourceCommit, assets = records });
        string prefix = layout ? "assets" : "source";
        FormsProject(work, prefix, manifest.Assemblies.Keys.Order(StringComparer.Ordinal).ToArray(),
            contract.Runtime.Keys.Where(k => k != "source.assets.json"), Sdk(Root), false);
        File.WriteAllText(Combine(work, "MODULE.bazel"), Module("winforms_source_consumer") + $"""
            dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")
            dotnet.sdk(name="dotnet",global_json="//:global.json",platforms=["{(mac ? "osx-arm64" : "win-x64")}"])
            use_repo(dotnet,"dotnet")
            register_toolchains("@dotnet//:all")
            """ + "\n");
        string build = Combine(work, "BUILD.bazel");
        if (!layout)
        {
            var inputs = records.Select(r => r.Destination).Append("runtime/source.assets.json").ToDictionary(p => "assets/" + p, p => "source/" + p);
            File.WriteAllText(build, Sync + $"msbuild_sync(name=\"sync\",projects=[\"Consumer.csproj\"],mappings=\"mappings.json\",inputs={Encode(inputs)})\n");
            return;
        }
        Write(Combine(work, "expected-layouts.json"), contract);
        File.WriteAllText(build, Sync + Tool + "\n" + Layouts("producer", contract.References.Keys, contract.Runtime.Keys) + FormsSync + "\n");
        Write(Combine(work, "handoff.json"), new
        {
            manifest.SourceCommit,
            boundary = "Manual verified snapshot from producer products. The upstream build is outside Bazel.",
            consumer = "Direct Bazel dependencies on forms_references and forms_runtime tree artifacts"
        });
    }

    static Dictionary<string, int> CheckLayouts(Contract contract, string refs, string runtime)
    {
        var counts = new Dictionary<string, int>();
        foreach (var (role, root, files) in new[] { ("references", refs, contract.References), ("runtime", runtime, contract.Runtime) })
        {
            var expected = new Map(files)
            {
                [".verified.json"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Marker(role, contract.SourceCommit, files))))
            };
            Require(Files(root).SetEquals(expected.Keys), "Layout output inventory mismatch: " + role);
            foreach (var (file, hash) in expected)
                Require(Hash(Combine(root, Relative(file))) == hash, "Layout output digest mismatch: " + file);
            counts.Add(role, expected.Count);
        }
        return counts;
    }

    static string Layouts(string root, IEnumerable<string> references, IEnumerable<string> runtime)
    {
        var paths = references.ToDictionary(p => root + "/ref/" + p);
        var copies = runtime.ToDictionary(p => root + "/runtime/" + p);
        return $"""
            winforms_layouts(name="forms",references={Encode(paths)},runtime={Encode(copies)},manifest="expected-layouts.json",verifier=":forms_tool")
            """ + "\n";
    }

    static Recipe DirectRecipe()
    {
        var recipe = Read<Recipe>(RecipePath);
        foreach (string name in Design.Keys) recipe.SourceReferences.Add(name, null);
        return recipe;
    }

    static (string[] Names, string[] Runtime) DeclareForms(string producer, string work, bool combined)
    {
        Separate(producer, work);
        Require(!Exists(Combine(producer, ".git")), "Refusing to modify a Git checkout producer");
        string build = Combine(producer, "BUILD.bazel");
        string text = File.ReadAllText(build);
        bool Has(string name) => Regex.IsMatch(text, @"\bname\s*=\s*[""']" + name + @"[""']");
        bool exported = Has("forms_workspace");
        Require(exported == Has("forms_archives"), "Incomplete forms_workspace / forms_archives exports");
        var recipe = DirectRecipe();
        var (names, references, runtime) = Inventory(recipe);
        var members = references.Select(r => "selected/ref/" + r).Concat(runtime.Append("source.assets.json").Select(r => "selected/runtime/" + r));
        var files = recipe.Packages.Select(p => $"{p.Key}.{p.Value.Version}.nupkg".ToLowerInvariant());
        var assemblies = recipe.SourceReferences.Where(p => p.Value != null).Select(p => p.Key).Order(StringComparer.Ordinal);
        File.AppendAllText(Combine(work, "MODULE.bazel"), (combined ? "" : Module("winforms_consumer")) + Override("winforms_live", producer));
        Write(Combine(work, "winforms-live-products.json"), recipe);
        File.AppendAllText(Combine(work, "BUILD.bazel"), Sync + Tool + "\n" + $"""
            winforms_products(name="selected",selector=":forms_tool",recipe="winforms-live-products.json",workspace="@winforms_live//:forms_workspace",lock="@winforms_live//:nuget.lock.json",archives="@winforms_live//:forms_archives",filenames={Encode(files)},members={Encode(members)},contract="expected-layouts.json",manifest="manifest.json")
            {Layouts("selected", references, runtime.Append("source.assets.json"))}
            winforms_packs(name="forms_packs",references=":forms_references",runtime=":forms_runtime",reference_assemblies={Encode(assemblies)})
            filegroup(name="forms_reference_pack",srcs=[":forms_packs"],output_group="references")
            filegroup(name="forms_runtime_pack",srcs=[":forms_packs"],output_group="runtime")
            """ + "\n");
        if (!exported)
            File.AppendAllText(build, "\n" + """
                exports_files(["nuget.lock.json"])
                filegroup(name="forms_workspace",srcs=[":graph"],output_group="workspace",visibility=["//visibility:public"])
                filegroup(name="forms_archives",srcs=["@nuget//:archives"],visibility=["//visibility:public"])
                """ + "\n");
        return (names, runtime);
    }

    static void PrepareDirect(string producer, string app)
    {
        var (names, runtime) = DeclareForms(producer, Fresh(app), false);
        FormsProject(app, "assets", names, runtime, Sdk(producer), true);
        File.AppendAllText(Combine(app, "BUILD.bazel"), FormsSync + "\n");
    }

    static XElement Include(string tag, string path) => new(tag, new XAttribute("Include", path));
    static XElement Content(string source, string path) => new("None", new XAttribute("Include", source),
        new XAttribute("Link", path), new XAttribute("CopyToOutputDirectory", "PreserveNewest"));
    static XElement Remove(string item, IEnumerable<string> names) => new(item, new XAttribute("Remove", $"@({item})"),
        new XAttribute("Condition", string.Join(" or ", names.Select(n => $"'%({item}.Filename)' == '{n}'"))));
    const string Output = "$(TargetDir)source.references.txt";
    static JsonObject Targets(string app, string[] forms, string prefix, XElement? copies = null)
    {
        const string refs = "ReferencePathWithRefAssemblies";
        var project = new XElement("Project");
        if (forms.Length > 0)
            project.Add(new XElement("Target", new XAttribute("Name", "SelectSourceReferences"), new XAttribute("BeforeTargets", "CoreCompile"),
                new XElement("ItemGroup", Remove(refs, forms), forms.Select(n => Include(refs, $"$(MSBuildProjectDirectory)/{prefix}/{n}.dll")))));
        project.Add(new XElement("Target", new XAttribute("Name", "RecordSourceReferences"), new XAttribute("AfterTargets", "CoreCompile"),
            XElement.Parse("""
                <GetFileHash Files="@(ReferencePathWithRefAssemblies)" Algorithm="SHA256">
                  <Output TaskParameter="Items" ItemName="_SourceReferenceDigest" />
                </GetFileHash>
                """),
            XElement.Parse("""
                <WriteLinesToFile File="$(TargetDir)source.references.txt" Lines="@(_SourceReferenceDigest-&gt;'%(FullPath)|%(FileHash)')" Overwrite="true" />
                """), copies));
        if (copies == null)
            foreach (var target in project.Elements()) target.SetAttributeValue("Condition", "'$(MSBuildProjectFile)' == 'Consumer.csproj'");
        string path = Combine(app, "Directory.Build.targets");
        File.WriteAllText(path, project + "\n");
        return new JsonObject
        {
            ["sha256"] = Hash(path),
            ["targets"] = JsonSerializer.SerializeToNode(project.Elements().Select(e => e.Attribute("Name")!.Value))
        };
    }

    static void FormsProject(string work, string prefix, string[] names, IEnumerable<string> runtime, string sdk, bool facades)
    {
        Copy(Combine(Graph, "WinFormsConsumer.cs.txt"), Combine(work, "Program.cs"));
        bool Private(string name) => facades && name is "Microsoft.VisualBasic" or "System.Drawing";
        var items = new XElement("ItemGroup");
        foreach (string name in names)
            items.Add(new XElement("Reference", new XAttribute("Include", name), new XElement("HintPath", $"{prefix}/ref/{name}.dll"),
                new XElement("Private", Private(name))));
        foreach (string file in runtime.Append("source.assets.json").Where(f => !Private(GetFileNameWithoutExtension(f))))
            items.Add(Content(prefix + "/runtime/" + file, file));
        var project = XElement.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0-windows</TargetFramework>
                <OutputType>Exe</OutputType>
                <UseAppHost>false</UseAppHost>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <EnableDefaultNoneItems>false</EnableDefaultNoneItems>
              </PropertyGroup>
            </Project>
            """);
        project.Add(items);
        File.WriteAllText(Combine(work, "Consumer.csproj"), project + "\n");
        var documents = new JsonObject { ["Directory.Build.targets"] = Targets(work, names, prefix + "/ref") };
        Write(Combine(work, "mappings.json"), new { projectDefaults = new { outputFiles = new[] { Output }, documents } });
        Pin(work, sdk);
    }

    static void Logic(string fixture, string work)
    {
        foreach (string file in new[] { "Logic.csproj", "Message.cs" })
            Copy(Combine(fixture, "Logic", file), Combine(work, "Logic", file));
    }

    static void PrepareWpf(string producer, string work, string fixture, string? forms = null)
    {
        var packages = Read<JsonObject>(Combine(producer, "nuget.lock.json"))["packages"]!.AsArray()
            .Where(p => (string?)p!["version"] == SupportVersion).Select(p => (string)p!["id"]!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Require(packages.IsSupersetOf(Support.Append("Microsoft.Private.Winforms")), "Expected a full WPF producer lock with " + SupportVersion);
        var contract = Read<WpfContract>(Combine(Packs, "wpf.json"));
        Fresh(work);
        File.WriteAllText(Combine(work, "MODULE.bazel"), Module("wpf_consumer") + Override("wpf_graph", producer));
        var inputs = new Map
        {
            ["@wpf_graph//:wpf_reference_pack"] = "WpfApp/assets/ref", ["@wpf_graph//:wpf_runtime_pack"] = "WpfApp/assets/runtime",
            ["@wpf_graph//:wpf_manifest"] = "WpfApp/assets/wpf.selection.json"
        };
        string[] names = [], runtime = [];
        if (forms != null)
        {
            (names, runtime) = DeclareForms(forms, work, true);
            inputs.Add(":forms_reference_pack", "WpfApp/assets/formsRef");
            inputs.Add(":forms_runtime_pack", "WpfApp/assets/formsRuntime");
            inputs.Add(":selected/runtime/source.assets.json", "WpfApp/assets/source.assets.json");
        }
        string app = Fresh(Combine(work, "WpfApp"));
        Logic(fixture, work);
        Copy(Combine(fixture, "WpfApp/MainWindow.xaml.cs"), Combine(app, "MainWindow.xaml.cs"));
        Copy(Combine(Graph, "WpfConsumer.cs.txt"), Combine(app, "Program.cs"));
        string xaml = File.ReadAllText(Combine(fixture, "WpfApp/MainWindow.xaml"));
        // RenderTargetBitmap includes the visual's offset. Keep its center at (16,16).
        const string swatch = """<Border x:Name="Swatch" Width="32" Height="32" HorizontalAlignment="Left" Background="#FF2060A0" />""";
        File.WriteAllText(Combine(app, "MainWindow.xaml"), xaml.Replace("<StackPanel>", "<StackPanel>\n    " + swatch));
        var project = XElement.Load(Combine(fixture, "WpfApp/WpfApp.csproj"));
        var properties = project.Element("PropertyGroup")!;
        var items = project.Element("ItemGroup")!;
        properties.Add(XElement.Parse("<EnableWindowsTargeting>true</EnableWindowsTargeting>"),
            new XElement("UseAppHost", false), new XElement("EnableDefaultNoneItems", false), new XElement("EnableTargetingPackDownload", false),
            new XElement("DisableImplicitFrameworkReferences", true), new XElement("ImplicitUsings", "enable"), new XElement("Nullable", "enable"));
        items.Add(Include("FrameworkReference", "Microsoft.NETCore.App"));
        XElement PackageRef(string name) => new("PackageReference", new XAttribute("Include", name), new XAttribute("Version", SupportVersion));
        items.Add(Support.Except(names).Select(PackageRef));
        if (forms != null)
        {
            var extensions = PackageRef("System.Windows.Extensions");
            extensions.SetAttributeValue("ExcludeAssets", "all");
            items.Add(extensions);
            properties.Add(new XElement("DefineConstants", "$(DefineConstants);COMBINED"));
            Copy(Combine(Graph, "WinFormsConsumer.cs.txt"), Combine(app, "Forms.cs"));
        }
        else
        {
            var access = PackageRef("Microsoft.Private.Winforms");
            access.SetAttributeValue("GeneratePathProperty", true);
            access.SetAttributeValue("ExcludeAssets", "all");
            items.Add(access, XElement.Parse("""<Reference Include="Accessibility" Private="true" HintPath="$(PkgMicrosoft_Private_Winforms)/lib/net11.0/Accessibility.dll" />"""));
        }
        foreach (string name in names.Concat(WpfReferences))
        {
            string role = names.Contains(name) ? "formsRef" : "ref";
            items.Add(new XElement("Reference", new XAttribute("Include", name), new XAttribute("HintPath", $"assets/{role}/{Ref}{name}.dll"), new XAttribute("Private", true)));
        }
        foreach (string file in contract.Native.Keys) items.Add(Content("assets/runtime/" + Native + file, file));
        foreach (string owner in contract.Satellites)
        foreach (string culture in contract.Cultures)
        {
            string member = $"{culture}/{owner}.resources.dll";
            items.Add(Content("assets/runtime/" + Lib + member, member));
        }
        if (forms != null)
        {
            items.Add(Content("assets/source.assets.json", "source.assets.json"));
            foreach (string file in runtime.Where(p => p.Contains('/'))) items.Add(Content("assets/formsRuntime/" + Lib + file, file));
        }
        items.Add(Content("assets/wpf.selection.json", "wpf.selection.json"));
        File.WriteAllText(Combine(app, "WpfApp.csproj"), project + "\n");

        // Compile against references but give the host only the app-local implementations.
        var products = contract.Managed.Concat(names);
        var copies = new XElement("ItemGroup", Remove("ReferenceCopyLocalPaths", products), Remove("ReferenceDependencyPaths", products));
        foreach (string name in contract.Managed)
        {
            string path = "$(MSBuildProjectDirectory)/assets/runtime/" + Lib + name + ".dll";
            copies.Add(Include("ReferenceCopyLocalPaths", path));
            if (!WpfReferences.Contains(name))
                copies.Add(new XElement("ReferencePath", new XAttribute("Include", path), new XAttribute("CopyLocal", true),
                    new XAttribute("Private", true), new XAttribute("ReferenceSourceTarget", "ResolveAssemblyReference"), new XAttribute("IncludeRuntimeDependency", true)));
        }
        copies.Add(names.Select(name => Include("ReferenceCopyLocalPaths", "assets/formsRuntime/" + Lib + name + ".dll")));
        var mappings = Read<JsonObject>(Combine(fixture, "mapping.json"));
        var config = mappings["projects"]!["WpfApp/WpfApp.csproj"]!;
        config["outputFiles"] = new JsonArray(Output);
        config["documents"] = new JsonObject { ["WpfApp/Directory.Build.targets"] = Targets(app, names, "assets/formsRef/ref/net11.0", copies) };
        Write(Combine(work, "mappings.json"), mappings);
        Pin(work, SdkRc);
        File.AppendAllText(Combine(work, "BUILD.bazel"), (forms == null ? Sync : "") + $"""
            msbuild_sync(name="sync",projects=["WpfApp/WpfApp.csproj"],mappings="mappings.json",package_lock="@wpf_graph//:wpf_packages",qualification="auto",inputs={Encode(inputs)})
            """ + "\n");
    }
}
