using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

internal static class WorkspaceSdk
{
    // The extension selects and locks a published SDK. Validate only that selection,
    // using the same bounds as sdk_policy_version in msbuild/private/sdk_metadata.bzl.
    internal static bool ValidateIfPresent(string root, string selected)
    {
        Console.WriteLine($"Using registered SDK {selected}");
        var path = Path.Combine(root, "global.json");
        if (!File.Exists(path))
        {
            return false;
        }
        using var json = JsonDocument.Parse(File.ReadAllBytes(path),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!json.RootElement.TryGetProperty("sdk", out var sdk))
        {
            // A workspace can declare only msbuild-sdks and pin the SDK in MODULE.bazel.
            return true;
        }
        if (sdk.ValueKind != JsonValueKind.Object || !sdk.TryGetProperty("version", out var pin) ||
            pin.ValueKind != JsonValueKind.String || pin.GetString() is not { Length: > 0 } requested)
        {
            throw new InvalidDataException("global.json requires sdk.version");
        }
        var policy = sdk.TryGetProperty("rollForward", out var roll) ? roll.ToString().ToLowerInvariant() : "patch";
        if (policy is not ("disable" or "patch" or "latestpatch" or "latestfeature"))
        {
            throw new InvalidDataException("global.json rollForward must be disable, patch, latestPatch or latestFeature");
        }
        if (sdk.TryGetProperty("allowPrerelease", out var preview) && preview.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new InvalidDataException("global.json sdk.allowPrerelease must be Boolean");
        }
        var allowPrerelease = preview.ValueKind != JsonValueKind.False;
        var (minimum, requestedPreview) = Parse(requested);
        var (actual, selectedPreview) = Parse(selected);
        if (actual.Major != minimum.Major || actual.Minor != minimum.Minor || actual < minimum ||
            (actual == minimum && ComparePreview(selectedPreview, requestedPreview) < 0) ||
            (policy != "latestfeature" && actual.Build / 100 != minimum.Build / 100) ||
            (policy == "disable" && requested != selected) ||
            (!allowPrerelease && requestedPreview.Length == 0 && selectedPreview.Length != 0))
        {
            throw new InvalidDataException($"global.json requests {requested} ({policy}) but Bazel selected {selected}. Check the SDK declaration in MODULE.bazel.");
        }
        return true;
    }

    private static (Version Number, string[] Preview) Parse(string value)
    {
        var parts = value.Split('+', 2)[0].Split('-', 2);
        string[] preview = parts.Length == 2 ? parts[1].Split('.') : [];
        if (!Version.TryParse(parts[0], out var number) || number.Build < 0 || number.Revision != -1 ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not '+') ||
            preview.Any(s => s.Length == 0))
        {
            throw new InvalidDataException("Invalid SDK version: " + value);
        }
        return (number, preview);
    }

    private static int ComparePreview(string[] left, string[] right)
    {
        // Stable wins. Compare prerelease identifiers numerically before ordinal text.
        if (left.Length == 0 || right.Length == 0)
        {
            return right.Length.CompareTo(left.Length);
        }
        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            var a = left[i];
            var b = right[i];
            var numericA = a.All(char.IsAsciiDigit);
            var numericB = b.All(char.IsAsciiDigit);
            if (numericA != numericB)
            {
                return numericA ? -1 : 1;
            }
            if (numericA)
            {
                a = a.TrimStart('0');
                b = b.TrimStart('0');
                if (a.Length != b.Length)
                {
                    return a.Length.CompareTo(b.Length);
                }
            }
            if (a != b)
            {
                return string.CompareOrdinal(a, b);
            }
        }
        return left.Length.CompareTo(right.Length);
    }
}
