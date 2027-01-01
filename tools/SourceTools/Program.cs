using System.CommandLine;

namespace RulesMSBuild.SourceTools;

internal static class Program
{
    public static int Main(string[] args)
    {
        var root = CliHost.CreateRoot("Prepare, assemble and verify source-built SDKs and runtimes.");
        SourceLayouts.AddCommands(root);
        WorkerLayers.AddCommands(root);
        DistributionArchives.AddCommands(root);

        var prepareSdk = CliHost.CreateCommand("prepare-sdk", "Prepare source-built SDK archive inputs.", passthrough: true);
        var sourceDir = new Argument<string>("source-dir");
        var rc = new Argument<string>("rc");
        var raw = new Argument<string>("raw");
        var script = new Argument<string>("script");
        var pin = new Argument<string>("pin");
        var sources = new Argument<string>("sources");
        var bootstrap = new Argument<string>("bootstrap");
        var splitSources = new Option<bool>("--split-sources");
        prepareSdk.Add(splitSources);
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
                parseResult.GetValue(splitSources),
                parseResult.UnmatchedTokens.ToArray());
            return 0;
        });
        root.Add(prepareSdk);

        return CliHost.Run(root, args);
    }
}
