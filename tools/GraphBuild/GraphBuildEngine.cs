using Microsoft.Build.Execution;
using Microsoft.Build.Graph;

namespace RulesMSBuild.GraphBuild;

internal sealed record GraphBuildOutcome(
    bool Succeeded,
    MSBuildEvaluationCounter? Evaluation,
    Func<TemporaryOutputs, int> DiscardTemporaryOutputs,
    Action<GraphVerification, GraphInputs> Verify)
{
    internal static GraphBuildOutcome Failed(MSBuildEvaluationCounter? evaluation = null) =>
        new(false, evaluation, _ => 0, (_, _) => { });
}

internal interface IGraphBuildEngine
{
    bool ForceSingleNodeRestore
    {
        get;
    }

    GraphBuildOutcome Execute(
        GraphContract contract,
        GraphInputs inputs,
        string target,
        string reportPath,
        GraphRunOptions options);
}

internal static class GraphBuildEngine
{
    internal static IGraphBuildEngine Select(GraphContract contract) =>
        contract.ExecutionEngine switch
        {
            GraphEngine.DesktopGraphHost => new DesktopGraphBuildEngine(DesktopGraph.Host(contract)),
            GraphEngine.InProcess when contract.ToolProperties?.Keys.Contains("DesktopGraphHost", StringComparer.OrdinalIgnoreCase) != true
                => new InProcGraphBuildEngine(),
            _ => throw new InvalidDataException("Invalid graph ExecutionEngine or conflicting DesktopGraphHost binding. Rerun sync."),
        };
}

internal sealed class InProcGraphBuildEngine : IGraphBuildEngine
{
    public bool ForceSingleNodeRestore => false;

    public GraphBuildOutcome Execute(
        GraphContract contract,
        GraphInputs inputs,
        string target,
        string reportPath,
        GraphRunOptions options)
    {
        if (options.AppHost is { } appHost)
        {
            foreach (var node in inputs.Graph.ProjectNodes)
            {
                appHost.Bind(node.ProjectInstance);
            }
        }
        var buildEvaluation = new MSBuildEvaluationCounter(verbosity: Microsoft.Build.Framework.LoggerVerbosity.Quiet);
        var parameters = new BuildParameters(inputs.Collection)
        {
            MaxNodeCount = options.SingleNode ? 1 : 4,
            EnableNodeReuse = false,
            Loggers = [new Microsoft.Build.Logging.ConsoleLogger(Microsoft.Build.Framework.LoggerVerbosity.Minimal), buildEvaluation],
        };
        if (options.DebugBinlog)
        {
            parameters.Loggers = parameters.Loggers.Append(new Microsoft.Build.Logging.BinaryLogger
            {
                Parameters = Path.ChangeExtension(reportPath, ".binlog") + ";ProjectImports=None"
            });
        }
        using var manager = new BuildManager();
        var flags = inputs.Graph.ProjectNodes.Any(node => inputs.For(node).CompilerReferencesComplete)
            ? BuildRequestDataFlags.ProvideProjectStateAfterBuild
            : BuildRequestDataFlags.None;
        var result = manager.Build(parameters, new GraphBuildRequestData(inputs.Graph, [target], null, flags));
        if (result.OverallResult != BuildResultCode.Success)
        {
            if (result.Exception is not null)
            {
                Console.Error.WriteLine(result.Exception);
            }
            foreach (var pair in result.ResultsByNode)
            {
                if (pair.Value.Exception is not null)
                {
                    Console.Error.WriteLine(pair.Key.ProjectInstance.FullPath + ": " + pair.Value.Exception);
                }
            }
            return GraphBuildOutcome.Failed(buildEvaluation);
        }
        if (contract.ExternalProjects is { Count: > 0 } producers)
        {
            foreach (var path in producers.Keys)
            {
                if (buildEvaluation.CompilerProjects.ContainsKey(inputs.Files.ResolveInput(path)))
                {
                    throw new InvalidDataException("External project unexpectedly compiled: " + path);
                }
            }
        }
        return new GraphBuildOutcome(
            true,
            buildEvaluation,
            temporaryOutputs => temporaryOutputs.Discard(result),
            (verification, _) => verification.VerifyFreshBuild(result));
    }
}

internal sealed class DesktopGraphBuildEngine(string host) : IGraphBuildEngine
{
    public bool ForceSingleNodeRestore => true;

    public GraphBuildOutcome Execute(
        GraphContract contract,
        GraphInputs inputs,
        string target,
        string reportPath,
        GraphRunOptions options)
    {
        var desktop = DesktopGraph.Build(
            host,
            inputs,
            contract.SdkVersion,
            options.DebugBinlog ? Path.ChangeExtension(reportPath, ".binlog") : null);
        if (desktop is null)
        {
            return GraphBuildOutcome.Failed();
        }
        return new GraphBuildOutcome(
            true,
            Evaluation: null,
            DiscardTemporaryOutputs: _ => 0,
            Verify: (verification, graphInputs) =>
            {
                foreach (var (node, references) in desktop)
                {
                    graphInputs.VerifyCompilerReferences(node, references);
                    verification.VerifyNode(node);
                }
            });
    }
}
