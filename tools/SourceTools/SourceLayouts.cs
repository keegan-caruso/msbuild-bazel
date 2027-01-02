using System.CommandLine;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RulesMSBuild.SourceTools;

internal static class SourceLayouts
{
    internal const string SdkVersion = "11.0.101";
    internal const string RuntimeVersion = "11.0.1";
    private const UnixFileMode Executable = (UnixFileMode)0x1ed;

    internal static void AddCommands(RootCommand root)
    {
        void Add(string name, string description, int minimum, int maximum, Action<string[]> run)
        {
            var command = Program.CreateCommand(name, description);
            var arguments = new Argument<string[]>("inputs") { Arity = maximum == int.MaxValue ? ArgumentArity.OneOrMore : new ArgumentArity(minimum, maximum) };
            command.Add(arguments);
            command.SetAction(result =>
            {
                run(result.GetRequiredValue(arguments));
                return 0;
            });
            root.Add(command);
        }
        Add("pack-sdk-layout", "Compose a compiler with standalone application packs.", 7, 8, PackSdk);
        Add("source-runtime-layout", "Stage the two VMR shared frameworks.", 7, 7, Runtime);
        Add("runtime-project", "Project standalone runtime managed sources.", 4, 4, RuntimeSync.Project);
        Add("runtime-qualify", "Qualify the standalone runtime using projected Build inputs.", 4, 4, RuntimeSync.Qualify);
        Add("runtime-native-sources", "Prepare native runtime sources and version inputs.", 4, 4, NativeSources);
        Add("runtime-native-versions", "Generate native runtime version files.", 8, 8, args => NativeVersions.Write(args));
        Add("native-plan", "Project or replay System.Native Ninja commands.", 1, int.MaxValue, args => NativePlan.Dispatch(false, args));
        Add("coreclr-plan", "Project or replay CoreCLR Ninja commands.", 1, int.MaxValue, args => NativePlan.Dispatch(true, args));
        Add("sdk-native-base", "Verify clean native products and stage stable VMR SDK roots.", 7, 9, args => DistributionArchives.StageNative(args, NativeStage.Base));
        Add("sdk-native-edit", "Reassemble runtime roots with edited native products.", 6, 8, args => DistributionArchives.StageNative(args, NativeStage.Edit));
        Add("sdk-native-packs", "Reassemble diagnostic VMR packs after staging the runtime.", 6, 8, args => DistributionArchives.StageNative(args, NativeStage.Packs));
        Add("sdk-native-parity", "Compare a relinked diagnostic SDK against an independent VMR.", 8, 8, DistributionArchives.NativeParity);
        Add("sdk-zstd", "Recompress an SDK installer without changing the tar stream.", 4, 4, SdkExtraction.Recompress);
        Add("sdk-layout", "Extract a declared SDK inventory and package overlays.", 9, int.MaxValue, SdkExtraction.Extract);
    }

    private static void Install(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, Executable);
        }
    }

    private static void PackSdk(string[] args)
    {
        var compiler = args[0];
        var output = args[1];
        const string hostPack = "Microsoft.NETCore.App.Host.";
        var props = Path.Combine(compiler, "sdk", SdkVersion, "Microsoft.NETCoreSdk.BundledVersions.props");
        var identifiers = XDocument.Load(props).Descendants()
            .Where(element => element.Name.LocalName == "NETCoreSdkRuntimeIdentifier").Select(element => element.Value).ToArray();
        if (identifiers is not [var rid] || !Regex.IsMatch(rid, @"\A(linux|[a-z][a-z0-9]*([.][0-9]+)+)-(arm64|x64)\z"))
        {
            throw new InvalidDataException("Expected a single Linux NETCoreSdkRuntimeIdentifier in " + props);
        }
        var portableRid = "linux-" + rid.Split('-')[1];
        if (args[2] != $"{RuntimeVersion}/runtimes/{portableRid}/native/apphost")
        {
            throw new InvalidDataException("Apphost pack does not match NETCoreSdkRuntimeIdentifier " + rid);
        }
        Directory.CreateDirectory(output);
        foreach (var name in new[] { "host", "shared", "sdk" })
        {
            Staging.CopyDirectory(Path.Combine(compiler, name), Path.Combine(output, name), []);
        }
        File.Copy(Path.Combine(compiler, "dotnet"), Path.Combine(output, "dotnet"));
        var packs = Path.Combine(output, "packs");
        var aspnet = args.Length == 8 ? args[7] : Path.Combine(compiler, "packs/Microsoft.AspNetCore.App.Ref");
        Staging.CopyDirectory(aspnet, Path.Combine(packs, "Microsoft.AspNetCore.App.Ref"), []);
        Staging.CopyDirectory(args[4], Path.Combine(packs, "Microsoft.NETCore.App.Ref"), []);
        Staging.CopyDirectory(args[5], Path.Combine(packs, "Microsoft.NETCore.App.Runtime." + portableRid), []);
        var portable = Path.Combine(packs, hostPack + portableRid);
        var apphost = Staging.Under(portable, args[2]);
        if (args[3] == "file")
        {
            Install(args[6], apphost);
        }
        else if (args[3] == "tree")
        {
            Staging.CopyDirectory(args[6], portable, []);
        }
        else
        {
            throw new InvalidDataException("Expected apphost file or tree");
        }
        if (rid != portableRid)
        {
            Install(apphost, Path.Combine(packs, hostPack + rid, RuntimeVersion, "runtimes", rid, "native/apphost"));
        }
    }

    private static void Runtime(string[] args)
    {
        var output = args[0];
        Directory.CreateDirectory(output);
        foreach (var path in args[2..])
        {
            var destination = Staging.Under(output, Path.GetFileName(path));
            if (Path.Exists(destination))
            {
                throw new InvalidDataException("Duplicate staged input: " + path);
            }
            if (Directory.Exists(path))
            {
                Staging.CopyDirectory(path, destination, []);
            }
            else
            {
                File.Copy(path, destination);
            }
        }
        if (!File.Exists(Path.Combine(output, "host/fxr", RuntimeVersion, "libhostfxr.so")) ||
            !OperatingSystem.IsWindows() && (File.GetUnixFileMode(Path.Combine(output, "dotnet")) & UnixFileMode.UserExecute) == 0)
        {
            throw new InvalidDataException("Missing VMR host or executable muxer");
        }
        foreach (var framework in new[] { "Microsoft.NETCore.App", "Microsoft.AspNetCore.App" })
        {
            var stamp = Path.Combine(output, "shared", framework, RuntimeVersion, ".version");
            if (File.ReadLines(stamp).Take(2).ToArray() is not [var commit, RuntimeVersion] || commit != args[1])
            {
                throw new InvalidDataException($"Expected {framework} {RuntimeVersion} from VMR commit {args[1]}");
            }
        }
    }

    private static void NativeSources(string[] args)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Native runtime preparation requires Unix file modes");
        }
        var prefix = "runtime-" + args[1] + "/";
        using var scratch = new NativeScratch();
        string[] subtrees = ["eng/native", "eng/common/native", "src/coreclr", "src/native"];
        string? Select(string name)
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return null;
            }
            var relative = name[prefix.Length..];
            return relative == "eng/Versions.props" || subtrees.Any(path =>
                relative == path || relative.StartsWith(path + "/", StringComparison.Ordinal)) ? relative : null;
        }
        SdkExtraction.Unpack(args[0], scratch.Root, Select);
        foreach (var subtree in subtrees)
        {
            if (!Directory.Exists(Path.Combine(scratch.Root, subtree)))
            {
                throw new InvalidDataException("Missing native runtime source directory: " + subtree);
            }
        }
        var version = Path.Combine(scratch.Root, "eng/native/version");
        var properties = Path.Combine(scratch.Root, "eng/Versions.props");
        var obj = Directory.CreateDirectory(Path.Combine(scratch.Root, "artifacts/obj")).FullName;
        NativeVersions.Write([properties, Path.Combine(version, "_version.h"), Path.Combine(version, "runtime_version.h"),
            Path.Combine(version, "_version.c"), args[1], Path.Combine(obj, "_version.h"), Path.Combine(obj, "runtime_version.h"),
            Path.Combine(obj, "_version.c")], args[2]);
        File.Delete(properties);
        foreach (var path in new[] { "eng", "eng/common", "src", "artifacts", "artifacts/obj" })
        {
            File.SetUnixFileMode(Path.Combine(scratch.Root, path), Executable);
        }
        foreach (var file in new[] { "_version.h", "runtime_version.h", "_version.c" })
        {
            File.SetUnixFileMode(Path.Combine(obj, file), (UnixFileMode)0x1a4);
        }
        NativeToolchainArchive.Write(scratch.Root, args[3]);
    }
}
