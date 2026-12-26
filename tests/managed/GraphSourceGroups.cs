public sealed class GraphSourceGroups : GraphFixture
{
    [Fact]
    public void SourceGroupsPreserveRelativeOriginalItemSpec()
    {
        Write("Directory.Build.props", "<Project><PropertyGroup><DisableTransitiveProjectReferences>true</DisableTransitiveProjectReferences></PropertyGroup></Project>");
        Write("P0/Code.cs", "public class P0 { public static int Value() => 1; } public enum E { First=40 }");
        Write("P2/P2.csproj", Read("P2/P2.csproj").Replace("</Project>", """<ItemGroup><ProjectReference Include="../P0/P0.csproj" ReferenceOutputAssembly="false" Targets="SourceFilesProjectOutputGroup" OutputItemType="ContractSources" /></ItemGroup><Target Name="UseContractSources" BeforeTargets="CoreCompile" DependsOnTargets="ResolveProjectReferences"><ItemGroup><ContractSources IsRooted="$([System.IO.Path]::IsPathRooted('%(ContractSources.OriginalItemSpec)'))"/><Compile Include="@(ContractSources-&gt;WithMetadataValue('Extension','.cs')-&gt;WithMetadataValue('IsRooted','false'))" /></ItemGroup><WriteLinesToFile File="$(IntermediateOutputPath)source-group-observation.txt" Lines="@(ContractSources-&gt;'%(Identity)|%(OriginalItemSpec)|%(IsRooted)')" Overwrite="true"/><WriteLinesToFile File="$(IntermediateOutputPath)source-group-execution-directory.txt" Lines="$(MSBuildProjectDirectory)" Overwrite="true"/></Target></Project>"""));
        Write("P2/Code.cs", "System.Console.WriteLine((int)E.First+P1.Value());");
        Dictionary<string, string> Check(int value)
        {
            Clean();
            Build("action");
            Execute(value);
            var directory = Read("P2/obj/Release/net11.0/source-group-execution-directory.txt").Trim();
            Assert.True(Path.IsPathFullyQualified(directory));
            Assert.Equal("P2", Path.GetFileName(directory));
            string expected = Path.Combine(Path.GetDirectoryName(directory)!, "P0", "Code.cs") + "|Code.cs|False";
            Assert.Contains(expected, Read("P2/obj/Release/net11.0/source-group-observation.txt").Split('\n').Select(s => s.TrimEnd('\r')));
            return Snapshot().Where(p => p.Key.EndsWith(".dll", StringComparison.Ordinal) || p.Key.EndsWith(".pdb", StringComparison.Ordinal)).ToDictionary();
        }
        EqualOutputs(Check(41), Check(41));
        Write("P1/Code.cs", "public class P1 { public static int Value() => 2; }");
        EqualOutputs(Check(42), Check(42));
    }
}
