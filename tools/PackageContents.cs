using System.IO.Compression;
using System.Xml.Linq;
using NuGet.Versioning;

namespace RulesMSBuild;

// Apply the same package identity and layout rules before locking or extracting.
// An inventory may be generated on a different platform from the Restore host.
internal static class PackageContents
{
    internal static string Validate(Stream payload, string id, string version, string? output = null, bool portable = false)
    {
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
        var nuspec = zip.Entries.Single(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        string declared;
        using (var stream = nuspec.Open())
        {
            var metadata = XDocument.Load(stream).Root!.Elements().Single(e => e.Name.LocalName == "metadata");
            string Value(string name) => metadata.Elements().Single(e => e.Name.LocalName == name).Value;
            declared = Value("id");
            if (!declared.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                !VersionComparer.VersionRelease.Equals(NuGetVersion.Parse(Value("version")), NuGetVersion.Parse(version)))
            {
                throw new InvalidDataException("Package identity differs from lock");
            }
        }

        var archive = id + "." + version + ".nupkg";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".nupkg.metadata", archive, archive + ".sha512", "." + archive + ".stage"
        };
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/'))
            {
                continue;
            }
            var relative = System.Text.RegularExpressions.Regex.Replace(entry.FullName, "/{2,}", "/").Replace("%2B", "+", StringComparison.OrdinalIgnoreCase);
            if (!RelativePathComponents.IsSafeRelative(relative, portable || OperatingSystem.IsWindows()) || relative.IndexOfAny(['\0', '\r', '\n']) >= 0)
            {
                throw new InvalidDataException("Unsafe logical path: " + relative);
            }
            if (!names.Add(relative))
            {
                throw new InvalidDataException("Duplicate package entry");
            }
            if (output is not null)
            {
                using var input = entry.Open();
                var path = Path.Combine(output, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var file = File.Create(path);
                input.CopyTo(file);
            }
        }
        foreach (var path in names)
        {
            for (var parent = RelativePathComponents.LogicalParent(path); parent is not null; parent = RelativePathComponents.LogicalParent(parent))
            {
                if (names.Contains(parent))
                {
                    throw new InvalidDataException("Conflicting package entry: " + path);
                }
            }
        }
        return declared;
    }
}
