namespace RulesMSBuild.BuildLauncher;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (Runfiles.TryResolveLaunchRequest(out var requestPath, out var files, out var context))
            {
                return GraphDispatch.Run(SyncLaunch.Configure(requestPath, files, context, args));
            }
            return args switch
            {
                ["install", var binary, var destination] => GraphDispatch.Install(binary, destination),
                ["graph", var manifest] when manifest.StartsWith('@') => GraphDispatch.Graph(File.ReadAllLines(manifest[1..])),
                ["graph", .. var graph] => GraphDispatch.Graph(graph),
                ["bootstrap", var dotnet, var project, var output, var home, var map, var reuse, var feed] =>
                    GraphDispatch.Bootstrap(dotnet, Path.GetFullPath(project), Path.GetFullPath(output), home == "1", map == "1", reuse == "1", feed),
                ["metadata", var tree, var index, var expected, var entry, var output, .. var names] => Staging.Metadata(tree, index, expected, entry, output, names),
                ["runtime", var manifest] => Staging.Runtime(manifest.StartsWith('@') ? manifest[1..] : manifest),
                ["copy", var source, var output, var assembly] => Staging.CopyProject(source, output, assembly),
                _ => throw new ArgumentException("Expected install, graph, bootstrap, metadata, runtime or copy")
            };
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
