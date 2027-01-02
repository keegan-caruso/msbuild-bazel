using System.CommandLine;
using System.CommandLine.Help;

namespace RulesMSBuild.SourceTools;

internal static class Program
{
    internal static Command CreateCommand(string name, string description)
    {
        var command = new Command(name, description);
        command.Options.Add(new HelpOption());
        return command;
    }

    public static int Main(string[] args)
    {
        var root = new RootCommand("Prepare, assemble and verify source-built SDKs and runtimes.");
        foreach (var option in root.Options)
        {
            option.Recursive = false;
        }
        SourceLayouts.AddCommands(root);
        WorkerLayers.AddCommands(root);
        DistributionArchives.AddCommands(root);

        var prepareSdk = new Command("prepare-sdk", "Prepare source-built SDK archive inputs.") { TreatUnmatchedTokensAsErrors = false };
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

        try
        {
            var parser = new ParserConfiguration { ResponseFileTokenReplacer = null, EnablePosixBundling = false };
            return root.Parse(args, parser).Invoke(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
