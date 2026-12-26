using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace RulesMSBuild;

// Package SDK resolution happens before Restore can execute. Seed only the
// exact global.json SDK versions from the already-declared local archive set.
// Inline SDK versions also need the local-only resolver feed, even without global.json.
internal static class PackageSdks
{
    internal static IDisposable? Prepare(string root)
    {
        var global = Path.Combine(root, "global.json");
        using var json = File.Exists(global) ? JsonDocument.Parse(File.ReadAllText(global), new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        }) : null;
        var sdks = json is not null && json.RootElement.TryGetProperty("msbuild-sdks", out var declared)
            ? declared.EnumerateObject().ToArray() : [];
        var packages = Path.Combine(root, ".nuget");
        foreach (var sdk in sdks)
        {
            var id = sdk.Name.ToLowerInvariant();
            var version = sdk.Value.GetString()?.ToLowerInvariant() ?? "";
            foreach (var part in new[] { id, version })
            {
                if (part is "." or ".." || !RelativePathComponents.IsSimpleAsciiName(part))
                {
                    throw new InvalidDataException("Package SDK requires an exact ID/version: " + sdk.Name);
                }
            }
            var filename = id + "." + version + ".nupkg";
            var archive = Directory.EnumerateFiles(Path.Combine(root, ".package-source"), "*.nupkg")
                .SingleOrDefault(path => Path.GetFileName(path).Equals(filename, StringComparison.OrdinalIgnoreCase));
            if (archive is null)
            {
                // global.json can name SDKs unused by the selected entry point.
                // The resolver's local-only feed below rejects missing used SDKs.
                continue;
            }
            var directory = Path.Combine(packages, id, version);
            using var stream = File.OpenRead(archive);
            var hash = Convert.ToBase64String(SHA512.HashData(stream));
            var marker = Path.Combine(directory, filename + ".sha512");
            if (!File.Exists(marker))
            {
                var staging = directory + "." + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(staging);
                try
                {
                    ZipFile.ExtractToDirectory(archive, staging);
                    File.Copy(archive, Path.Combine(staging, filename));
                    File.WriteAllText(Path.Combine(staging, filename + ".sha512"), hash);
                    File.WriteAllText(Path.Combine(staging, ".nupkg.metadata"), JsonSerializer.Serialize(new
                    {
                        version = 2,
                        contentHash = hash,
                        source = Path.Combine(root, ".package-source")
                    }));
                    Directory.Move(staging, directory);
                }
                finally
                {
                    if (Directory.Exists(staging))
                    {
                        Directory.Delete(staging, recursive: true);
                    }
                }
            }
            else if (File.ReadAllText(marker).Trim() != hash)
            {
                throw new InvalidDataException("Package SDK cache does not match declared archive: " + filename);
            }
        }
        var configs = Directory.GetFiles(root).Where(path => Path.GetFileName(path).Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (configs.Length > 1 || configs.Any(path => new FileInfo(path).LinkTarget is not null))
        {
            throw new InvalidDataException("Package SDK resolution requires one owned NuGet.Config");
        }
        var config = configs.SingleOrDefault() ?? Path.Combine(root, "NuGet.Config");
        var original = File.Exists(config) ? File.ReadAllBytes(config) : null;
        var lease = new ConfigLease(config, original);
        try
        {
            File.WriteAllText(config, "<configuration><packageSources><clear/><add key=\"declared\" value=\"" +
                System.Security.SecurityElement.Escape(Path.Combine(root, ".package-source")) + "\"/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>");
            lease.Environment.Set("NUGET_PACKAGES", packages);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    // Keep resolver feed overrides out of authored inputs and build outputs.
    private sealed class ConfigLease(string path, byte[]? original) : IDisposable
    {
        internal EnvironmentScope Environment { get; } = new();
        private bool disposed;

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            Environment.Dispose();
            if (original is null)
            {
                File.Delete(path);
            }
            else
            {
                File.WriteAllBytes(path, original);
            }
        }
    }
}
