using System.Diagnostics;

namespace RulesMSBuild.ArtifactTools;

internal sealed record SyncLaunch(string Mode, string Dotnet, string Runner, string Version, string[] Arguments,
    bool SingleNode, string? Mappings, string? Prepared, string? Inputs, bool Portable = false)
{
    internal ProcessStartInfo Configure(Runfiles files, string context, string[] args)
    {
        var workspace = Environment.GetEnvironmentVariable("BUILD_WORKSPACE_DIRECTORY");
        if (Mode == "inspect" && args.Length > 0 && !args[0].StartsWith('-'))
        {
            workspace = args[0];
            args = args[1..];
        }
        workspace ??= Mode == "inspect" ? Environment.CurrentDirectory : throw new InvalidOperationException("Run with bazel run");
        var start = new ProcessStartInfo(files.Resolve(Dotnet));
        var root = Path.GetDirectoryName(start.FileName)!;
        start.Environment["DOTNET_ROOT"] = root;
        IsolatedDotnet.Apply(start.Environment);
        if (Portable)
        {
            start.Environment["DOTNET_ReadyToRun"] = "0";
        }
        if (SingleNode)
        {
            start.Environment["RULES_MSBUILD_GRAPH_SINGLE_NODE"] = "1";
        }
        start.ArgumentList.Add(files.Resolve(Runner));
        string[] prefix = Mode switch
        {
            "publish" => ["publish", files.Resolve(Prepared!), workspace],
            "nuget-update" => ["nuget-update", workspace, root],
            "init" => ["init", workspace, Path.Combine(root, "sdk", Version)],
            "update" => ["update", workspace, Path.Combine(root, "sdk", Version)],
            "sync" => [workspace, Path.Combine(root, "sdk", Version)],
            "inspect" => ["inspect", workspace, Path.Combine(root, "sdk", Version)],
            _ => throw new InvalidDataException("Unexpected synchronization mode")
        };
        if (Mode == "nuget-update" && !args.Any(arg => arg.Split('=', ':')[0] is "--http-cache" or "--no-http-cache"))
        {
            args = [.. args, "--no-http-cache"];
        }
        string[] mappings = Mappings == null ? [] : ["--mappings", files.Resolve(Mappings)];
        string[] inputs = Inputs == null ? [] : ["--inputs", files.Resolve(Inputs), "--runfiles", context];
        var arguments = Mode == "inspect" ? Arguments.SelectMany(path => new[] { "--sdk-archive", files.Resolve(path) }) : Arguments;
        foreach (var arg in prefix.Concat(arguments).Concat(mappings).Concat(inputs).Concat(args))
        {
            start.ArgumentList.Add(arg);
        }
        return start;
    }
}
