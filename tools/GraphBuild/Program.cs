using RulesMSBuild.GraphBuild;

if (args.Length > 0 && args[0] is ("windows-sandbox" or "windows-sync"))
{
    try
    {
        if (args[0] == "windows-sync")
        {
            return await WindowsSync.Run(args[1..]);
        }
        return await WindowsSandbox.Run(args[1..], GraphRunOptions.Read());
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}
if (args.Length > 0 && args[0] == "seed")
{
    try
    {
        return await GraphSeed.Run(args[1..], GraphRunOptions.Read());
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}
if (args is ["select", var originalContract, var selection, var selectedContract])
{
    ProjectSelection.Write(originalContract, selection, selectedContract);
    return 0;
}
if (args is ["publish", var contract, var staging, var output, var target, var retain, ..] && args.Length <= 7)
{
    GraphPublication.Publish(contract, staging, output, target, retain == "1", args.ElementAtOrDefault(6));
    return 0;
}
if (args.Length > 0 && args[0] == "worker")
{
    return await GraphWorker.Run(args[1..]);
}
if (args.Length > 0 && args[0] == "engine")
{
    return await GraphEngine.Run(args[1..], GraphRunOptions.Read());
}
var result = await GraphRunner.Run(args, GraphRunOptions.Read());
if (result == 0 && args is ["action", _, var manifest, var report, _, var requested, "--publish", var destination, var keep, ..] && args.Length <= 10)
{
    GraphPublication.Publish(manifest, Path.GetDirectoryName(report)!, destination, requested, keep == "1", args.ElementAtOrDefault(9));
}
return result;
