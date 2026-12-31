using System.Text.Json;
using System.Text.Json.Nodes;

namespace RulesMSBuild.ProjectSync;

// Expand the reviewed Linux runtime selection into ordinary ProjectSync mappings.
// Only product roots and upstream build conventions are known here. ProjectSync
// discovers project references, compiler inputs and configurations from source.
internal static class RuntimeMappings
{
    private static readonly string[] Languages = ["cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant"];

    private static JsonObject Read(string path) =>
        JsonNode.Parse(File.ReadAllBytes(path), documentOptions: new()
        {
            AllowDuplicateProperties = false
        })!.AsObject();

    private static string[] Strings(JsonNode? node) => node!.Deserialize<string[]>()!;

    internal static string[] Write(string recipe, string outputs, string destination, string common)
    {
        var mapping = Read(common);
        var linux = mapping["linux"]!;
        mapping.Remove("linux");
        var release = Read(recipe);
        var version = release["version"]!.GetValue<string>();
        var framework = "net" + Version.Parse(version).ToString(2);
        var defaults = mapping["projectDefaults"]!;
        var architecture = release["architecture"]?.GetValue<string>();
        if (architecture is not ("arm64" or "x64"))
        {
            throw new InvalidDataException("Expected a Linux runtime architecture");
        }
        defaults["properties"]!["TargetArchitecture"] = architecture;
        defaults["properties"]!["TargetOS"] = "linux";
        // eng/illink.targets uses this to preserve the compiler's mapped PDB
        // path when ILLink rewrites the runtime assemblies and their symbols.
        defaults["properties"]!["DeterministicSourcePaths"] = "true";
        defaults["preparedRestore"] = true;
        defaults["referenceBoundary"] = true;
        defaults["inputItems"]!["RdXmlFile"] = new JsonArray();
        defaults["inputItems"]!["AsnXml"] = new JsonArray();
        var evaluation = Strings(defaults["evaluationItems"]).Concat(Strings(linux["evaluationItems"]))
            .Concat(Strings(release["evaluationItems"])).ToArray();
        defaults["evaluationItems"] = JsonSerializer.SerializeToNode(evaluation);

        var documents = defaults["documents"]!;
        foreach (var (path, doc) in linux["documents"]!.AsObject())
        {
            var binding = doc!.DeepClone().AsObject();
            if (binding.Remove("translations", out var folder))
            {
                binding["inputs"] = JsonSerializer.SerializeToNode(Languages.Select(lang => $"{folder}/Resources/xlf/Strings.{lang}.xlf"));
            }
            documents[path] = binding;
        }
        foreach (var (path, overrides) in release["documents"]!.AsObject())
        {
            var binding = documents[path] ??= new JsonObject();
            foreach (var (field, value) in overrides!.AsObject())
            {
                binding[field] = value!.DeepClone();
            }
        }

        // Outer builds dispatch inner builds and own neither linker output nor generators.
        defaults["frameworkOverrides"] = new JsonObject
        {
            [""] = new JsonObject { ["outputFiles"] = new JsonArray(), ["implementationDependencies"] = new JsonArray() }
        };
        var projects = new JsonObject();
        mapping["projects"] = projects;
        JsonNode Project(string path) => projects[path] ??= new JsonObject();
        JsonNode ForFramework(string path, string tfm) =>
            (Project(path)["frameworkOverrides"] ??= new JsonObject())[tfm] ??= new JsonObject();
        static string Library(string name) => $"src/libraries/{name}/src/{name}.csproj";
        foreach (var name in new[] { "System.Formats.Asn1", "System.Security.Cryptography" })
        {
            Project(Library(name))["temporaryDirectories"] = new JsonArray("$(IntermediateOutputPath)asnxml");
        }
        Project("src/libraries/Microsoft.VisualBasic.Core/src/Microsoft.VisualBasic.Core.vbproj")["referenceBoundary"] = false;
        Project(Library("System.Text.Json"))["implementationDependencies"] = JsonSerializer.SerializeToNode(
            documents.AsObject().Select(d => d.Key).Where(path => path.StartsWith("src/libraries/System.Text.Json/gen/", StringComparison.Ordinal)));
        var browser = Library("System.Net.NameResolution");
        documents.AsObject().Remove(browser, out var exclude);
        ForFramework(browser, framework + "-browser")["documents"] = new JsonObject { [browser] = exclude };
        void EvaluationItem(string path, string item) =>
            Project(path)["evaluationItems"] = JsonSerializer.SerializeToNode(evaluation.Append(item));
        EvaluationItem(Library("System.Net.Quic"), "_KnownRuntimeIdentiferPlatforms");
        foreach (var stub in Strings(linux["forwardedTypeStubs"]))
        {
            EvaluationItem("src/libraries/shims/stubs/" + stub + ".csproj", "ForwardedType");
        }

        var linker = Strings(defaults["outputFiles"]);
        void Outputs(string path, string tfm, IEnumerable<string> files) =>
            ForFramework(path, tfm)["outputFiles"] = JsonSerializer.SerializeToNode(linker.Concat(files));
        const string refPack = "artifacts/bin/microsoft.netcore.app.ref";
        foreach (var (path, assembly) in linux["analyzers"]!.AsObject())
        {
            const string dir = refPack + "/analyzers/dotnet/cs";
            List<string> files = [$"{dir}/{assembly}.dll", $"{dir}/{assembly}.pdb"];
            if (assembly!.ToString() == "Microsoft.Interop.JavaScript.JSImportGenerator")
            {
                EvaluationItem(path, "Folder");
            }
            else
            {
                files.AddRange(Languages.Select(lang => $"{dir}/{lang}/{assembly}.resources.dll"));
            }
            Outputs(path, "netstandard2.0", files);
        }

        // Upstream BinPlace destinations are shared by the runtime product,
        // targeting pack and test host. Shims without separate ref producers
        // publish their own reference assemblies.
        string runtime = $"artifacts/bin/runtime/{framework}-linux-Release-{architecture}";
        string reference = $"artifacts/bin/ref/{framework}";
        string pack = $"{refPack}/ref/{framework}";
        string host = $"artifacts/bin/testhost/{framework}-linux-Release-{architecture}/shared/Microsoft.NETCore.App/{version}";
        string product = $"artifacts/bin/microsoft.netcore.app.runtime.linux-{architecture}/Release/runtimes/linux-{architecture}/lib/{framework}";
        static IEnumerable<string> Copies(string name, IEnumerable<string> dirs, bool xml) =>
            dirs.SelectMany(dir => (xml ? new[] { "dll", "pdb", "xml" } : ["dll", "pdb"]).Select(ext => $"{dir}/{name}.{ext}"));
        foreach (var name in new[] { "Microsoft.Bcl.AsyncInterfaces", "Microsoft.Bcl.Memory" })
        {
            Outputs(Library(name), name == "Microsoft.Bcl.Memory" ? framework : "netstandard2.1", Copies(name, [reference, runtime], true));
        }
        var multi = Strings(linux["multiTarget"]).Concat(Strings(release["multiTarget"])).ToHashSet(StringComparer.Ordinal);
        var noRef = Strings(linux["noReferenceOutput"]).ToHashSet(StringComparer.Ordinal);
        var entries = new JsonObject();
        mapping["entryProperties"] = entries;
        foreach (var (key, output) in Read(outputs).OrderBy(row => row.Key, StringComparer.Ordinal))
        {
            var parts = key.Split('|');
            var path = parts[0];
            string name = Path.GetFileNameWithoutExtension(path);
            if (parts.Length != 2 || parts[1].Split('-')[0] != framework || output![1]!.ToString() != name + ".dll")
            {
                throw new InvalidDataException("Unexpected runtime framework producer: " + key);
            }
            var properties = new JsonObject { ["BuildAllProjects"] = "true" };
            entries.Add(path, properties);
            if (multi.Remove(name))
            {
                properties["TargetFramework"] = parts[1];
            }
            if (name == "System.Private.CoreLib")
            {
                Outputs(path, parts[1], [$"artifacts/bin/coreclr/linux.{architecture}.Release/PDB/System.Private.CoreLib.pdb"]);
                continue;
            }
            bool shim = path.StartsWith("src/libraries/shims/", StringComparison.Ordinal);
            List<string> dirs = [product, runtime, host];
            if (shim && name is not ("System" or "mscorlib" or "System.Data"))
            {
                dirs.AddRange([pack, reference]);
            }
            else if (!noRef.Contains(name) && name != "System.Data" && !name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal))
            {
                Outputs(path.Replace("/src/", "/ref/"), shim ? framework + "-linux" : framework,
                    [$"{pack}/{name}.dll", $"{reference}/{name}.dll"]);
            }
            Outputs(path, parts[1], Copies(name, dirs, !shim && name != "Microsoft.VisualBasic.Core"));
        }
        if (multi.Count != 0)
        {
            throw new InvalidDataException("Missing multi-target producers: " + string.Join(", ", multi));
        }
        File.WriteAllText(destination, mapping.ToJsonString());
        return entries.Select(pair => pair.Key).ToArray();
    }
}
