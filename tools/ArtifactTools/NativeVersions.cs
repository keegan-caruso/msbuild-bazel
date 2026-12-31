using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RulesMSBuild.ArtifactTools;

internal static class NativeVersions
{
    internal static void Write(string[] paths, string? expectedVersion = null)
    {
        var properties = XDocument.Load(paths[0]).Root!.Elements().SelectMany(group => group.Elements())
            .GroupBy(property => property.Name.LocalName).ToDictionary(group => group.Key, group => group.Last().Value);
        var version = properties["ProductVersion"];
        // Both pinned runtimes compose their version from these three fields.
        if (version == "$(MajorVersion).$(MinorVersion).$(PatchVersion)")
        {
            version = string.Join(".", properties["MajorVersion"], properties["MinorVersion"], properties["PatchVersion"]);
        }
        if (expectedVersion != null && expectedVersion != version)
        {
            throw new InvalidDataException("Native product version differs from the requested runtime");
        }
        if (!Regex.IsMatch(version, @"^\d+\.\d+\.\d+$") || !Regex.IsMatch(paths[4], "^[0-9a-f]{40}$"))
        {
            throw new InvalidDataException("Expected a release version and source commit");
        }
        var pieces = version.Split('.').Select(int.Parse).ToArray();
        if (!new[] { "MajorVersion", "MinorVersion", "PatchVersion" }.Select(name => int.Parse(properties[name])).SequenceEqual(pieces))
        {
            throw new InvalidDataException("Native product version fields disagree");
        }
        var header = File.ReadAllText(paths[1]).Replace("00,00,00,00000", string.Join(",", pieces) + ",0")
            .Replace("\"0.0.0\"", "\"" + version + "\"");
        var runtime = File.ReadAllText(paths[2]);
        var values = new Dictionary<string, string>
        {
            ["RuntimeAssemblyMajorVersion"] = pieces[0].ToString(),
            ["RuntimeAssemblyMinorVersion"] = pieces[1].ToString(),
            ["RuntimeFileMajorVersion"] = pieces[0].ToString(),
            ["RuntimeFileMinorVersion"] = pieces[1].ToString(),
            ["RuntimeFileBuildVersion"] = pieces[2].ToString(),
            ["RuntimeFileRevisionVersion"] = "0",
            ["RuntimeProductMajorVersion"] = pieces[0].ToString(),
            ["RuntimeProductMinorVersion"] = pieces[1].ToString(),
            ["RuntimeProductPatchVersion"] = pieces[2].ToString(),
            ["RuntimeProductVersion"] = version
        };
        foreach (var pair in values)
        {
            var pattern = new Regex("^(#define " + pair.Key + @" )[^\n]+$", RegexOptions.Multiline);
            if (pattern.Matches(runtime).Count != 1)
            {
                throw new InvalidDataException("Missing or duplicate native version field: " + pair.Key);
            }
            runtime = pattern.Replace(runtime, match => match.Groups[1].Value + pair.Value);
        }
        var implementation = File.ReadAllText(paths[3]);
        const string marker = "@(#)No version information produced";
        // .NET 11 declares separate Solaris and default sccsid branches.
        int expectedMarkers = pieces[0] == 11 ? 2 : 1;
        if (implementation.Split(marker).Length - 1 != expectedMarkers)
        {
            throw new InvalidDataException("Unexpected native version marker count");
        }
        implementation = implementation.Replace(marker, "@(#)Version " + version + " @Commit: " + paths[4]);
        var encoding = new UTF8Encoding(false);
        File.WriteAllText(paths[5], header, encoding);
        File.WriteAllText(paths[6], runtime, encoding);
        File.WriteAllText(paths[7], implementation, encoding);
    }
}
