using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace RulesMSBuild.ArtifactTools;

internal sealed record PackageRequest(string Id, string Version, string Archive, string ContentHash, string ArchiveSha256, string Output = "", bool Generated = false, string? ValidationOutput = null);
internal static class Package
{
    internal sealed record Metadata(int Version, string ContentHash, string Source);
    internal sealed record Receipt(string id, string version, string archiveSha256, string contentHash);

    public static void Validate(PackageRequest[] requests, string output)
    {
        var receipts = new Receipt[requests.Length];
        try
        {
            Parallel.For(0, requests.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) }, i =>
            {
                var request = requests[i];
                if (request.Generated)
                {
                    throw new InvalidDataException("Expected a locked package archive");
                }
                try
                {
                    receipts[i] = Process(request, extract: false);
                }
                catch (Exception error) when (error is InvalidDataException or FormatException or InvalidOperationException or System.Xml.XmlException)
                {
                    throw new InvalidDataException($"Invalid locked package {request.Id}/{request.Version}: {error.Message}", error);
                }
            });
        }
        catch (AggregateException error)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.Flatten().InnerExceptions[0]).Throw();
        }
        File.WriteAllText(output, JsonSerializer.Serialize(receipts.ToList(), ArtifactJson.Default.Receipts));
    }

    public static void Extract(PackageRequest request)
    {
        ArgumentException.ThrowIfNullOrEmpty(request.Output);
        var receipt = Process(request, extract: true);
        if (request.ValidationOutput is not null)
        {
            File.WriteAllText(request.ValidationOutput, JsonSerializer.Serialize(receipt, ArtifactJson.Default.Receipt));
        }
    }

    private static Receipt Process(PackageRequest request, bool extract)
    {
        var id = Staging.Safe(request.Id.ToLowerInvariant());
        var version = Staging.Safe(request.Version);
        if (id.Contains('/') || version.Contains('/'))
        {
            throw new InvalidDataException("Invalid package identity");
        }

        if (request.Generated && (request.ContentHash.Length != 0 || request.ArchiveSha256.Length != 0))
        {
            throw new InvalidDataException("Generated packages must not specify acquired archive hashes");
        }

        string? stagedPath = null;
        FileStream? staged = null;
        if (extract)
        {
            Directory.CreateDirectory(request.Output);
            stagedPath = Path.Combine(request.Output, "." + id + "." + version + ".nupkg.stage");
            staged = Stage(stagedPath);
        }
        try
        {
            using var source = new FileStream(request.Archive, FileMode.Open, FileAccess.Read, FileShare.Read);
            // Only extraction needs a private snapshot. Staging inside the output
            // directory preserves TOCTOU protection while allowing atomic rename.
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            var buffer = new byte[81920];
            int count;
            while ((count = source.Read(buffer)) != 0)
            {
                sha256.AppendData(buffer, 0, count);
                sha512.AppendData(buffer, 0, count);
                staged?.Write(buffer, 0, count);
            }
            var contentHash = Convert.ToBase64String(sha512.GetHashAndReset());
            var archiveHash = Convert.ToHexStringLower(sha256.GetHashAndReset());
            if (!request.Generated && Convert.FromBase64String(request.ContentHash).Length != 64)
            {
                throw new InvalidDataException("Invalid NuGet content hash");
            }

            if (!request.Generated && !archiveHash.Equals(request.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Package archive differs from locked archive hash");
            }

            if (!request.Generated && contentHash != request.ContentHash)
            {
                throw new InvalidDataException("Package archive differs from locked content hash");
            }

            var payload = staged ?? source;
            payload.Position = 0;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".nupkg.metadata", id + "." + version + ".nupkg", id + "." + version + ".nupkg.sha512" };
            if (stagedPath is not null)
            {
                names.Add(Path.GetFileName(stagedPath));
            }
            using (var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true))
            {
                var nuspec = zip.Entries.Single(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
                using (var stream = nuspec.Open())
                {
                    var metadata = XDocument.Load(stream).Root!.Elements().Single(e => e.Name.LocalName == "metadata");
                    string Value(string name) => metadata.Elements().Single(e => e.Name.LocalName == name).Value;
                    if (!Value("id").Equals(id, StringComparison.OrdinalIgnoreCase) || !NuGet.Versioning.VersionComparer.VersionRelease.Equals(NuGet.Versioning.NuGetVersion.Parse(Value("version")), NuGet.Versioning.NuGetVersion.Parse(version)))
                    {
                        throw new InvalidDataException("Package identity differs from lock");
                    }
                }
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName.EndsWith('/'))
                    {
                        continue;
                    }

                    var relative = Staging.Safe(System.Text.RegularExpressions.Regex.Replace(entry.FullName, "/{2,}", "/").Replace("%2B", "+", StringComparison.OrdinalIgnoreCase));
                    if (!names.Add(relative))
                    {
                        throw new InvalidDataException("Duplicate package entry");
                    }

                    if (!extract)
                    {
                        continue;
                    }
                    using var input = entry.Open();
                    var path = Path.Combine(request.Output, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var output = File.Create(path);
                    input.CopyTo(output);
                }
            }
            // A validation-only pass must also reject file/directory conflicts
            // that would have failed when creating the package layout.
            foreach (var path in names)
            {
                for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                {
                    if (names.Contains(parent.Replace('\\', '/')))
                    {
                        throw new InvalidDataException("Conflicting package entry: " + path);
                    }
                }
            }
            if (staged is not null && stagedPath is not null)
            {
                staged.Dispose();
                staged = null;
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(stagedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                }
                var archive = Path.Combine(request.Output, id + "." + version + ".nupkg");
                File.Move(stagedPath, archive);
                stagedPath = null;
                File.WriteAllText(archive + ".sha512", contentHash);
                var metadata = new Metadata(2, contentHash, request.Generated ? "bazel-generated-package" : "bazel-locked-package");
                File.WriteAllText(Path.Combine(request.Output, ".nupkg.metadata"), JsonSerializer.Serialize(metadata, ArtifactJson.Default.Metadata));
            }
            return new(id, version, archiveHash, contentHash);
        }
        finally
        {
            staged?.Dispose();
            if (stagedPath is not null && File.Exists(stagedPath))
            {
                File.Delete(stagedPath);
            }
        }
    }

    private static FileStream Stage(string stagedPath)
    {
        var stageOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 81920,
        };
        if (!OperatingSystem.IsWindows())
        {
            stageOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        return new FileStream(stagedPath, stageOptions);
    }
}
