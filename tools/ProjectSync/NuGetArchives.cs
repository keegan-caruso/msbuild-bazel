using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

internal sealed record NuGetArchive(string id, string version, string sha256, string archiveSha512, string[] urls);

internal static class NuGetArchives
{
    internal static async Task<NuGetArchive[]> Read(string packages)
    {
        if (!Directory.Exists(packages))
        {
            return [];
        }
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        var filenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new SortedDictionary<string, NuGetArchive>(StringComparer.Ordinal);
        foreach (var archive in Directory.GetFiles(packages, "*.nupkg", SearchOption.AllDirectories))
        {
            var directory = Directory.GetParent(archive)!;
            var version = directory.Name;
            var installedId = directory.Parent!.Name;
            if (!RelativePathComponents.IsSimpleAsciiName(installedId) || !RelativePathComponents.IsSimpleAsciiName(version))
            {
                throw new InvalidDataException("Unsafe NuGet identity");
            }
            // The HTTP inventory and distdir flatten the package hierarchy.
            var filename = installedId + "." + version + ".nupkg";
            if (!filenames.Add(filename))
            {
                throw new InvalidDataException("Colliding NuGet archive filename: " + filename);
            }
            using var payload = File.OpenRead(archive);
            var (sha256, contentHash) = FileDigests.Sha256And512Lower(payload);
            payload.Position = 0;
            var id = PackageContents.Validate(payload, installedId, version, portable: true);
            if (File.ReadAllText(archive + ".sha512").Trim() != contentHash)
            {
                throw new InvalidDataException("NuGet archive differs from its restored archive hash: " + id);
            }
            using var installed = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(archive)!, ".nupkg.metadata")));
            var source = installed.RootElement.GetProperty("source").GetString()!;
            if (!sources.TryGetValue(source, out var address))
            {
                ValidateUrl(source);
                using var index = JsonDocument.Parse(await client.GetStringAsync(source));
                address = index.RootElement.GetProperty("resources").EnumerateArray().Where(resource =>
                    resource.GetProperty("@type").GetString() == "PackageBaseAddress/3.0.0").Select(resource => resource.GetProperty("@id").GetString()!).FirstOrDefault()
                    ?? throw new InvalidDataException("NuGet source requires a V3 PackageBaseAddress resource");
                ValidateUrl(address);
                sources.Add(source, address);
            }
            var lower = id.ToLowerInvariant();
            var url = address.TrimEnd('/') + "/" + lower + "/" + version + "/" + lower + "." + version + ".nupkg";
            rows.Add(lower + "/" + version, new(id, version, sha256, contentHash, [url]));
        }
        return rows.Values.ToArray();
    }

    internal static void Export(string packages, NuGetArchive[] archives, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var archive in archives)
        {
            var id = archive.id.ToLowerInvariant();
            var name = id + "." + archive.version + ".nupkg";
            var source = Path.Combine(packages, id, archive.version, name);
            var target = Path.Combine(destination, name);
            if (File.Exists(target))
            {
                if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0 || !Matches(target, archive))
                {
                    throw new InvalidDataException("NuGet distdir archive differs from resolved facts: " + name);
                }
                continue;
            }
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".partial";
            try
            {
                var (sha256, sha512) = FileDigests.CopyAndSha256And512Lower(source, temporary);
                if (sha256 != archive.sha256 || sha512 != archive.archiveSha512)
                {
                    throw new InvalidDataException("NuGet archive changed during export: " + name);
                }
                File.Move(temporary, target);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    private static bool Matches(string path, NuGetArchive archive)
    {
        var (sha256, sha512) = FileDigests.Sha256And512Lower(path);
        return sha256 == archive.sha256 && sha512 == archive.archiveSha512;
    }

    private static void ValidateUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new InvalidDataException("NuGet update requires public HTTP(S) V3 sources without embedded credentials");
        }
    }
}
