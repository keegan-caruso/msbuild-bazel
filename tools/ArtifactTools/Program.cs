using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RulesMSBuild;

namespace RulesMSBuild.ArtifactTools;

internal static class Program
{
    internal static T Read<T>(string path, JsonTypeInfo<T> type) => JsonSerializer.Deserialize(File.ReadAllText(path), type)!;

    internal static void Copy(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target))
        {
            if (!FilesEqual(source, target))
            {
                throw new InvalidDataException("Conflicting runtime/input destination: " + target);
            }

            return;
        }
        File.Copy(source, target);
    }

    private static bool FilesEqual(string source, string target)
    {
        using var left = File.OpenRead(source);
        using var right = File.OpenRead(target);
        if (left.Length != right.Length)
        {
            return false;
        }
        var leftBuffer = new byte[65536];
        var rightBuffer = new byte[65536];
        while (true)
        {
            var leftRead = left.ReadAtLeast(leftBuffer, leftBuffer.Length, throwOnEndOfStream: false);
            var rightRead = right.ReadAtLeast(rightBuffer, rightBuffer.Length, throwOnEndOfStream: false);
            if (leftRead != rightRead || !leftBuffer.AsSpan(0, leftRead).SequenceEqual(rightBuffer.AsSpan(0, rightRead)))
            {
                return false;
            }
            if (leftRead == 0)
            {
                return true;
            }
        }
    }
    public static int Main(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindows() && args is [DiscoveryGroup.Command, .. var discoveryArgs] &&
                Environment.GetEnvironmentVariable(DiscoveryGroup.Host) is { } discoveryHost)
            {
                return DiscoveryGroup.Run(discoveryHost, discoveryArgs);
            }
            if (Runfiles.TryResolveLaunchRequest(out var requestPath, out var files, out var context))
            {
                using var input = File.OpenRead(requestPath);
                using var doc = JsonDocument.Parse(input);
                var request = doc.RootElement;
                switch (request.TryGetProperty("mode", out _), request.TryGetProperty("command", out _), request.TryGetProperty("testOptions", out _))
                {
                    case (true, false, false):
                        var sync = request.Deserialize(ArtifactJson.Default.SyncLaunch)!;
                        return ProcessRunner.Run(sync.Configure(files, context, args), "Could not start the SDK");
                    case (false, true, false):
                        var diagnostic = request.Deserialize(ArtifactJson.Default.DiagnosticLaunch)!;
                        var profile = diagnostic.Command switch
                        {
                            "profile" => true,
                            "explain" => false,
                            _ => throw new InvalidDataException("Unknown diagnostic command: " + diagnostic.Command)
                        };
                        var workspace = Environment.GetEnvironmentVariable("BUILD_WORKSPACE_DIRECTORY")
                            ?? throw new InvalidOperationException("Run with bazel run");
                        return BuildExplanation.Run(workspace, diagnostic.Target, args, profile);
                    case (false, false, true):
                        return TestProtocolLaunch.Run(request.Deserialize(ArtifactJson.Default.TestProtocolRequest)!, args, files);
                    default:
                        throw new InvalidDataException("Missing or ambiguous launch request type");
                }
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }

        var root = CliHost.CreateRoot("Compose MSBuild artifacts, verify NuGet packages, run tests, and dispatch graph builds.");
        GraphDispatch.AddCommands(root);
        root.Add(BuildExplanation.CreateCommand(profile: false));
        root.Add(BuildExplanation.CreateCommand(profile: true));

        var graphOutput = CliHost.CreateCommand("graph-output", "Export a single file or directory from a graph workspace.");
        var graphOutputReq = new Argument<string>("request");
        graphOutput.Add(graphOutputReq);
        graphOutput.SetAction(parseResult =>
        {
            GraphOutputs.Export(Read(parseResult.GetRequiredValue(graphOutputReq), ArtifactJson.Default.GraphOutputRequest));
            return 0;
        });
        root.Add(graphOutput);

        var select = CliHost.CreateCommand("select", "Project a synchronized graph contract for one or more partitions.");
        var contractPath = new Argument<string>("contract");
        var selectionPath = new Argument<string>("selection");
        select.Add(contractPath);
        select.Add(selectionPath);
        select.SetAction(parseResult =>
        {
            ContractSelection.Write(parseResult.GetRequiredValue(contractPath), parseResult.GetRequiredValue(selectionPath));
            return 0;
        });
        root.Add(select);

        var layout = CliHost.CreateCommand("layout", "Compose a directory layout from a JSON request and @manifest.");
        var layoutReq = new Argument<string>("request");
        var layoutManifest = new Argument<string>("manifest");
        layout.Add(layoutReq);
        layout.Add(layoutManifest);
        layout.SetAction(parseResult =>
        {
            var manifest = parseResult.GetRequiredValue(layoutManifest);
            if (!manifest.StartsWith('@'))
            {
                throw new ArgumentException("Expected @manifest parameter file");
            }
            ArtifactLayouts.Compose(Read(parseResult.GetRequiredValue(layoutReq), ArtifactJson.Default.LayoutRequest), manifest[1..]);
            return 0;
        });
        root.Add(layout);

        var runtimeLayout = CliHost.CreateCommand("runtime-layout", "Compose a .NET runtime layout from a JSON request and @manifest.");
        var runtimeLayoutReq = new Argument<string>("request");
        var runtimeLayoutManifest = new Argument<string>("manifest");
        runtimeLayout.Add(runtimeLayoutReq);
        runtimeLayout.Add(runtimeLayoutManifest);
        runtimeLayout.SetAction(parseResult =>
        {
            var manifest = parseResult.GetRequiredValue(runtimeLayoutManifest);
            if (!manifest.StartsWith('@'))
            {
                throw new ArgumentException("Expected @manifest parameter file");
            }
            RuntimeLayouts.Compose(Read(parseResult.GetRequiredValue(runtimeLayoutReq), ArtifactJson.Default.RuntimeLayoutRequest), manifest[1..]);
            return 0;
        });
        root.Add(runtimeLayout);

        var validatePackages = CliHost.CreateCommand("validate-packages", "Validate locked NuGet package archives and write a receipt.");
        var packagesArg = new Argument<string>("packages");
        var receiptArg = new Argument<string>("receipt");
        validatePackages.Add(packagesArg);
        validatePackages.Add(receiptArg);
        validatePackages.SetAction(parseResult =>
        {
            Package.Validate(Read(parseResult.GetRequiredValue(packagesArg), ArtifactJson.Default.PackageRequestArray), parseResult.GetRequiredValue(receiptArg));
            return 0;
        });
        root.Add(validatePackages);

        var extract = CliHost.CreateCommand("extract", "Validate and extract a locked NuGet package archive.");
        var extractReq = new Argument<string>("request");
        extract.Add(extractReq);
        extract.SetAction(parseResult =>
        {
            Package.Extract(Read(parseResult.GetRequiredValue(extractReq), ArtifactJson.Default.PackageRequest));
            return 0;
        });
        root.Add(extract);

        var prepareSdk = CliHost.CreateCommand("prepare-sdk", "Prepare source-built SDK archive inputs.", passthrough: true);
        var sourceDir = new Argument<string>("source-dir");
        var rc = new Argument<string>("rc");
        var raw = new Argument<string>("raw");
        var script = new Argument<string>("script");
        var pin = new Argument<string>("pin");
        var sources = new Argument<string>("sources");
        var bootstrap = new Argument<string>("bootstrap");
        prepareSdk.Add(sourceDir);
        prepareSdk.Add(rc);
        prepareSdk.Add(raw);
        prepareSdk.Add(script);
        prepareSdk.Add(pin);
        prepareSdk.Add(sources);
        prepareSdk.Add(bootstrap);
        prepareSdk.SetAction(parseResult =>
        {
            SourceSdkArchives.Prepare(
                parseResult.GetRequiredValue(sourceDir),
                parseResult.GetRequiredValue(rc),
                parseResult.GetRequiredValue(raw),
                parseResult.GetRequiredValue(script),
                parseResult.GetRequiredValue(pin),
                parseResult.GetRequiredValue(sources),
                parseResult.GetRequiredValue(bootstrap),
                parseResult.UnmatchedTokens.ToArray());
            return 0;
        });
        root.Add(prepareSdk);

        var nativeToolchain = CliHost.CreateCommand("native-toolchain", "Extract a verified native toolchain archive.");
        var nativeReq = new Argument<string>("request");
        nativeToolchain.Add(nativeReq);
        nativeToolchain.SetAction(parseResult =>
        {
            NativeToolchain.Extract(Read(parseResult.GetRequiredValue(nativeReq), ArtifactJson.Default.NativeToolchainRequest));
            return 0;
        });
        root.Add(nativeToolchain);

        var nativePackages = CliHost.CreateCommand("native-toolchain-packages", "Assemble native toolchain packages into a sysroot.");
        var nativePackagesReq = new Argument<string>("request");
        nativePackages.Add(nativePackagesReq);
        nativePackages.SetAction(parseResult =>
        {
            NativeToolchainPackages.Assemble(Read(parseResult.GetRequiredValue(nativePackagesReq), ArtifactJson.Default.NativeToolchainPackagesRequest));
            return 0;
        });
        root.Add(nativePackages);

        var testProtocol = CliHost.CreateCommand("test-protocol", "Run an application, executable test, MTP or VSTest suite.", passthrough: true);
        var testReq = new Argument<string>("request");
        testProtocol.Add(testReq);
        testProtocol.SetAction(parseResult => TestProtocolLaunch.Run(
            Read(parseResult.GetRequiredValue(testReq), ArtifactJson.Default.TestProtocolRequest),
            parseResult.UnmatchedTokens.ToArray()));
        root.Add(testProtocol);

        return CliHost.Run(root, args);
    }
}
