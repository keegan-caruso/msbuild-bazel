using System.Text.Json;
using System.Text.Json.Nodes;

namespace RulesMSBuild.ArtifactTools;

internal sealed record RuntimeAssembly(string Project, string Framework, string Path);
internal sealed record RuntimeNative(string Label, string Path);
internal sealed record RuntimeLayoutRequest(string Output, string Shared, string FrameworkName, string Version,
    string TargetFramework, string TargetFrameworkMoniker, string RuntimeIdentifier, string BuildId, string BuildInfo,
    string GraphContract, Dictionary<string, RuntimeAssembly> Managed, Dictionary<string, RuntimeNative> Native, JsonObject Provenance);

internal static class RuntimeLayouts
{
    internal static void Compose(RuntimeLayoutRequest request, string manifest)
    {
        var shared = Staging.Safe(request.Shared);
        var buildInfo = Staging.Safe(request.BuildInfo);
        if (request.BuildId.Contains('\n') || request.BuildId.Contains('\r'))
        {
            throw new InvalidDataException("Runtime build ID must be one line");
        }
        ArtifactLayouts.Compose(new(request.Output), manifest);
        void Write(string path, string content)
        {
            var destination = Staging.Under(request.Output, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination) && File.ReadAllText(destination) != content)
            {
                throw new InvalidDataException("Runtime metadata conflicts with producer output: " + path);
            }
            File.WriteAllText(destination, content);
        }
        // Runtime documents are indented. Package receipts use compact JSON.
        var options = new JsonSerializerOptions(ArtifactJson.Default.Options) { WriteIndented = true };
        void Json(string path, JsonObject value) => Write(path, value.ToJsonString(options) + "\n");
        var target = request.TargetFrameworkMoniker + "/" + request.RuntimeIdentifier;
        var identity = request.FrameworkName + ".Runtime." + request.RuntimeIdentifier + "/" + request.Version;
        // Both the dependency manifest and provenance describe these assets.
        var managedAssets = request.Managed.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
        var nativeAssets = request.Native.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
        var managed = new JsonObject();
        foreach (var name in managedAssets.Keys)
        {
            managed.Add(name, new JsonObject());
        }
        var native = new JsonObject();
        foreach (var pair in nativeAssets.Where(pair => pair.Value.Path.StartsWith(shared + "/", StringComparison.Ordinal)))
        {
            native.Add(pair.Key, new JsonObject());
        }
        Json(shared + "/" + request.FrameworkName + ".deps.json", new JsonObject
        {
            ["runtimeTarget"] = new JsonObject { ["name"] = target, ["signature"] = "" },
            ["compilationOptions"] = new JsonObject(),
            ["targets"] = new JsonObject
            {
                [request.TargetFrameworkMoniker] = new JsonObject(),
                [target] = new JsonObject { [identity] = new JsonObject { ["runtime"] = managed, ["native"] = native } }
            },
            ["libraries"] = new JsonObject { [identity] = new JsonObject { ["type"] = "package", ["serviceable"] = false, ["sha512"] = "" } }
        });
        var runtimeOptions = new JsonObject { ["tfm"] = request.TargetFramework };
        if (request.FrameworkName == "Microsoft.AspNetCore.App")
        {
            runtimeOptions["rollForward"] = "LatestPatch";
            runtimeOptions["framework"] = new JsonObject { ["name"] = "Microsoft.NETCore.App", ["version"] = request.Version };
        }
        Json(shared + "/" + request.FrameworkName + ".runtimeconfig.json", new JsonObject { ["runtimeOptions"] = runtimeOptions });
        Write(shared + "/.version", request.BuildId + "\n" + request.Version + "\n");
        var provenance = request.Provenance.DeepClone().AsObject();
        provenance["framework"] = request.Version;
        provenance["platform"] = request.RuntimeIdentifier;
        provenance["managed"] = JsonSerializer.SerializeToNode(managedAssets, ArtifactJson.Default.ManagedAssets);
        provenance["native"] = JsonSerializer.SerializeToNode(nativeAssets, ArtifactJson.Default.NativeAssets);
        provenance["graphContractSha256"] = FileDigests.Sha256Lower(request.GraphContract);
        Json(buildInfo, provenance);
    }
}
