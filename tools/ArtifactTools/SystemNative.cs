using System.Formats.Tar;

namespace RulesMSBuild.ArtifactTools;

internal static partial class DistributionArchives
{
    // Use the original installer manifest even for the edited roots. Bazel can
    // stage regular files as symlinks and remove empty directories or modes.
    internal static void SystemNative(string[] args)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("VMR layouts require Unix file modes");
        }
        var rid = args[3] switch
        {
            "linux-x64" => "debian.13-x64",
            "linux-arm64" => "debian.13-arm64",
            _ => throw new InvalidDataException("Expected a Debian VMR SDK"),
        };
        var runtime = $"11.0.1/runtimes/{rid}/native/libSystem.Native";
        const string shared = "shared/Microsoft.NETCore.App/11.0.1/libSystem.Native.so";
        var aot = $"packs/Microsoft.NETCore.App.Runtime.NativeAOT.{rid}/{runtime}";
        var link = $"packs/Microsoft.NETCore.App.Runtime.{rid}/{runtime}.so";
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [shared] = args[4],
            [aot + ".so"] = args[4],
            [aot + ".a"] = args[5],
        };
        var baseline = args.Length == 7;
        var members = Installer(args[1]).ToDictionary(member => member.Name, StringComparer.Ordinal);
        if (baseline)
        {
            var paths = members.Keys.Where(name => Path.GetFileName(name) is "libSystem.Native.so" or "libSystem.Native.a");
            if (!paths.ToHashSet(StringComparer.Ordinal).SetEquals([.. files.Keys, link]) ||
                members[link] is not { Type: TarEntryType.SymbolicLink, Link: "../../../../../../" + shared })
            {
                throw new InvalidDataException("Unexpected System.Native SDK layout");
            }
            foreach (var (name, clean) in files)
            {
                if (members[name].Type != TarEntryType.RegularFile ||
                    FileDigests.Sha256Lower(Path.Combine(args[0], name)) != FileDigests.Sha256Lower(clean))
                {
                    throw new InvalidDataException("Clean System.Native build differs from the VMR SDK at " + name);
                }
            }
            File.Copy(args[1], args[6]);
        }
        foreach (var member in members.Values)
        {
            var edited = member.Name.Split('/')[0] is "shared" or "packs";
            if (member.Name == "." || edited == baseline)
            {
                continue;
            }
            var destination = Path.Combine(args[2], member.Name);
            if (member.Type == TarEntryType.Directory)
            {
                Directory.CreateDirectory(destination);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (member.Type == TarEntryType.SymbolicLink)
            {
                File.CreateSymbolicLink(destination, member.Link!);
                continue;
            }
            var source = files.GetValueOrDefault(member.Name) ?? Path.Combine(args[0], member.Name);
            File.Copy(source, destination);
            File.SetUnixFileMode(destination, member.Mode);
        }
    }
}
