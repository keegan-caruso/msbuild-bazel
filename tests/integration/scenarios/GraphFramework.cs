internal sealed partial class Scenario
{
    private void FrameworkReferences()
    {
        string packages = Env("GRAPH_FRAMEWORK_PACKAGES");
        Check(Path.IsPathFullyQualified(packages), "Set GRAPH_FRAMEWORK_PACKAGES to an absolute NuGet cache path");
        Write(LibraryProject, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net462</TargetFramework></PropertyGroup></Project>""");
        Write(LibraryCode, "public class Library { public static string Value => System.Environment.NewLine; }");
        string[] names = ["microsoft.netframework.referenceassemblies", "microsoft.netframework.referenceassemblies.net462"];
        WorkerWrite(Scratch + "/inputs.json", new
        {
            Inputs = Array.Empty<object>(), PackageLock = ":packages",
            Packages = names.Select(Id => new { Id, Version = "1.0.3", Runfile = Id + "/1.0.3" })
        });
        string[] args = SyncArguments(LibraryProject, "--package-build", "--inputs", Scratch + "/inputs.json", "--runfiles", packages);
        Run(HostDotnet, args);
        foreach (string name in names)
        {
            string archive = name + ".1.0.3.nupkg";
            Copy($"{packages}/{name}/1.0.3/{archive}", ".package-source/" + archive);
        }
        string Build()
        {
            Delete("Library/bin", "Library/obj");
            Run(HostDotnet, ManagedTool("GraphBuild"), "action", Consumer, Path.GetFullPath(Contract), Scratch + "/report.json");
            Check((int)Json(Scratch + "/report.json")["evaluatedProjects"]! == 1, "Framework library evaluation");
            return Hash("Library/bin/Release/net462/Library.dll");
        }
        Check(Build() == Build(), "Offline Framework build changed");
        WorkerNode(LibraryProject, """<ItemGroup><Reference Include="UnownedAssembly" /></ItemGroup>""");
        string rejection = RunFails(HostDotnet, args);
        Contains(rejection, "SDK/package-owned or label-bound assembly references");
        Contains(rejection, "UnownedAssembly");
    }
}
