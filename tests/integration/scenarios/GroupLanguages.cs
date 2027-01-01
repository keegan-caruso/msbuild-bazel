internal sealed partial class Scenario
{
    public void GroupLanguages()
    {
        ClearFixture(keepModule: true);
        Write("Basic/Basic.vbproj", SdkProject("<RootNamespace>Fixture</RootNamespace>"));
        Write("Basic/Answer.vb", """
            Public Class Answer
                Public Shared Function Value() As Integer
                    Return 42
                End Function
            End Class
            """);
        Write("Consumer/Consumer.csproj", SdkProject(Exe, """<ItemGroup><ProjectReference Include="../Basic/Basic.vbproj" /></ItemGroup>"""));
        Write("Consumer/Program.cs", """System.Console.WriteLine("VB:" + Fixture.Answer.Value());""");
        const string macros = """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_binary", "msbuild_contract", "msbuild_library")

            """;
        Write(BuildFile, macros + """
            msbuild_library(name = "basic", project = "Basic/Basic.vbproj", framework = "net11.0", srcs = ["Basic/Answer.vb"])
            msbuild_binary(name = "consumer", project = "Consumer/Consumer.csproj", framework = "net11.0",
                srcs = ["Consumer/Program.cs"], deps = [":basic"])
            msbuild_contract(name = "contract", group = ":consumer_group")
            """);
        Contains(Bazel("run", "//:consumer", "--jobs=2"), "VB:42");
        Check((int?)Json("bazel-bin/consumer_graph.graph/report.json")["compilerTasks"] == 1,
            "The C# consumer recompiled its Visual Basic dependency");
        Replace("Basic/Answer.vb", "Return 42", "Return 43");
        Contains(Bazel("run", "//:consumer", "--jobs=2"), "VB:43");

        Copy(Path.Combine(runfiles, "tests/source_sdk/fsharp"), Consumer);
        Write(BuildFile, macros + Read("BUILD.bazel.in").Replace("@dotnet//:layout", "@dotnet//:files") + """

            msbuild_library(name = "library", project = "Library/Library.fsproj", framework = "net11.0",
                srcs = ["Library/Arithmetic.fsi", "Library/Arithmetic.fs"])
            msbuild_binary(name = "app", project = "App/App.fsproj", framework = "net11.0",
                srcs = ["App/Program.fs"], deps = [":library"])
            msbuild_contract(name = "contract", group = ":app_group", package_lock = ":packages")
            """);
        Bazel("build", "//:library", "--jobs=2");
        Contains(Bazel("run", "//:app", "--jobs=2"), "FSHARP_RESULT=42");
        Replace("Library/Arithmetic.fs", "n + 1", "n + 2");
        Contains(Bazel("run", "//:app", "--jobs=2"), "FSHARP_RESULT=43");
    }
}
