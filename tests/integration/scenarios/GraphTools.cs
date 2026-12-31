internal sealed partial class Scenario
{
    private const string Exe = "<OutputType>Exe</OutputType>";
    private const string ToolSync = """
        msbuild_sync(name="sync",projects=["App/App.csproj"],bindings=[":binding"],mappings="mapping.json")
        """;
    private string Replay => Scratch + "/replay";
    private string ToolLayout => Replay + "/.graph-tools/0";

    private static object Document(string path, string[] targets, string[] tasks, params string[] inputs) =>
        new Dictionary<string, object> { [path] = new { sha256 = Hash(path), targets, tasks, inputs } };

    private void GenerateApp(string declarations, string target, string? task, string? layout)
    {
        if (layout != null)
        {
            Write("App/Program.cs", "System.Console.WriteLine(Generated.Value);");
            WorkerWrite("mapping.json", new
            {
                projectDefaults = new { documents = Document(AppProject, [target], task == null ? [] : [task]) }
            });
        }
        Write(BuildFile, "load(\"@rules_msbuild//msbuild:sync.bzl\",\"msbuild_sync\")\n" + declarations + "\n");
        PackageSync();
        Append(BuildFile, """
            load(":graph.generated.bzl","app_graph")
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_binary")
            app_graph(name="graph")
            msbuild_graph_binary(name="app",graph=":graph",project="App/App.csproj")
            """);
        WorkerRun(41, flags: []);
        if (layout == null) return;
        Bazel("build", "//:" + layout);
        Copy("App", Replay + "/App");
        Copy("global.json", Replay + "/global.json");
        Copy("bazel-bin/" + layout + ".layout", ToolLayout);
        Save(Replay + "/.graph-tools/bindings.json", Json(Contract)["ToolProperties"]!);
        ReplayTool(41);
        ReplayTool(41);
    }

    private void ReplayTool(int expected, string? error = null)
    {
        Delete(Replay + "/App/bin", Replay + "/App/obj");
        string[] args = [ManagedTool("GraphBuild"), "action", Replay, Path.GetFullPath(Contract), Scratch + "/report.json"];
        if (error != null) Contains(RunFails(HostDotnet, args), error);
        else
        {
            Run(HostDotnet, args);
            Check(Run(HostDotnet, Replay + "/App/bin/Release/net11.0/App.dll").Trim() == expected.ToString(), "Tool replay");
        }
    }

    private static string NugetArchive(string label, string package, string version, string path, string suffix = "")
    {
        string content = Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(path)));
        return $"""msbuild_nuget_package(name="{label}",package_id="{package}",version="{version}",archive="{Path.GetFileName(path)}",archive_sha256="{Hash(path)}",content_hash="{content}"{suffix})""";
    }

    private void PackNumber()
    {
        Write(Scratch + "/package/Number.csproj", SdkProject("<Version>1.0.0</Version>"));
        Write(Scratch + "/package/Code.cs", "public static class Number { public static int Value => 40; }");
        Run(HostDotnet, "pack", Scratch + "/package/Number.csproj", "-o", Consumer, "-p:UseSharedCompilation=false", "-p:NuGetAudit=false");
    }

    private void BoundTool(bool isolated)
    {
        PackNumber();
        Write("Helper/Helper.csproj", SdkProject(items: """<ItemGroup><PackageReference Include="Number" Version="1.0.0" /></ItemGroup>"""));
        Write("Helper/Code.cs", "public static class Helper { public static int Value() => Number.Value; }");
        Write("Tasks/Tasks.csproj", SdkProject("<CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>", """
            <ItemGroup>
              <ProjectReference Include="../Helper/Helper.csproj" />
              <Reference Include="$(MSBuildBinPath)/Microsoft.Build.Framework.dll" Private="false" />
              <Content Include="../delta.txt" Link="delta.txt" CopyToOutputDirectory="PreserveNewest" />
            </ItemGroup>
            """));
        Write("Tasks/Code.cs", """
            using Microsoft.Build.Framework;
            public class Generate : ITask {
                public IBuildEngine BuildEngine { get; set; } = null!;
                public ITaskHost HostObject { get; set; } = null!;
                [Required] public string OutputFile { get; set; } = null!;
                public bool Execute() {
                    var directory = System.IO.Path.GetDirectoryName(typeof(Generate).Assembly.Location)!;
                    var value = Helper.Value() + int.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(directory,"delta.txt")));
                    System.IO.File.WriteAllText(OutputFile,"public class Generated { public static int Value => "+value+"; }");
                    return true;
                }
            }
            """);
        Write("delta.txt", "1");
        string factory = isolated ? "TaskHostFactory" : "AssemblyTaskFactory";
        Write(AppProject, SdkProject(Exe, $"""
            <UsingTask TaskName="Generate" AssemblyFile="$(TaskLocation)" TaskFactory="{factory}" />
            <Target Name="GenerateCode" BeforeTargets="CoreCompile">
              <Generate OutputFile="$(IntermediateOutputPath)Generated.cs" />
              <ItemGroup><Compile Include="$(IntermediateOutputPath)Generated.cs" /></ItemGroup>
            </Target>
            """));
        string[] projects = ["Helper", "Tasks"];
        WorkerWrite("tool-contract.json", new
        {
            Version = 1, Entry = "Tasks/Tasks.csproj", SdkVersion, Properties = new { Configuration = "Release" },
            SharedInputs = new[] { "global.json" },
            Projects = projects.ToDictionary(p => $"{p}/{p}.csproj", p => new
            {
                Inputs = new[] { $"{p}/{p}.csproj", $"{p}/Code.cs" }.Concat(p == "Tasks" ? ["delta.txt"] : []),
                OutputDirectories = new[] { $"{p}/bin/Release/net11.0", $"{p}/obj/Release/net11.0" }
            })
        });
        GenerateApp($$"""
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph","msbuild_graph_layout","msbuild_graph_runner","msbuild_tool","msbuild_file_binding","msbuild_nuget_package")
            {{NugetArchive("number", "Number", "1.0.0", "Number.1.0.0.nupkg")}}
            msbuild_graph_runner(name="tool_runner")
            msbuild_graph(name="tasks",runner=":tool_runner",contract="tool-contract.json",srcs=["global.json","Helper/Helper.csproj","Helper/Code.cs","Tasks/Tasks.csproj","Tasks/Code.cs","delta.txt"],packages=["Number.1.0.0.nupkg"],project_outputs={"Tasks/Tasks.csproj|net11.0":["Tasks/bin/Release/net11.0","Tasks.dll","Library"]})
            msbuild_graph_layout(name="task_layout",graph=":tasks",project="Tasks/Tasks.csproj")
            msbuild_tool(name="tool",layout=":task_layout",entry_point="Tasks.dll")
            msbuild_file_binding(name="binding",tool=":tool",property_name="TaskLocation")
            {{ToolSync}}
            """, "GenerateCode", "Generate", "task_layout");
        Check(JsonNode.DeepEquals(Json(Contract)["ToolProperties"], JsonNode.Parse("""{"TaskLocation":".graph-tools/0/Tasks.dll"}""")), "Tool binding");
        const string layout = "bazel-bin/task_layout.layout/";
        Replace("Helper/Code.cs", "Number.Value", "Number.Value + 1");
        WorkerRun(42, flags: []);
        Bazel("build", "//:task_layout");
        Copy(layout + "Helper.dll", ToolLayout + "/Helper.dll");
        ReplayTool(42);
        ReplayTool(42);
        Write("delta.txt", "2");
        WorkerRun(43, flags: []);
        Bazel("build", "//:task_layout");
        Write(ToolLayout + "/delta.txt", "2");
        ReplayTool(43);
        Bazel("run", "//:sync", "--", "--check");
        foreach (string file in new[] { "Tasks.dll", "Helper.dll", "Number.dll", "delta.txt" }) Check(File.Exists(layout + file), file);
        Replace(BuildFile, "TaskLocation", "ChangedLocation");
        Contains(Fails("run", "//:app"), "Graph tool bindings changed");
    }

    private void NativeGenerator()
    {
        string exe = OperatingSystem.IsWindows() ? "generator.exe" : "generator", data = exe + ".data";
        void Compile(int add)
        {
            Write(Scratch + "/generator.c", $$"""
                #include <stdio.h>
                int main(int argc,char **argv) {
                    if(argc!=2)return 1;
                    char path[4096];
                    snprintf(path,sizeof(path),"%s.data",argv[0]);
                    FILE *in=fopen(path,"r"); if(!in)return 2;
                    int value; if(fscanf(in,"%d",&value)!=1)return 3;
                    fclose(in);
                    FILE *out=fopen(argv[1],"w"); if(!out)return 4;
                    fprintf(out,"public class Generated { public static int Value => %d; }",value+{{add}});
                    return fclose(out);
                }
                """);
            Run(Env("CC") is { Length: > 0 } cc ? cc : "cc", Scratch + "/generator.c", "-o", exe);
        }
        Compile(0);
        Write(data, "41");
        string shell = OperatingSystem.IsWindows() ? "" : " ToolPath=\"/bin\"";
        Write(AppProject, SdkProject(Exe, $"""
            <Target Name="Generate" BeforeTargets="CoreCompile">
              <Exec{shell} Command="&quot;$(GeneratorPath)&quot; &quot;$(IntermediateOutputPath)Generated.cs&quot;" />
              <ItemGroup><Compile Include="$(IntermediateOutputPath)Generated.cs" /></ItemGroup>
            </Target>
            """));
        GenerateApp($$"""
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_layout","msbuild_native_tool","msbuild_file_binding")
            msbuild_layout(name="layout",paths={"{{exe}}":"bin/{{exe}}","{{data}}":"bin/{{data}}"})
            msbuild_native_tool(name="tool",layout=":layout",entry_point="bin/{{exe}}")
            msbuild_file_binding(name="binding",tool=":tool",property_name="GeneratorPath")
            {{ToolSync}}
            """, "Generate", null, "layout");
        Write(data, "42");
        WorkerRun(42, flags: []);
        Write(ToolLayout + "/bin/" + data, "42");
        ReplayTool(42);
        Compile(1);
        WorkerRun(43, flags: []);
        string executable = ToolLayout + "/bin/" + exe;
        Copy(exe, executable);
        ReplayTool(43);
        ReplayTool(43);
        if (OperatingSystem.IsWindows()) Write(executable, "invalid Windows executable");
        else File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        ReplayTool(0, OperatingSystem.IsWindows() ? "MSB3073" : "Permission denied");
        Copy(exe, executable);
        ReplayTool(43);
        Bazel("run", "//:sync", "--", "--check");
    }

    private void MappedTask()
    {
        string task = Scratch + "/task";
        Write(task + "/Task.csproj", SdkProject(items: """
            <ItemGroup>
              <Reference Include="Microsoft.Build.Framework" HintPath="$(MSBuildBinPath)/Microsoft.Build.Framework.dll" Private="false" />
              <Reference Include="Microsoft.Build.Utilities.Core" HintPath="$(MSBuildBinPath)/Microsoft.Build.Utilities.Core.dll" Private="false" />
            </ItemGroup>
            """));
        Write(task + "/Code.cs", """
            public sealed class Generate : Microsoft.Build.Utilities.Task {
                [Microsoft.Build.Framework.Required] public string Input {get;set;}
                [Microsoft.Build.Framework.Required] public string Output {get;set;}
                public override bool Execute() {
                    System.IO.File.WriteAllText(Output, "public class Generated { public static int Value => " + System.IO.File.ReadAllText(Input).Trim() + "; }");
                    return true;
                }
            }
            """);
        Run(HostDotnet, "build", task + "/Task.csproj", "-c", "Release", "-p:UseSharedCompilation=false");
        Copy(task + "/bin/Release/net11.0/Task.dll", "Task.dll");
        Write(AppProject, SdkProject(Exe, """
            <ItemGroup><Schema Include="../value.txt"><Mode>read</Mode></Schema></ItemGroup>
            <PropertyGroup><DefineConstants Condition="'$(GraphProbe)' == 'true'">$(DefineConstants);GRAPH_PROBE</DefineConstants></PropertyGroup>
            <Target Name="RequireProbe" BeforeTargets="Restore"><Error Condition="'$(GraphProbe)' != 'true'" Text="missing graph property" /></Target>
            <UsingTask TaskName="Generate" AssemblyFile="../tools/Task.dll" />
            <Target Name="GenerateCode" BeforeTargets="CoreCompile">
              <Generate Input="../value.txt" Output="$(IntermediateOutputPath)Generated.cs" />
              <ItemGroup><Compile Include="$(IntermediateOutputPath)Generated.cs" /></ItemGroup>
            </Target>
            """));
        Write("App/Program.cs", "#if GRAPH_PROBE\nSystem.Console.WriteLine(Generated.Value);\n#else\n#error Missing graph property\n#endif");
        Write("value.txt", "41");
        WorkerWrite("mapping.json", new { projectDefaults = new
        {
            properties = new { GraphProbe = "true" }, inputItems = new { Schema = new[] { "Mode" } },
            documents = Document(AppProject, ["GenerateCode", "RequireProbe"], ["Generate"], "tools/Task.dll")
        }});
        GenerateApp("""
            genrule(name="task",srcs=["Task.dll"],outs=["generated/Task.dll"],cmd="cp $(location Task.dll) $@")
            msbuild_sync(name="sync",package_build=True,projects=["App/App.csproj"],mappings="mapping.json",inputs={":task":"tools/Task.dll"})
            """, "GenerateCode", null, null);
        Write("value.txt", "42");
        WorkerRun(42, flags: []);
        Replace(AppProject, "GenerateCode", "ChangedCode");
        Contains(Fails("build", "//:graph"), "Graph definition changed");
        Contains(Fails("run", "//:sync"), "Custom document contract changed");
        var mapping = Json("mapping.json");
        var defaults = mapping["projectDefaults"]!.AsObject();
        defaults["tools"] = new JsonArray(":task");
        Save("mapping.json", mapping);
        Contains(Fails("run", "//:sync"), "contract transfer for: tools");
        defaults.Remove("tools");
        defaults["properties"]!["RestoreSources"] = "https://invalid.example";
        Save("mapping.json", mapping);
        Contains(Fails("run", "//:sync"), "Restore sources are controlled");
    }
}
