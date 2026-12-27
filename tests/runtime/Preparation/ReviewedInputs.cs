using System.Text.Json;
using System.Text.Json.Nodes;

internal static partial class Preparation
{
    const string JsonGenerator = "src/libraries/System.Text.Json/gen/System.Text.Json.SourceGeneration.Roslyn";
    static string Library(string name) => $"src/libraries/{name}/src/{name}.csproj";

    static JsonNode Document(string sha256, string[] inputs, string[]? targets = null, string[]? tasks = null) =>
        JsonSerializer.SerializeToNode(new { sha256, targets = targets ?? [], tasks = tasks ?? [], inputs })!;

    // Authored inputs discovered inside targets instead of evaluated file items.
    static void AddDocuments(JsonNode docs, bool linux)
    {
        if (linux)
            docs[Library("System.Runtime.InteropServices")] = Document("d2211022a663a767f971105013f896ded556304d441e970bdaaeb70ebeed1061",
                ["src/libraries/System.Runtime.InteropServices/src/CompatibilitySuppressions.xml"]);
        docs[Library("System.Linq")] = Document("88c4fbf7cfb16c9ecdd59bdeec0255390493b075d78bced3559bc23c24eef8a5",
            ["src/libraries/System.Linq/src/ILLink/ILLink.Descriptors.xml"]);
        docs[Library("System.Diagnostics.DiagnosticSource")] = Document("97d33339566e0a80f833fd58f5f7010d2d3a1a1afeeff4fb4f1d014ca5265ac1",
            ["src/libraries/System.Diagnostics.DiagnosticSource/src/ThisAssembly.cs.in"], ["_GenerateThisAssemblyInfo"]);

        string[] languages = ["cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant"];
        string[] Translations(string path) => languages.Select(language => $"{path}/Resources/xlf/Strings.{language}.xlf").ToArray();
        const string gen = "src/libraries/System.Runtime.InteropServices/gen";
        foreach (var (name, digest) in new Dictionary<string, string>
        {
            ["ComInterfaceGenerator"] = "34459bd522f5178b97059a2847099199b0ebed15b059ddac90c480f09e01026f",
            ["LibraryImportGenerator"] = "48b5cec5bb4db0fb9e9bb2cc7e6c5390f9767e75e2c188d1cd6e24f548e8258a",
            ["DownlevelLibraryImportGenerator"] = "d10e1444668f7e19a9b2f4cb5c2f01585d9548b562b44453d31a0a9619130962",
            ["Microsoft.Interop.SourceGeneration"] = "469e452d8e496806630e140b1769a8e3d433b4f1d0ee3cfd90892f92a709457e",
        })
            docs[$"{gen}/{name}/{name}.csproj"] = Document(digest, Translations(gen + "/Common"));

        foreach (var (version, digest) in new Dictionary<string, string>
        {
            ["3.11"] = "87631a718a7e46cc2123befe01384f90193c4d4157d182646c4925cfd5129528",
            ["4.0"] = "a82133743ef0db8beae1ad4cd39635176a76d4df9de22ffd239709cd91a90656",
            ["4.4"] = "518aae0fa687ec52580b0058abac7486ed0efc1bca35ce2b700dfb9f7574dac2",
        })
            docs[JsonGenerator + version + ".csproj"] = Document(digest, Translations("src/libraries/System.Text.Json/gen"));

        const string asn = "src/libraries/Common/src/System/Security/Cryptography/Asn1/";
        docs[asn + "AsnXml.targets"] = Document("4bb2ccaa6166a28428b8de6e743bb1a3318d5a0a92e24d79ca501d09feac754a",
            [asn + "asn.xslt"], ["CompileAsn"], ["CompareFilesIgnoreLineEndings"]);
    }

    static void LinuxProjects(JsonNode mapping)
    {
        // Json consumes only the net10 Pipelines reference and builds generators alongside it.
        var json = Project(mapping, Library("System.Text.Json"));
        foreach (var variant in Variants(json))
        {
            variant["referenceBoundary"] = true;
            variant["implementationDependencies"] = new JsonArray(JsonGenerator + "3.11.csproj", JsonGenerator + "4.0.csproj", JsonGenerator + "4.4.csproj");
        }
        const string artifact = "artifacts/bin/System.IO.Pipelines/ref/$(Configuration)/net10.0/System.IO.Pipelines.dll";
        Framework(json, "net10.0")["compilerReferences"] = new JsonObject
        {
            [Library("System.IO.Pipelines")] = artifact,
            ["src/libraries/System.IO.Pipelines/ref/System.IO.Pipelines.csproj"] = artifact,
        };

        foreach (var (name, digest, file) in new[]
        {
            ("System.Net.Quic", "7f388295fe9b0043f8359ba6f8048c78df4c518849cf28ba5506958019c66f4d", "ExcludeApiList.PNSE.txt"),
            ("System.Linq.Expressions", "dc256466b2f17341ea82debb94ba9bf7f7a54586da7699c2bf8824cd555bb18f", "CompatibilitySuppressions.xml"),
            ("System.Net.Security", "98ebdd8a237a7a622a7673cfd81e2e83720aab5bb7a9ec7080c38774fe520867", "ExcludeApiList.PNSE.txt"),
            ("System.Collections.Specialized", "cc51f6d28ce66b7ad9a6ceef8ab6bbd5176c71af179f0570ac6f40e921df017f", "CompatibilitySuppressions.xml"),
        })
        {
            foreach (var variant in Variants(Project(mapping, Library(name))))
            {
                if (name == "System.Net.Quic")
                    variant["evaluationItems"]!.AsArray().Add("_KnownRuntimeIdentiferPlatforms");
                variant["documents"]![Library(name)] = Document(digest, [$"src/libraries/{name}/src/{file}"]);
            }
        }
        var browser = Library("System.Net.NameResolution");
        Framework(Project(mapping, browser), "net10.0-browser")["documents"]![browser] =
            Document("d37182c9f228d8176df5d88719692195596e6cead3002d2e5e7a2c7044d51bc0",
                ["src/libraries/System.Net.NameResolution/src/ExcludeApiList.PNSE.Browser.txt"]);

        // ForwardedType contains authored names, not paths.
        const string stubs = "src/libraries/shims/stubs/";
        string[] shims = [
            "Microsoft.Win32.SystemEvents", "System.CodeDom", "System.Configuration.ConfigurationManager",
            "System.Data.Odbc", "System.Data.OleDb", "System.Data.SqlClient", "System.Diagnostics.EventLog",
            "System.Diagnostics.PerformanceCounter", "System.Drawing.Common", "System.IO.Packaging", "System.IO.Ports",
            "System.Runtime.Serialization.Schema", "System.Security.Cryptography.Pkcs", "System.Security.Cryptography.ProtectedData",
            "System.Security.Cryptography.Xml", "System.Security.Permissions", "System.ServiceModel.Syndication",
            "System.ServiceProcess.ServiceController", "System.Windows.Extensions"
        ];
        foreach (string shim in shims)
        {
            foreach (var variant in Variants(Project(mapping, stubs + shim + ".csproj")))
            {
                variant["documents"]![stubs + "Directory.Build.targets"] =
                    Document("33bd774981a6196c9622fa042ec89c43ca7da97bc60e972687d346c6c86d42aa", [], ["CreateCompileSourceForForwardedTypes"]);
                variant["evaluationItems"]!.AsArray().Add("ForwardedType");
            }
        }
        const string generator = "src/libraries/System.Runtime.InteropServices.JavaScript/gen/JSImportGenerator/JSImportGenerator.csproj";
        foreach (var variant in Variants(Project(mapping, generator)))
        {
            variant["evaluationItems"]!.AsArray().Add("Folder");
            variant["documents"]![generator] = Document("ba17878f95c3c8059ec58ad2b8fbd84e0e34e4af3fedccd1df49211fc0353d3c", []);
        }
    }
}
