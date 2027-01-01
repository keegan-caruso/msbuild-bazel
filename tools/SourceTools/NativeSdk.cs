using System.Formats.Tar;
using static RulesMSBuild.SourceTools.SourceLayouts;

namespace RulesMSBuild.SourceTools;

internal enum NativeStage
{
    Base,
    Edit,
    Packs,
}

internal static partial class DistributionArchives
{
    private const string Core = $"shared/Microsoft.NETCore.App/{RuntimeVersion}/";
    private const string Fxr = $"host/fxr/{RuntimeVersion}/libhostfxr.so";

    private static string DebianRid(string rid) => rid switch
    {
        "linux-x64" => "debian.13-x64",
        "linux-arm64" => "debian.13-arm64",
        _ => throw new InvalidDataException("Expected a Debian VMR SDK"),
    };

    internal static void NativeParity(string[] args)
    {
        var rid = DebianRid(args[0]);
        var diagnostic = args[1];
        var relinked = args[3];
        var reference = args[5];
        if (new[] { diagnostic, relinked, reference }.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).Count() != 3)
        {
            throw new InvalidDataException("Expected three independent installer roots");
        }
        var expected = Installer(args[6]).ToDictionary(member => member.Name, StringComparer.Ordinal);
        foreach (var manifest in new[] { args[2], args[4] })
        {
            var actual = Installer(manifest).ToDictionary(member => member.Name, StringComparer.Ordinal);
            if (actual.Count != expected.Count || expected.Values.Any(member => actual.GetValueOrDefault(member.Name) != member))
            {
                throw new InvalidDataException("Installer paths, link targets or modes differ from the independent VMR");
            }
        }

        // Read only the four statically linked consumers from the staged build.
        // All other bytes, including both native libraries, must come from the
        // fast reassembly. The independent full build supplies no candidate bytes.
        var consumers = new HashSet<string>(StringComparer.Ordinal)
        {
            $"packs/Microsoft.NETCore.App.Host.{rid}/{RuntimeVersion}/runtimes/{rid}/native/singlefilehost",
            $"packs/runtime.{rid}.Microsoft.DotNet.ILCompiler/{RuntimeVersion}/tools/ilc",
            $"sdk/{SdkVersion}/DotnetTools/aspnetcoretools/{RuntimeVersion}-servicing.26569.104/tools/any/{rid}/libaspnetcoretools.so",
            $"sdk/{SdkVersion}/libdotnet-aot.so",
        };
        if (consumers.Any(name => expected.GetValueOrDefault(name)?.Type != TarEntryType.RegularFile))
        {
            throw new InvalidDataException("Incomplete System.Native static consumers");
        }
        var files = expected.Values.Where(member => member.Type == TarEntryType.RegularFile).ToArray();
        foreach (var file in files)
        {
            var root = consumers.Contains(file.Name) ? relinked : diagnostic;
            if (FileDigests.Sha256Lower(Path.Combine(root, file.Name)) != FileDigests.Sha256Lower(Path.Combine(reference, file.Name)))
            {
                throw new InvalidDataException("Installer differs from the independent VMR at " + file.Name);
            }
        }
        File.WriteAllText(args[7], $"Matched {files.Length} regular files and {expected.Count - 1} installer entries, including {consumers.Count} static consumers.\n");
    }

    private static void CheckProduct(string path, string rid, bool archive)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[20];
        var length = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        if (archive)
        {
            if (length < 8 || !header[..8].SequenceEqual("!<arch>\n"u8))
            {
                throw new InvalidDataException("Expected a static archive: " + path);
            }
        }
        else if (length != header.Length || !header[..6].SequenceEqual("\u007fELF\u0002\u0001"u8) ||
            header[18] != (rid == "linux-x64" ? 62 : 183) || header[19] != 0)
        {
            throw new InvalidDataException($"Expected a {rid} ELF binary: {path}");
        }
    }

    // Only the installer manifest distinguishes authored links from Bazel's
    // sandbox links. Treat a new copy or changed alias as a contract change.
    private static Dictionary<string, string> NativeFiles(string component, string rid, string[] inputs, Dictionary<string, Member> members)
    {
        string[] paths = component switch
        {
            "system_native" => [Core + "libSystem.Native.so", "libSystem.Native.a"],
            "jit" => [Core + "libclrjit.so"],
            "coreclr" => [Core + "libcoreclr.so"],
            "muxer" => ["dotnet"],
            "fxr" => [Fxr],
            "policy" => [Core + "libhostpolicy.so"],
            "host" => ["dotnet", Fxr, Core + "libhostpolicy.so"],
            _ => throw new InvalidDataException("Unsupported native component: " + component),
        };
        if (inputs.Length != paths.Length)
        {
            throw new InvalidDataException("Unexpected product count for " + component);
        }
        var runtime = $"{RuntimeVersion}/runtimes/{rid}/native/";
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < paths.Length; i++)
        {
            var path = paths[i];
            var name = Path.GetFileName(path);
            if (component == "system_native")
            {
                files.Add($"packs/Microsoft.NETCore.App.Runtime.NativeAOT.{rid}/{runtime}{name}", inputs[i]);
                if (i == 1)
                {
                    continue;
                }
            }
            files.Add(path, inputs[i]);
            if (path != "dotnet")
            {
                links.Add($"packs/Microsoft.NETCore.App.Runtime.{rid}/{runtime}{name}", "../../../../../../" + path);
            }
        }
        var names = paths.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        var matching = members.Values.Where(member => member.Type != TarEntryType.Directory &&
            names.Contains(Path.GetFileName(member.Name))).Select(member => member.Name).ToHashSet(StringComparer.Ordinal);
        if (!matching.SetEquals([.. files.Keys, .. links.Keys]) ||
            files.Keys.Any(name => members[name].Type != TarEntryType.RegularFile) ||
            links.Any(pair => members[pair.Key].Type != TarEntryType.SymbolicLink || members[pair.Key].Link != pair.Value))
        {
            throw new InvalidDataException("Unexpected SDK layout for " + component);
        }
        return files;
    }

    internal static void StageNative(string[] args, NativeStage stage)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("VMR layouts require Unix file modes");
        }
        var members = Installer(args[1]).ToDictionary(member => member.Name, StringComparer.Ordinal);
        var inputs = stage == NativeStage.Base ? args[5..^1] : args[5..];
        var files = NativeFiles(args[4], DebianRid(args[3]), inputs, members);
        for (int i = 0; i < inputs.Length; i++)
        {
            CheckProduct(inputs[i], args[3], args[4] == "system_native" && i == 1);
        }
        if (stage == NativeStage.Base)
        {
            foreach (var (name, clean) in files)
            {
                if (FileDigests.Sha256Lower(Path.Combine(args[0], name)) != FileDigests.Sha256Lower(clean))
                {
                    throw new InvalidDataException("Clean native build differs from the VMR SDK at " + name);
                }
            }
            File.Copy(args[1], args[^1]);
        }
        var changed = files.Keys.Select(name => name.Split('/')[0]).ToHashSet(StringComparer.Ordinal);
        foreach (var member in members.Values)
        {
            var root = member.Name.Split('/')[0];
            var owner = root == "packs" ? NativeStage.Packs : changed.Contains(root) ? NativeStage.Edit : NativeStage.Base;
            if (member.Name == "." || owner != stage)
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
