using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RulesMSBuild;
using RulesMSBuild.BuildLauncher;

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
            if (Runfiles.TryResolveLaunchRequest(out var requestPath, out var files, out var context))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(requestPath));
                if (doc.RootElement.TryGetProperty("mode", out _))
                {
                    return GraphDispatch.Run(SyncLaunch.Configure(requestPath, files, context, args));
                }
                if (doc.RootElement.TryGetProperty("command", out _))
                {
                    var diagnostic = Read(requestPath, ArtifactJson.Default.DiagnosticLaunch);
                    var workspace = Environment.GetEnvironmentVariable("BUILD_WORKSPACE_DIRECTORY")
                        ?? throw new InvalidOperationException("Run with bazel run");
                    return BuildExplanation.Run(workspace, diagnostic.Target, args, diagnostic.Command == "profile");
                }
                return TestProtocolLaunch.Run(Read(requestPath, ArtifactJson.Default.TestProtocolRequest), args, files);
            }
            if (args is ["install", var binary, var destination])
            {
                return GraphDispatch.Install(binary, destination);
            }
            if (args is ["graph", var graphManifest] && graphManifest.StartsWith('@'))
            {
                return GraphDispatch.Graph(File.ReadAllLines(graphManifest[1..]));
            }
            if (args is ["graph", .. var graphArgs])
            {
                return GraphDispatch.Graph(graphArgs);
            }
            if (args is ["bootstrap", var dotnet, var project, var output, var home, var map, var reuse, var feed])
            {
                return GraphDispatch.Bootstrap(dotnet, Path.GetFullPath(project), Path.GetFullPath(output), home == "1", map == "1", reuse == "1", feed);
            }
            if (args is ["metadata", var tree, var index, var expected, var entry, var metadataOutput, .. var names])
            {
                return Staging.Metadata(tree, index, expected, entry, metadataOutput, names);
            }
            if (args is ["runtime", var runtimeManifest])
            {
                return Staging.Runtime(runtimeManifest.StartsWith('@') ? runtimeManifest[1..] : runtimeManifest);
            }
            if (args is ["copy", var source, var copyOutput, var assembly])
            {
                return Staging.CopyProject(source, copyOutput, assembly);
            }
            if (args is ["explain" or "profile", var explainRoot, var explainTarget, .. var explainArgs])
            {
                return BuildExplanation.Run(explainRoot, explainTarget, explainArgs, args[0] == "profile");
            }
            if (args is [var legacyRoot, _, "--explain" or "--profile", var legacyTarget, .. var legacyArgs])
            {
                return BuildExplanation.Run(legacyRoot, legacyTarget, legacyArgs, args[2] == "--profile");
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
            if (args is ["runtime-layout", var runtimeLayout, var runtimeManifestArg] && runtimeManifestArg.StartsWith('@'))
            {
                RuntimeLayouts.Compose(Read(runtimeLayout, ArtifactJson.Default.RuntimeLayoutRequest), runtimeManifestArg[1..]);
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
            if (args is ["prepare-sdk", var sourceDir, var rc, var raw, var script, var pin, var sources, var bootstrap, .. var replacements])
            {
                SourceSdkArchives.Prepare(sourceDir, rc, raw, script, pin, sources, bootstrap, replacements);
                return 0;
            }
            if (args is ["native-toolchain", var nativeExtraction])
            {
                NativeToolchain.Extract(Read(nativeExtraction, ArtifactJson.Default.NativeToolchainRequest));
                return 0;
            }
            if (args is ["native-toolchain-packages", var nativePackages])
            {
                NativeToolchainPackages.Assemble(Read(nativePackages, ArtifactJson.Default.NativeToolchainPackagesRequest));
                return 0;
            }
            if (args.Length >= 2 && args[0] == "test-protocol")
            {
                return TestProtocolLaunch.Run(Read(args[1], ArtifactJson.Default.TestProtocolRequest), args[2..]);
            }

            throw new ArgumentException("Expected layout/runtime-layout/graph-output/validate-packages/extract/prepare-sdk/native-toolchain/native-toolchain-packages/test-protocol/select/graph/bootstrap/metadata/runtime/copy/install/explain/profile");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
