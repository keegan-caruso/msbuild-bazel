using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using static System.IO.Path;

internal static partial class Preparation
{
    const string Linker = "src/tools/illink/src/linker/Linker/Driver.cs";
    const string LinkerDigest = "f7e21005c7bea41beaad2a92c6e6b00f6d40d81adee00d746a2e0dd22655e0cf";

    static string Digest(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    static byte[] CompatibleSource(string relative, byte[] data, string expected = LinkerDigest)
    {
        if (relative != Linker)
            return data;
        // The repeated-character overload preserves the existing guard and avoids SDK 11's CA1830.
        Require(Convert.ToHexStringLower(SHA256.HashData(data)) == expected, "Pinned runtime linker source changed");
        ReadOnlySpan<byte> before = "argBuilder.Append(new string('\\\\', numBackslash));"u8;
        int index = data.AsSpan().IndexOf(before);
        Require(index >= 0 && index == data.AsSpan().LastIndexOf(before), "Linker append is missing or ambiguous");
        return [.. data.AsSpan(0, index), .. "argBuilder.Append('\\\\', numBackslash);"u8, .. data.AsSpan(index + before.Length)];
    }

    static string PinFeeds(string text)
    {
        // Resolve ObjectModel from dotnet-public only to avoid racing differently signed packages.
        var config = XElement.Parse(text);
        var keys = config.Element("packageSources")!.Elements("add").Select(e => e.Attribute("key")!.Value).ToArray();
        Require(keys.Contains("dotnet-public"), "Missing dotnet-public");
        var mapping = new XElement("packageSourceMapping", keys.Select(key =>
            new XElement("packageSource", new XAttribute("key", key), new XElement("package", new XAttribute("pattern", "*")),
                key == "dotnet-public" ? new XElement("package", new XAttribute("pattern", "Microsoft.TestPlatform.ObjectModel")) : null)));
        if (config.Element("packageSourceMapping") is { } existing)
        {
            Require(XNode.DeepEquals(existing, mapping), "Unexpected runtime package-source mapping");
            return text;
        }
        return text.Replace("</configuration>", mapping.ToString(SaveOptions.DisableFormatting) + "\n</configuration>");
    }

    static void PrepareSource(string archive, string output, string source, bool resume)
    {
        Require(Digest(archive) == SourceSha256, "Pinned source archive changed");
        using var input = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
        string prefix = "runtime-" + Commit;
        if (!resume)
        {
            Require(!Directory.Exists(output), "Output already exists: " + output);
            Directory.CreateDirectory(output);
            TarFile.ExtractToDirectory(input, output, false);
            Directory.Move(Combine(output, prefix), source);
            foreach (var path in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories))
            {
                if (new FileInfo(path).LinkTarget == null)
                    continue;
                if (File.ResolveLinkTarget(path, true) is not { } target)
                    continue;
                Relative(source, target.FullName);
                Require(File.Exists(target.FullName), "Expected a source file: " + path);
                File.Delete(path);
                File.Copy(target.FullName, path);
            }
            string linker = Combine(source, Linker);
            File.WriteAllBytes(linker, CompatibleSource(Linker, File.ReadAllBytes(linker)));
        }
        else
        {
            Require(File.Exists(Combine(source, "nuget.lock.json")) && !Directory.Exists(Combine(output, "workspace")),
                "Expected a retained preparation without a consumer workspace");
            // Generated package locks can change. Compare all other authored files
            // against the verified tar, including the materialized README links.
            using var reader = new TarReader(input);
            while (reader.GetNextEntry() is { } member)
            {
                if (member.EntryType == TarEntryType.Directory)
                    continue;
                Require(member.Name.StartsWith(prefix + "/"), "Unexpected archive prefix");
                string relative = member.Name[(prefix.Length + 1)..];
                if (GetFileName(relative).StartsWith("packages.") && relative.EndsWith(".lock.json"))
                    continue;
                string path = Combine(source, relative);
                Require(new FileInfo(path).LinkTarget == null, "Unexpected symlink: " + path);
                byte[] data;
                if (member.EntryType == TarEntryType.SymbolicLink)
                {
                    string target = GetFullPath(member.LinkName, GetDirectoryName(path)!);
                    Relative(source, target);
                    data = File.ReadAllBytes(target);
                }
                else
                {
                    Require(member.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile, "Unexpected archive entry");
                    data = new byte[member.Length];
                    member.DataStream?.ReadExactly(data);
                }
                data = CompatibleSource(relative, data);
                if (relative == "NuGet.config")
                    data = Encoding.UTF8.GetBytes(PinFeeds(Encoding.UTF8.GetString(data).TrimStart('\uFEFF').ReplaceLineEndings("\n")));
                Require(File.ReadAllBytes(path).SequenceEqual(data), "Changed upstream file: " + relative);
            }
        }
        string config = Combine(source, "NuGet.config");
        File.WriteAllText(config, PinFeeds(File.ReadAllText(config).ReplaceLineEndings("\n")));
    }
}
