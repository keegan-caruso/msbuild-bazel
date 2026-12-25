using RulesMSBuild.BuildLauncher;

namespace RulesMSBuild.GraphBuild;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            Environment.SetEnvironmentVariable(CppHelperBinding.RestorePhase, null);
            if (args is ["stage-packages", var prepared, var packages])
            {
                PreparedRestore.StagePackages(prepared, packages);
                return 0;
            }
            if (args is ["select", var originalContract, var selection])
            {
                ProjectSelection.Write(originalContract, selection);
                return 0;
            }
            if (args is ["publish", var contract, var staging, var output, var target, var retain, ..] && args.Length <= 7)
            {
                GraphPublication.Publish(contract, staging, output, target, retain == "1", args.ElementAtOrDefault(6));
                return 0;
            }
            if (args is ["sandbox-action", ..])
            {
                IsolatedDotnet.ApplyProcess();
                return SandboxBuild.Run(args[1..]);
            }
            var result = GraphRunner.Run(args, GraphRunOptions.Read());
            if (result == 0 && args is ["action", _, var manifest, var report, var requested, "--publish", var destination, var keep, ..] && args.Length <= 9)
            {
                GraphPublication.Publish(manifest, Path.GetDirectoryName(report)!, destination, requested, keep == "1", args.ElementAtOrDefault(8));
            }
            return result;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
