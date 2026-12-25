using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RulesMSBuild.BuildLauncher;

internal sealed record SyncLaunch(string Mode, string Dotnet, string Runner, string Version, string[] Arguments,
    bool SingleNode, string? Mappings, string? Prepared, string? Inputs)
{
    internal static ProcessStartInfo Configure(string requestPath, Runfiles files, string context, string[] args)
    {
        var launch = JsonSerializer.Deserialize(File.ReadAllText(requestPath), SyncJson.Default.SyncLaunch)
            ?? throw new InvalidDataException("Missing synchronization request");
        var workspace = Environment.GetEnvironmentVariable("BUILD_WORKSPACE_DIRECTORY")
            ?? throw new InvalidOperationException("Run with bazel run");
        var start = new ProcessStartInfo(files.Resolve(launch.Dotnet));
        var root = Path.GetDirectoryName(start.FileName)!;
        start.Environment["DOTNET_ROOT"] = root;
        IsolatedDotnet.Apply(start.Environment);
        if (launch.SingleNode)
        {
            start.Environment["RULES_MSBUILD_GRAPH_SINGLE_NODE"] = "1";
        }
        start.ArgumentList.Add(files.Resolve(launch.Runner));
        string[] prefix = launch.Mode switch
        {
            "publish" => ["publish", files.Resolve(launch.Prepared!), workspace],
            "nuget-update" => ["nuget-update", workspace, root],
            "init" => ["init", workspace, Path.Combine(root, "sdk", launch.Version)],
            "update" => ["update", workspace, Path.Combine(root, "sdk", launch.Version)],
            "sync" => [workspace, Path.Combine(root, "sdk", launch.Version)],
            "explain" => ["explain", workspace],
            "profile" => ["profile", workspace],
            _ => throw new InvalidDataException("Unexpected synchronization mode")
        };
        string[] mappings = launch.Mappings == null ? [] : ["--mappings", files.Resolve(launch.Mappings)];
        string[] inputs = launch.Inputs == null ? [] : ["--inputs", files.Resolve(launch.Inputs), "--runfiles", context];
        foreach (var arg in prefix.Concat(launch.Arguments).Concat(mappings).Concat(inputs).Concat(args))
        {
            start.ArgumentList.Add(arg);
        }
        return start;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SyncLaunch))]
internal sealed partial class SyncJson : JsonSerializerContext;
