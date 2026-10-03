using RulesMSBuild.GraphBuild;

if (args is ["publish", var contract, var staging, var output])
{
    GraphPublication.Publish(contract, staging, output);
    return 0;
}
var result = GraphRunner.Run(args, GraphRunOptions.Read());
return result;
