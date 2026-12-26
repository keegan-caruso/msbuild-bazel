using System.CommandLine;

namespace RulesMSBuild.GraphBuild;

internal static class Program
{
    public static int Main(string[] args)
    {
        Environment.SetEnvironmentVariable(CppHelperBinding.RestorePhase, null);
        var root = CliHost.CreateRoot("Execute fresh MSBuild static graphs and publish declared outputs.");

        var stagePackages = CliHost.CreateCommand("stage-packages", "Stage read-only prepared restore packages.");
        var preparedArg = new Argument<string>("prepared");
        var packagesArg = new Argument<string>("packages");
        stagePackages.Add(preparedArg);
        stagePackages.Add(packagesArg);
        stagePackages.SetAction(parseResult =>
        {
            PreparedPackageStaging.StagePackages(parseResult.GetRequiredValue(preparedArg), parseResult.GetRequiredValue(packagesArg));
            return 0;
        });
        root.Add(stagePackages);

        var publish = CliHost.CreateCommand("publish", "Publish verified outputs from a staged graph directory.");
        var pubContract = new Argument<string>("contract");
        var pubStaging = new Argument<string>("staging");
        var pubOutput = new Argument<string>("output");
        var pubTarget = new Argument<string>("target");
        var pubRetain = new Argument<string>("retain");
        var pubPlan = new Argument<string?>("plan") { DefaultValueFactory = _ => null };
        publish.Add(pubContract);
        publish.Add(pubStaging);
        publish.Add(pubOutput);
        publish.Add(pubTarget);
        publish.Add(pubRetain);
        publish.Add(pubPlan);
        publish.SetAction(parseResult =>
        {
            GraphPublication.Publish(
                parseResult.GetRequiredValue(pubContract),
                parseResult.GetRequiredValue(pubStaging),
                parseResult.GetRequiredValue(pubOutput),
                parseResult.GetRequiredValue(pubTarget),
                parseResult.GetRequiredValue(pubRetain) == "1",
                parseResult.GetValue(pubPlan));
            return 0;
        });
        root.Add(publish);

        var sandboxAction = CliHost.CreateCommand("sandbox-action", "Run a direct local Bazel sandbox build.", passthrough: true);
        var sandboxSdk = new Argument<string>("sdk");
        var sandboxContract = new Argument<string>("contract");
        var sandboxOutput = new Argument<string>("output");
        var sandboxPlan = new Argument<string>("plan");
        sandboxAction.Add(sandboxSdk);
        sandboxAction.Add(sandboxContract);
        sandboxAction.Add(sandboxOutput);
        sandboxAction.Add(sandboxPlan);
        sandboxAction.SetAction(parseResult =>
        {
            IsolatedDotnet.ApplyProcess();
            return SandboxBuild.Run([
                parseResult.GetRequiredValue(sandboxSdk),
                parseResult.GetRequiredValue(sandboxContract),
                parseResult.GetRequiredValue(sandboxOutput),
                parseResult.GetRequiredValue(sandboxPlan),
                .. parseResult.UnmatchedTokens
            ]);
        });
        root.Add(sandboxAction);

        AddRunnerCommand(root, "inspect", "Evaluate and report graph nodes without building.", needsOutput: false, optionalTarget: false, allowPublish: false);
        AddRunnerCommand(root, "prepare", "Create a portable prepared Restore directory.", needsOutput: true, optionalTarget: false, allowPublish: false);
        AddRunnerCommand(root, "partition-restore", "Create a portable partition Restore tree.", needsOutput: true, optionalTarget: false, allowPublish: false);
        AddRunnerCommand(root, "build", "Build an already-restored MSBuild graph.", needsOutput: false, optionalTarget: true, allowPublish: false);
        AddRunnerCommand(root, "action", "Restore and build an MSBuild graph action.", needsOutput: false, optionalTarget: true, allowPublish: true);

        return CliHost.Run(root, args);
    }

    private static void AddRunnerCommand(RootCommand root, string name, string description, bool needsOutput, bool optionalTarget, bool allowPublish)
    {
        var command = CliHost.CreateCommand(name, description);
        var workspace = new Argument<string>("root");
        var contract = new Argument<string>("contract");
        var report = new Argument<string>("report");
        command.Add(workspace);
        command.Add(contract);
        command.Add(report);

        Argument<string>? output = null;
        if (needsOutput)
        {
            output = new Argument<string>("output");
            command.Add(output);
        }

        Argument<string>? target = null;
        if (optionalTarget)
        {
            target = new Argument<string>("target") { DefaultValueFactory = _ => "Build" };
            command.Add(target);
        }

        Option<string[]?>? publishOption = null;
        if (allowPublish)
        {
            publishOption = new Option<string[]?>("--publish")
            {
                Description = "Publish outputs in-process after build (<destination> <retain> [plan]).",
                Arity = new ArgumentArity(2, 3),
                AllowMultipleArgumentsPerToken = true
            };
            command.Add(publishOption);
        }

        command.SetAction(parseResult =>
        {
            var rootDir = parseResult.GetRequiredValue(workspace);
            var contractPath = parseResult.GetRequiredValue(contract);
            var reportPath = parseResult.GetRequiredValue(report);
            string[] runnerArgs;
            string requested = "Build";
            if (output is not null)
            {
                runnerArgs = [name, rootDir, contractPath, reportPath, parseResult.GetRequiredValue(output)];
            }
            else if (target is not null)
            {
                requested = parseResult.GetRequiredValue(target);
                runnerArgs = [name, rootDir, contractPath, reportPath, requested];
            }
            else
            {
                runnerArgs = [name, rootDir, contractPath, reportPath];
            }

            var result = GraphRunner.Run(runnerArgs, GraphRunOptions.Read(), out var published);
            if (result == 0 && publishOption is not null && parseResult.GetValue(publishOption) is [var destination, var keep, .. var rest])
            {
                GraphPublication.Publish(contractPath, Path.GetDirectoryName(reportPath)!, destination, requested, keep == "1", rest.ElementAtOrDefault(0), handoff: published);
            }
            return result;
        });
        root.Add(command);
    }
}
