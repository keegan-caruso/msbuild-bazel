using System.Security.Cryptography;
using System.Text.Json;

namespace RulesMSBuild.SourceTools;

internal static class RuntimeProjectionInventory
{
    internal static string Describe(string version, JsonElement projects, RuntimeProjection projection)
    {
        var contract = projection.Contract;
        // The runtime shares Arcade imports, multitargeting, generated content
        // and implementation dependencies. Per-node eligibility does not make
        // the product a supported inference group.
        var inventory = JsonSerializer.SerializeToUtf8Bytes(new
        {
            projection.Restore,
            projection.Build,
            SharedInputs = contract["SharedInputs"],
            DefinitionDigests = Ordered(contract["DefinitionDigests"]!.Deserialize<Dictionary<string, string>>()!),
            PackageDigests = contract["PackageDigests"],
            SdkVersion = contract["SdkVersion"],
            Entries = contract["Entries"],
            EntryProperties = Ordered((contract["EntryProperties"]?.Deserialize<Dictionary<string, Dictionary<string, string>>>() ?? []).ToDictionary(
                entry => entry.Key, entry => Ordered(entry.Value), StringComparer.Ordinal)),
            Properties = Ordered(contract["Properties"]!.Deserialize<Dictionary<string, string>>()!),
            TemporaryDirectories = contract["TemporaryDirectories"],
            RestoreOutputs = contract["Restore"]!["Outputs"],
            Projects = projects,
        });
        return JsonSerializer.Serialize(new
        {
            Version = version,
            Qualification = "FullBuild",
            ScopeDigest = Convert.ToHexStringLower(SHA256.HashData(inventory)),
            Projects = projects.EnumerateArray().Select(project => new { Id = project.GetProperty("Id"), Handling = project.GetProperty("Handling") }),
        }) + "\n";
    }

    private static IOrderedEnumerable<KeyValuePair<string, T>> Ordered<T>(IReadOnlyDictionary<string, T> values) =>
        values.OrderBy(entry => entry.Key, StringComparer.Ordinal);
}
