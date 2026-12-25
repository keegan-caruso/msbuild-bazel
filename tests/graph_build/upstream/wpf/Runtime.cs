#:property PublishAot=false
#:property UseAppHost=false
// Prepare the optional full graph in the pinned source tree extracted by Build.cs.
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using static System.IO.Path;

if (args.Length is < 2 or > 3) throw new ArgumentException("Expected fresh source root, base mappings and optional WPF commit");
const string defaultCommit = "ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f";
var commit = args.Length == 3 ? args[2] : defaultCommit;
var mappingPath = GetFullPath(args[1]);
var map = JsonNode.Parse(File.ReadAllText(mappingPath))!;
Directory.SetCurrentDirectory(args[0]);
const string baseDir = "src/Microsoft.DotNet.Wpf/";
const string src = baseDir + "src/";
const string tools = "eng/WpfArcadeSdk/tools/";
const string gfx = src + "WpfGfx/";
const string forwarder = src + "DirectWriteForwarder/DirectWriteForwarder.vcxproj";
var properties = XDocument.Load(tools + "ShippingProjects.props").Root!.Element("PropertyGroup")!;
string[] Names(string name) => properties.Element(name)!.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var shipping = Names("ExternalShippingProjects").Except(Names("WindowsDesktopSdkProject")).Append("PresentationNative").ToArray();
var projects = Directory.GetFiles(baseDir, "*.*proj", SearchOption.AllDirectories)
    .Where(p => GetExtension(p) is ".csproj" or ".vcxproj")
    .Select(p => p.Replace('\\', '/')).ToLookup(p => GetFileNameWithoutExtension(p));
string Project(string name) => projects[name].Single();
if (shipping.Length != 34) throw new InvalidDataException("Expected 29 managed and five native owners");

// Use one entry for the desktop host. Leave the individual upstream projects
// unchanged. NoTargets is pinned in WPF's global.json.
var root = new XElement("Project", new XAttribute("Sdk", "Microsoft.Build.NoTargets"),
    new XElement("PropertyGroup", new XElement("TargetFramework", "net11.0"), new XElement("EnableDefaultItems", "false")),
    new XElement("ItemGroup", shipping.Select(name => new XElement("ProjectReference",
        new XAttribute("Include", "../" + Project(name)), new XAttribute("ReferenceOutputAssembly", "false")))));
Directory.CreateDirectory("driver");
using (var driver = File.Open("driver/Runtime.proj", FileMode.CreateNew)) root.Save(driver);

// Preserve the original targets. Make the native projects use just their
// CppHelper restore, spell the TabLib path as archived, and perform the
// missing internal project's package substitution before graph evaluation.
// EnsureWpfProjectReference normally performs that last step at target time.
using (var writer = new StreamWriter(File.Open(baseDir + "Directory.Build.targets", FileMode.CreateNew)))
    writer.Write("""
        <Project>
          <Import Project="../../Directory.Build.targets" />
          <Import Project="NativeVersion.targets" Condition="'$(MSBuildProjectExtension)' == '.vcxproj' And '$(CLRSupport)' == 'false'" />
          <PropertyGroup Condition="'$(MSBuildProjectExtension)' == '.vcxproj' And '$(CLRSupport)' == 'false'">
            <RestoreProjectStyle>Unknown</RestoreProjectStyle>
          </PropertyGroup>
          <ItemGroup Condition="'$(MSBuildProjectName)' == 'PenImc'">
            <ProjectReference Remove="$(WpfSourceDir)PenImc\TabLib\TabLib.vcxproj" />
            <ProjectReference Include="$(WpfSourceDir)PenImc\tablib\TabLib.vcxproj" Project="{8f91eb3a-c530-4cea-90bf-afc8165b6456}" />
          </ItemGroup>
          <ItemGroup Condition="'$(MSBuildProjectName)' == 'wpfgfx' And !Exists('$(WpfGraphicsPath)core\sw\bilinearspan\bilinearspan.vcxproj')">
            <ProjectReference Remove="$(WpfGraphicsPath)core\sw\bilinearspan\bilinearspan.vcxproj" />
            <MicrosoftDotNetWpfGitHubReference Include="bilinearspan" />
          </ItemGroup>
        </Project>
        """);

// Arcade needs this target on native projects. The source archive has
// no .git directory, so supply its verified revision directly.
const string version = baseDir + "NativeVersion.targets";
using (var writer = new StreamWriter(File.Open(version, FileMode.CreateNew)))
    writer.Write($$"""
        <Project>
          <Target Name="InitializeSourceControlInformationFromSourceControlManager">
            <PropertyGroup>
              <SourceRevisionId>{{commit}}</SourceRevisionId>
            </PropertyGroup>
          </Target>
        </Project>
        """);

// WpfGfx initial targets write shader binaries, WPP traces and processed
// includes even for NuGet traversal. Restrict the empty overrides to native
// restore. The desktop Build sees the original definitions on a fresh graph.
const string restoreOnly = gfx + "RestoreOnly.targets";
using (var writer = new StreamWriter(File.Open(gfx + "Directory.Build.targets", FileMode.CreateNew)))
    writer.Write("""
        <Project>
          <Import Project="../../Directory.Build.targets" />
          <Import Project="RestoreOnly.targets"
                  Condition="'$(_BazelCppRestore)' == 'true' And '$(MSBuildProjectExtension)' == '.vcxproj' And '$(CLRSupport)' == 'false'" />
        </Project>
        """);
string[] generators = ["CopyGeneratedIncludeFilesToIntermediateFolder", "TraceWpp", "GenerateShaderAssemblies", "CopyResourceFile"];
using (var writer = File.Open(restoreOnly, FileMode.CreateNew))
    new XElement("Project", generators.Select(name => new XElement("Target", new XAttribute("Name", name)))).Save(writer);

var defaults = map["projectDefaults"]!;
var documents = defaults["documents"]!.AsObject();
var bindings = map["projects"]!.AsObject();
var helpers = map["cppCliHelpers"]!.AsObject();
// Validate every native project output, including all 25 static libraries.
// The upstream target names do not always match the VC project names.
bindings[forwarder]!["outputFiles"] = new JsonArray("$(TargetPath)");
var items = bindings[forwarder]!["evaluationItems"]!.AsArray();
foreach (var item in new[] { "AdditionalLinkerInputs", "AdditionalRedistFile", "MicrosoftDotNetWpfGitHubReference" })
    items.Add(item);
defaults["inputItems"] = new JsonObject { ["Page"] = new JsonArray("Generator", "GenerateTheme"),
    ["Resource"] = bindings[Project("PresentationCore")]!["inputItems"]!["Resource"]!.DeepClone() };
foreach (var name in new[] { "Midl", "Shader", "ResourceCompile" })
    defaults["inputItems"]![name] = new JsonArray();

// Pin audited SHA-256 digests for upstream WPF target and localized project
// documents so archive changes cannot bypass ProjectSync document review.
var pinnedDigests = new Dictionary<string, string>(StringComparer.Ordinal)
{
    [tools + "GenerateModuleDefinitionFile.targets"] = "8c587cac29329d2b807faa3ae1fb2bfed4684b0f5fc8e32a99f671efe3774b88",
    [gfx + "Graphics.props"] = "5934a686dd6d551853916b7aa00fa1bd59be1a56455237c62b9148af346ae2f0",
    [gfx + "core/av/av.targets"] = "aaa2c44e39246a98d526f30fab052f9119153a6a98be4c9b5966e5168e343e9c",
    [gfx + "core/hw/ShaderAssemblies.targets"] = "8d94ad888e28656b1257c259052b84d246b53379c8acd06f4da54b24ccb0b2cd",
    [Project("PresentationNative")] = "94ad22db600478f13e77a673862257809d25baa3ba7bcee167f011e89d1922f5",
    [Project("System.Printing")] = "53c47da6b53a44ed100554c596fee09bc22fcecc94a541f04f5eba1e1b0a76fe",
    [Project("PresentationUI")] = "7ec8eee6b71fda194634732c07129fd31177021d1faf195044d6ed3e0fc91ead",
    [Project("System.Xaml")] = "1b99f0e8e50d95062adde4ce3756aa682b65a1e5c6c6ee687bcd01e75eaf26b8",
    [Project("PresentationCore")] = "d09b462b0e09a0232e48637255111a948d6cc2c3c58e442aa0b814690cfa6064",
    [Project("PresentationFramework")] = "74605d610b721e7d57e28d5cccff618f11f08a66f069bdecaf7293c537ab5842",
    [Project("ReachFramework")] = "aba70b713a8afe4e47041edbd3a69e7631da856a358471d7e40015bb51eb4735",
    [Project("UIAutomationClient")] = "af7fb1155e63bb6fcf5e4eed3524c90bbab367c35bb78e8f45fec56b39c76985",
    [Project("UIAutomationClientSideProviders")] = "b43ebf9150124f58185ae717a826bcfa1b6a99403a990f2cdc89faaaafba3b32",
    [Project("UIAutomationProvider")] = "85a9fe3b7a35ebbfc651c4f8b40039452db529287e6045ec00ee6ee1950ab946",
    [Project("UIAutomationTypes")] = "79f71d619ec4b655e8ebdd043ee99b85fae140de12a0405d6ba3b109e7d4689b",
    [Project("WindowsBase")] = "0862d8153257555c3aecbd6e7c4aa4085dbb355c55772c309e06a3f1f1bc74e2",
    [Project("System.Windows.Input.Manipulations")] = "1bc53298b56990bdcba572498fab81a0a6491d89afd0cca8a438ae1eec1ced13",
    [Project("System.Windows.Controls.Ribbon")] = "489cb41f4a0d948ba59ab5a7ad24a6235fd6c4b68040230ecdc22e5a23a91c3f",
    [Project("WindowsFormsIntegration")] = "ea959fbe107eee25fe22043f844759c569b69cdf569853e03abe6b5a766177e2",
};
void Document(string path, bool generated, params string[] targets)
{
    var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    if (!generated)
    {
        if (!pinnedDigests.TryGetValue(path, out var expected))
            throw new InvalidDataException("Missing pinned SHA-256 for reviewed WPF document: " + path);
        if (actual != expected)
            throw new InvalidDataException($"Reviewed WPF document digest mismatch for {path}: expected {expected}, got {actual}");
    }
    documents.Add(path, JsonSerializer.SerializeToNode(new {
        sha256 = actual, targets,
        tasks = Array.Empty<string>(), inputs = Array.Empty<string>()
    }));
}
Document(tools + "GenerateModuleDefinitionFile.targets", false, "GenerateModuleDefinitionFile", "IncludeModuleDefinitionInputFileInCompilationListInVSBuild",
    "GenerateModuleDefinitionFileInVSBuild", "CleanTemporaryModuleFile");
Document(restoreOnly, true, generators);
Document(version, true, "InitializeSourceControlInformationFromSourceControlManager");
Document(gfx + "Graphics.props", false, "CopyGeneratedIncludeFilesToIntermediateFolder", "D3DXUsageWarning");
documents[gfx + "Graphics.props"]!["inputs"] = new JsonArray(
    gfx + "include/processed/wgx_av_types.cs", gfx + "include/processed/wgx_core_types.cs");
Document(gfx + "core/av/av.targets", false, "TraceWpp");
Document(gfx + "core/hw/ShaderAssemblies.targets", false, "GenerateShaderAssemblies", "CopyResourceFile");
Document(Project("PresentationNative"), false, "DiscoverPresentationNativeSourcePath");
Document(Project("System.Printing"), false, "AddDefineReferences", "CopySystemPrintingReferenceAssemblyToReferenceAssemblyDir", "Pack",
    "InitializeSourceControlInformationFromSourceControlManager", "CreateManifestResourceNames");
Document(Project("PresentationUI"), false, "AfterBuild");
documents[Project("PresentationUI")]!["inputs"]!.AsArray().Add(src + "PresentationUI/ThemeGenerator.pl");

// Documents.resx references these images as external ResXFileRef entries.
int images = 0;
foreach (var file in Directory.GetFiles(src + "PresentationUI/Resources").Order(StringComparer.Ordinal))
    if (GetExtension(file).ToLowerInvariant() is ".png" or ".ico")
    {
        documents[Project("PresentationUI")]!["inputs"]!.AsArray().Add(file.Replace('\\', '/'));
        images++;
    }
if (images != 14) throw new InvalidDataException($"Expected 14 PresentationUI images, found {images}");

string[] native = ["VCRuntime", "D3DCompiler", "PresentationNative", "PenImc", "TabLib", "OSVersionHelper",
    "wpfgfx", "api", "av", "common", "Compiler", "Collector", "PixelShader", "util", "Platform", "resources", "DllUtil",
    "Geometry", "DebugLib", "effects", "DynamicCall", "hw", "glyph", "meta", "scanop", "shared", "sw", "targets", "uce", "UtilLib"];
var cpp = documents[tools + "Wpf.Cpp.targets"]!["inputs"]!.AsArray();
cpp.Add(restoreOnly);
// The resource compiler opens these extra files from PenImc.rc and wpf-etw.rc.
cpp.Add(src + "PenImc/dll/PenIMC.manifest");
cpp.Add(src + "Shared/Tracing/resources/MSG00001.bin");
cpp.Add(src + "Shared/Tracing/resources/wpf-etwTEMP.BIN");
foreach (var name in native.Append("System.Printing"))
{
    var owner = Project(name);
    bindings[owner] = bindings[forwarder]!.DeepClone();
    var helper = helpers[forwarder]!.DeepClone();
    helper["project"] = $"artifacts/obj/{name}/x64/Release/" + (name == "System.Printing"
        ? "net11.0/CppCliSupport/CppClrSupport_System.Printing.csproj"
        : $"CppSupport/CppSupport_{name}.csproj");
    if (name != "System.Printing")
        helper["sha256"] = "f11b18e3dff7eb38cf3c411df2313570d7b649b9e86108b2a4e5d4e7f5d83da4";
    helpers.Add(owner, helper);
    cpp.Add(owner[..(owner.LastIndexOf('/') + 1)] + $"packages.{name}.lock.json");
}

// ClCompile alone does not cover includes, linker scripts, WPP configuration
// or shader templates. Declare those inputs from the verified archive.
foreach (var dir in new[] { gfx, src + "Shared", src + "PenImc", src + "System.Printing/CPP", tools + "WppConfig" })
    foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        if (dir.EndsWith("WppConfig") || GetExtension(file).ToLowerInvariant() is
            ".h" or ".hpp" or ".hxx" or ".inc" or ".inl" or ".def" or ".rc" or ".rc2" or ".ini" or ".idl" or ".rgs" or ".fx" or ".c" ||
            file.Replace('\\', '/').Contains("/CPP/src/GDIExporter/"))
            cpp.Add(file.Replace('\\', '/'));

int translations = 0;
foreach (var name in shipping)
{
    var project = Project(name);
    var dir = Combine(GetDirectoryName(project)!, "Resources/xlf");
    if (!Directory.Exists(dir)) continue;
    if (!documents.ContainsKey(project)) Document(project, false);
    foreach (var file in Directory.GetFiles(dir, "*.xlf").Order(StringComparer.Ordinal))
    {
        documents[project]!["inputs"]!.AsArray().Add(file.Replace('\\', '/'));
        translations++;
    }
}
if (translations != 182) throw new InvalidDataException("Expected 14 localization inputs per culture");
Console.WriteLine($"Selected {shipping.Length} owners, {helpers.Count} VC helpers, {translations} localization inputs");
File.WriteAllText(mappingPath, map.ToJsonString());
