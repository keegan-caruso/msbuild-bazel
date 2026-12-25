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
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }

        var root = CliHost.CreateRoot("Stage MSBuild graph inputs, bootstrap SDK tools, and dispatch builds.");
        GraphDispatch.AddCommands(root);
        return CliHost.Run(root, args);
    }
}
