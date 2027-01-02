internal static partial class Preparation
{
    static void Contract(List<string> args)
    {
        var platform = Option(args, "--platform") ?? "osx-arm64";
        var bindings = Option(args, "--reference-bindings");
        bool restore = args.Remove("--prepared-restore"), resolve = args.Remove("--resolve-references");
        Require(args.Count == 1 && platform is "osx-arm64" or "linux-arm64" or "linux-x64", "Expected contract OUTPUT [--platform PLATFORM]");
        Require(bindings is null || (!resolve && platform == "linux-arm64"), "Reference inventory requires linux-arm64 without --resolve-references");
        Write(args[0], ExpandContract(platform, restore, resolve, bindings));
    }

    static void Merge(JsonNode target, JsonNode source)
    {
        foreach (var (key, value) in source.AsObject())
            target[key] = value?.DeepClone();
    }

    static JsonNode Project(JsonNode mapping, string path)
    {
        if (mapping["projects"]![path] is { } found)
            return found;
        var binding = mapping["projectDefaults"]!.DeepClone().AsObject();
        binding.Remove("properties");
        mapping["projects"]![path] = binding;
        return binding;
    }

    static IEnumerable<JsonNode> Bindings(JsonNode mapping)
    {
        yield return mapping["projectDefaults"]!;
        foreach (var pair in mapping["projects"]?.AsObject() ?? [])
            yield return pair.Value!;
    }

    static IEnumerable<JsonNode> Variants(JsonNode binding)
    {
        yield return binding;
        foreach (var pair in binding["frameworkOverrides"]?.AsObject() ?? [])
            yield return pair.Value!;
    }

    static JsonNode Framework(JsonNode binding, string framework)
    {
        if (binding["frameworkOverrides"]?[framework] is { } existing)
            return existing;
        var configured = binding.DeepClone().AsObject();
        configured.Remove("frameworkOverrides");
        (binding["frameworkOverrides"] ??= new JsonObject())[framework] = configured;
        return configured;
    }

    static JsonObject RuntimeOutputs(string platform)
    {
        var manifest = Read(Combine(Upstream, "runtime_outputs.json"));
        var projects = platform.StartsWith("linux-", StringComparison.Ordinal)
            ? Read(Combine(Upstream, "runtime_linux_outputs.json")) : manifest["projects"]!.AsObject();
        var parts = platform.Split('-');
        var cultures = Strings(manifest["cultures"]);
        var outputs = new JsonObject();
        foreach (var (project, frameworks) in projects)
        {
            var variants = new JsonObject();
            foreach (var (framework, template) in frameworks!.AsObject())
            {
                string key = template!.GetValue<string>();
                string[] fragments = manifest["groups"]![key] is { } group ? Strings(group) : [key];
                var paths = new JsonArray();
                foreach (string fragment in fragments)
                foreach (string pattern in Strings(manifest["templates"]![fragment] ?? throw new InvalidDataException(fragment)))
                {
                    var path = pattern.Replace("{name}", GetFileNameWithoutExtension(project)).Replace("{os}", parts[0]).Replace("{arch}", parts[1]);
                    foreach (var culture in path.Contains("{culture}") ? cultures : [""])
                        paths.Add("artifacts/bin/" + path.Replace("{culture}", culture));
                }
                variants[framework] = paths;
            }
            outputs[project] = variants;
        }
        return outputs;
    }

    static JsonObject ExpandContract(string platform, bool restore, bool resolve, string? bindings = null)
    {
        bool linux = platform != "osx-arm64";
        var mapping = Read(Combine(Root, "msbuild/source_runtime/mappings.json"));
        mapping.Remove("linux");
        var defaults = mapping["projectDefaults"]!;
        if (linux)
        {
            defaults["properties"]!["TargetOS"] = "linux";
            defaults["properties"]!["TargetArchitecture"] = platform[6..];
            // Match SourceTools.RuntimeMappings. ILLink otherwise replaces the
            // compiler's mapped PDB path with the absolute sandbox path.
            defaults["properties"]!["DeterministicSourcePaths"] = "true";
            foreach (string name in new[] { "ManagedProjectToBuild", "MonoAotCrossCompiler", "SetScriptCommands", "AnyProject", "NonNetCoreAppProject" })
                defaults["evaluationItems"]!.AsArray().Add(name);
            Merge(defaults["documents"]!, Read(Combine(Upstream, "runtime_test_documents.json")));
            defaults["inputItems"]!["RdXmlFile"] = new JsonArray();
        }
        AddDocuments(defaults["documents"]!, linux);
        defaults["inputItems"]!["AsnXml"] = new JsonArray();
        defaults["evaluationItems"]!.AsArray().Add("DefaultReferenceExclusion");
        if (restore)
            defaults["preparedRestore"] = true;

        mapping["projects"] = new JsonObject();
        var outputs = RuntimeOutputs(platform);
        foreach (var (project, frameworks) in outputs)
        {
            var binding = Project(mapping, project);
            foreach (var (framework, paths) in frameworks!.AsObject())
            {
                var variant = binding;
                if (framework != "")
                {
                    variant = binding.DeepClone();
                    (binding["frameworkOverrides"] ??= new JsonObject())[framework] = variant;
                }
                foreach (var path in paths!.AsArray())
                    variant["outputFiles"]!.AsArray().Add(path!.ToString());
            }
        }

        // ASN transforms compare generated C# with source. The scratch files aren't compiler inputs.
        foreach (string library in new[] { "System.Security.Cryptography", "System.Formats.Asn1" })
            foreach (var variant in Variants(Project(mapping, Library(library))))
                variant["temporaryDirectories"] = new JsonArray("$(IntermediateOutputPath)asnxml");
        if (linux)
            LinuxProjects(mapping);

        if (bindings != null)
        {
            var refs = Read(bindings);
            Require((string?)refs["sdkVersion"] == SdkVersion && (int?)refs["compiledNodes"] == 481 &&
                (int?)refs["configuredNodes"] == 543, "Unreviewed reference inventory");
            foreach (var (path, configurations) in refs["projects"]!.AsObject())
                foreach (var config in configurations!.AsArray())
                    Merge(Framework(Project(mapping, path), config!["framework"]!.ToString()), config["bindings"]!);
        }
        if (resolve)
        {
            foreach (var variant in Bindings(mapping).SelectMany(Variants))
            {
                variant["referenceBoundary"] = true;
                foreach (string name in new[] { "compilerReference", "compilerReferences", "compilerReferencesComplete", "dependencyCopies" })
                    variant.AsObject().Remove(name);
            }
        }
        const string vb = "src/libraries/Microsoft.VisualBasic.Core/src/Microsoft.VisualBasic.Core.vbproj";
        foreach (var variant in Variants(Project(mapping, vb)))
        {
            variant["referenceBoundary"] = false;
            variant["documents"]![vb] = Document("725b28b562ac95a065e7b92aff977b7e1f4f9703bac217546f91bc54be140d76",
                ["src/libraries/Microsoft.VisualBasic.Core/src/ILLink/ILLink.Descriptors.Windows.xml"]);
        }
        BindOuterOutputs(mapping);
        return mapping;
    }

    static void BindOuterOutputs(JsonNode mapping)
    {
        // Outer builds dispatch inner builds. They don't own linker outputs or compiler tools.
        const string linker = "@(ILLinkSubstitutionsXmls->WithMetadataValue('Filename', 'ILLink.Resources.Substitutions'))";
        foreach (var binding in Bindings(mapping))
        {
            if (binding["outputFiles"] is not JsonArray files || !files.Any(path => path?.ToString() == linker))
                continue;
            var outer = binding.DeepClone().AsObject();
            outer.Remove("properties");
            outer.Remove("frameworkOverrides");
            outer["outputFiles"] = new JsonArray(files.Where(path => path?.ToString() != linker).Select(path => path?.DeepClone()).ToArray());
            outer["implementationDependencies"] = new JsonArray();
            (binding["frameworkOverrides"] ??= new JsonObject())[""] = outer;
        }
    }
}
