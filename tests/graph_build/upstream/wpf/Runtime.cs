#:property PublishAot=false
#:property UseAppHost=false
// Prepare the optional full graph in the pinned source tree extracted by Build.cs.
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using static System.IO.Path;

if (args.Length != 2) throw new ArgumentException("Expected fresh source root and base mappings");
var map = JsonNode.Parse(File.ReadAllText(args[1]))!;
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
    writer.Write("""
        <Project>
          <Target Name="InitializeSourceControlInformationFromSourceControlManager">
            <PropertyGroup>
              <SourceRevisionId>ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f</SourceRevisionId>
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

// Add seven reviewed target documents from the verified archive and bind localization inputs below.
void Document(string path, params string[] targets)
{
    documents.Add(path, JsonSerializer.SerializeToNode(new {
        sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))), targets,
        tasks = Array.Empty<string>(), inputs = Array.Empty<string>()
    }));
}
Document(tools + "GenerateModuleDefinitionFile.targets", "GenerateModuleDefinitionFile", "IncludeModuleDefinitionInputFileInCompilationListInVSBuild",
    "GenerateModuleDefinitionFileInVSBuild", "CleanTemporaryModuleFile");
Document(restoreOnly, generators);
Document(version, "InitializeSourceControlInformationFromSourceControlManager");
Document(gfx + "Graphics.props", "CopyGeneratedIncludeFilesToIntermediateFolder", "D3DXUsageWarning");
documents[gfx + "Graphics.props"]!["inputs"] = new JsonArray(
    gfx + "include/processed/wgx_av_types.cs", gfx + "include/processed/wgx_core_types.cs");
Document(gfx + "core/av/av.targets", "TraceWpp");
Document(gfx + "core/hw/ShaderAssemblies.targets", "GenerateShaderAssemblies", "CopyResourceFile");
Document(Project("PresentationNative"), "DiscoverPresentationNativeSourcePath");
Document(Project("System.Printing"), "AddDefineReferences", "CopySystemPrintingReferenceAssemblyToReferenceAssemblyDir", "Pack",
    "InitializeSourceControlInformationFromSourceControlManager", "CreateManifestResourceNames");
Document(Project("PresentationUI"), "AfterBuild");
documents[Project("PresentationUI")]!["inputs"]!.AsArray().Add(src + "PresentationUI/ThemeGenerator.pl");

// Documents.resx references these images as external ResXFileRef entries.
foreach (var file in Directory.GetFiles(src + "PresentationUI/Resources").Order(StringComparer.Ordinal))
    if (GetExtension(file) is ".png" or ".ico")
        documents[Project("PresentationUI")]!["inputs"]!.AsArray().Add(file.Replace('\\', '/'));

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
    if (!documents.ContainsKey(project)) Document(project);
    foreach (var file in Directory.GetFiles(dir, "*.xlf").Order(StringComparer.Ordinal))
    {
        documents[project]!["inputs"]!.AsArray().Add(file.Replace('\\', '/'));
        translations++;
    }
}
if (translations != 182) throw new InvalidDataException("Expected 14 localization inputs per culture");
Console.WriteLine($"Selected {shipping.Length} owners, {helpers.Count} VC helpers, {translations} localization inputs");
File.WriteAllText(args[1], map.ToJsonString());
