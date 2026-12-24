using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RulesMSBuild;

namespace RulesMSBuild.ArtifactTools;

internal static class Program
{
    private static T Read<T>(string path, JsonTypeInfo<T> type) => JsonSerializer.Deserialize(File.ReadAllText(path), type)!;
    internal static string Safe(string value)
    {
        if (string.IsNullOrEmpty(value) || !RelativePathComponents.IsSafeRelative(value) || value.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new InvalidDataException("Unsafe logical path: " + value);
        }

        return value;
    }
    internal static void Copy(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target))
        {
            if (!File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(target)))
            {
                throw new InvalidDataException("Conflicting runtime/input destination: " + target);
            }

            return;
        }
        File.Copy(source, target);
    }
    public static int Main(string[] args)
    {
        try
        {
            if (Environment.GetEnvironmentVariable("RULES_MSBUILD_LAUNCH_REQUEST") is { Length: > 0 } request)
            {
                var files = Runfiles.ForLauncher(out _);
                return TestProtocolLaunch.Run(Read(files.Resolve(request), ArtifactJson.Default.TestProtocolRequest), args, files);
            }
            if (args is ["explain", var explainRoot, var explainTarget, .. var explainArgs])
            {
                return BuildExplanation.Run(explainRoot, explainTarget, explainArgs);
            }
            if (args is ["graph-output", var graphOutput])
            {
                GraphOutputs.Export(Read(graphOutput, ArtifactJson.Default.GraphOutputRequest));
                return 0;
            }
            if (args is ["select", var contractPath, var selectionPath])
            {
                ContractSelection.Write(contractPath, selectionPath);
                return 0;
            }
            if (args is ["layout", var layout, var manifest] && manifest.StartsWith('@'))
            {
                ArtifactLayouts.Compose(Read(layout, ArtifactJson.Default.LayoutRequest), manifest[1..]);
                return 0;
            }
            if (args is ["runtime-layout", var runtimeLayout, var runtimeManifest] && runtimeManifest.StartsWith('@'))
            {
                RuntimeLayouts.Compose(Read(runtimeLayout, ArtifactJson.Default.RuntimeLayoutRequest), runtimeManifest[1..]);
                return 0;
            }
            if (args is ["validate-packages", var packages, var receipt])
            {
                Package.Validate(Read(packages, ArtifactJson.Default.PackageRequestArray), receipt);
                return 0;
            }
            if (args is ["extract", var extraction])
            {
                Package.Extract(Read(extraction, ArtifactJson.Default.PackageRequest));
                return 0;
            }
            if (args is ["native-toolchain", var nativeExtraction])
            {
                NativeToolchain.Extract(Read(nativeExtraction, ArtifactJson.Default.NativeToolchainRequest));
                return 0;
            }
            if (args.Length >= 2 && args[0] == "test-protocol")
            {
                return TestProtocolLaunch.Run(Read(args[1], ArtifactJson.Default.TestProtocolRequest), args[2..]);
            }

            throw new ArgumentException("Expected layout/runtime-layout/graph-output/validate-packages/extract/native-toolchain/test-protocol/select/explain");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
