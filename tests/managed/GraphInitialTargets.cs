public sealed class GraphInitialTargets : GraphFixture
{
    [Fact]
    public void FreshBuildsExecuteInitialTargetsOnce()
    {
        Write("Directory.Build.targets", """<Project InitialTargets="ValidateOnce;SkippedValidation"><Target Name="ValidateOnce"><Error Condition="Exists('$(IntermediateOutputPath)validated.txt')" Text="Initial target repeated after rebuild" /><MakeDir Directories="$(IntermediateOutputPath)" /><WriteLinesToFile File="$(IntermediateOutputPath)validated.txt" Lines="validated" /></Target><Target Name="SkippedValidation" Condition="false"><Error Text="Changed initial condition executed" /></Target></Project>""");
        Contract["SharedInputs"]!.AsArray().Add("Directory.Build.targets");
        void Check(int value, string validation = "validated")
        {
            Clean();
            Build();
            for (int i = 0; i < 3; i++) Assert.Equal(validation, Read($"P{i}/obj/Release/net11.0/validated.txt").Trim());
            Execute(value);
        }
        Check(1);
        Check(1);
        Write("P2/Code.cs", "System.Console.WriteLine(P1.Value() + 1);");
        Check(2);
        Check(2);
        Write("Directory.Build.targets", Read("Directory.Build.targets").Replace("Lines=\"validated\"", "Lines=\"changed\""));
        Check(2, "changed");
        Write("Directory.Build.targets", Read("Directory.Build.targets").Replace("Condition=\"false\"", "Condition=\"true\""));
        Clean();
        Assert.Contains("Changed initial condition executed", Build(success: false).GetValue<string>());
    }
}
