using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace RulesMSBuild.ArtifactTools;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(GraphRequest))]
[JsonSerializable(typeof(BootstrapRequest))]
[JsonSerializable(typeof(GraphOutputRequest))]
[JsonSerializable(typeof(OutputContract))]
[JsonSerializable(typeof(LayoutRequest))]
[JsonSerializable(typeof(LayoutEntry))]
[JsonSerializable(typeof(HashSet<string>))]
[JsonSerializable(typeof(RuntimeLayoutRequest))]
[JsonSerializable(typeof(Dictionary<string, RuntimeAssembly>), TypeInfoPropertyName = "ManagedAssets")]
[JsonSerializable(typeof(Dictionary<string, RuntimeNative>), TypeInfoPropertyName = "NativeAssets")]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(System.Text.Json.JsonElement))]
[JsonSerializable(typeof(PackageRequest[]))]
[JsonSerializable(typeof(Package.Receipt))]
[JsonSerializable(typeof(List<Package.Receipt>), TypeInfoPropertyName = "Receipts")]
[JsonSerializable(typeof(Package.Metadata))]
[JsonSerializable(typeof(NativeToolchainRequest))]
[JsonSerializable(typeof(NativeToolchainPackagesRequest))]
[JsonSerializable(typeof(TestProtocolRequest))]
[JsonSerializable(typeof(DiagnosticLaunch))]
[JsonSerializable(typeof(SyncLaunch))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, string>>), TypeInfoPropertyName = "ExplainHistory")]
internal sealed partial class ArtifactJson : JsonSerializerContext;
