using RulesMSBuild.GraphBuild;

var result = GraphRunner.Run(args, GraphRunOptions.Read());
return result;
