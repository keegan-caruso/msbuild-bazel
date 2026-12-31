internal sealed partial class Scenario
{
    // One Bazel action produces the authored fixture and its synchronized contract.
    private static void PrepareFixture(string name, string root, string sync)
    {
        root = Path.GetFullPath(root);
        sync = Path.GetFullPath(sync);
        Copy("global.json", Path.Combine(root, "global.json"));
        Directory.SetCurrentDirectory(root);
        switch (name)
        {
            case "editor":
                Write("../.editorconfig", "[*.cs]\ndotnet_diagnostic.IDE0055.severity = error\n");
                Write(DirectoryProps, "<Project><PropertyGroup><DefineConstants>$(DefineConstants);EDITED_SYMBOL</DefineConstants></PropertyGroup></Project>");
                WriteProject("Base/Base.csproj");
                Write("Base/Code.cs", "public class Base {}");
                WriteProject(LibraryProject, items: """<ItemGroup><ProjectReference Include="../Base/Base.csproj" /></ItemGroup>""");
                Write(LibraryCode, "public class Library {}");
                WriteProject(AppProject, Exe, """<ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>""");
                Write("App/Program.cs", "this is incomplete editor source !!!");
                Write("App/Added.cs", "class Added {}");
                break;
            case "restore":
                Diamond();
                string[] libraries = [.. Enumerable.Range(0, 28).Select(i => $"Lib{i}/Lib{i}.csproj")];
                foreach (string project in libraries) Copy(LeafProject, project);
                Replace(LeafProject, "</ItemGroup>", string.Concat(libraries.Select(p => $"<ProjectReference Include=\"../{p}\" />")) + "</ItemGroup>");
                break;
            case "smoke":
                WriteProject(W0, Exe);
                SmokeProgram();
                break;
            default: throw new ArgumentException(name);
        }
        Run(HostDotnet, sync, root, Path.Combine(HostSdk, "sdk", SdkVersion), name == "smoke" ? W0 : AppProject);
    }
}
