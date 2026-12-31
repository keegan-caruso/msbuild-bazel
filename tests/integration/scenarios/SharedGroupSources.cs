internal sealed partial class Scenario
{
    public void SharedGroupSources()
    {
        Diamond();
        Write("Common/Shared.cs", "internal static class Shared { internal static int Value() => 1; }");
        foreach (string project in new[] { "App", "Leaf" })
        {
            Replace(project + "/" + project + ".csproj", "</ItemGroup>",
                """<Compile Include="../Common/Shared.cs" /></ItemGroup>""");
        }
        Replace("App/Code.cs", "Right.Value()", "Right.Value() + Shared.Value()");
        Replace("Leaf/Code.cs", "=> 1", "=> Shared.Value()");
        Write(BuildFile, DiamondBuild(DiamondVariant.SharedSource));
        VerifyGroupBuild("shared Compile file", 3, "leaf_build", "left_build", "right_build", "app_build");
        Replace("Common/Shared.cs", "=> 1", "=> 2");
        VerifyGroupBuild("shared Compile body edit", 6, "leaf_build", "app_build");
    }
}
