internal sealed partial class Scenario
{
    public void GroupFrameworks()
    {
        WindowsSdk();
        const string single = "<TargetFramework>net11.0</TargetFramework>";
        const string multi = "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>";
        Replace(LibraryProject, single, multi);
        Replace(AppProject, single, multi);
        Write("Library/Message.cs", """
            namespace Hello;
            public static class Message
            {
            #if WINDOWS
                public static string Text() => "windows library";
            #else
                public static string Text() => "portable library";
            #endif
            }
            """);
        Write("App/Program.cs", """
            using Hello;
            System.Console.WriteLine(Message.Text());
            #if WINDOWS
            return Message.Text() == "windows library" ? 0 : 1;
            #else
            return Message.Text() == "portable library" ? 0 : 1;
            #endif
            """);
        Write("Tests/Program.cs", """return Hello.Message.Text() == "portable library" ? 0 : 1;""");
        Write(BuildFile, """
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_contract", "msbuild_binary", "msbuild_library",
                 "msbuild_test", "msbuild_graph_layout")
            TFMS = ["net11.0-windows", "net11.0"]
            msbuild_contract(name = "contract", groups = [":app_group", ":tests_group"])
            msbuild_library(name = "lib", project = "Library/Library.csproj", frameworks = TFMS,
                srcs = ["Library/Message.cs"])
            msbuild_binary(name = "app", project = "App/App.csproj", frameworks = TFMS, framework = "net11.0",
                srcs = ["App/Program.cs"], deps = [":lib"])
            msbuild_test(name = "tests", project = "Tests/Tests.csproj", framework = "net11.0",
                srcs = ["Tests/Program.cs"], deps = [":lib"])
            msbuild_graph_layout(name = "windows", graph = ":app_graph", project = "App/App.csproj",
                framework = "net11.0-windows")
            """);
        Bazel("build", "//:lib", "//:windows", "--jobs=1");
        Check(Hash("bazel-bin/lib.layout/Library.dll") == Hash("bazel-bin/windows.layout/Library.dll"),
            "Default library layout did not select the first declared framework");
        Check((int?)Json("bazel-bin/app_graph.graph/report.json")["compilerTasks"] == 2,
            "App should compile only the two owned inner builds");
        Run(HostDotnet, "bazel-bin/windows.layout/App.dll");
        Contains(BazelStdout("run", "//:app", "--jobs=1"), "portable library");
        Bazel("test", "//:tests", "--jobs=1", "--test_output=errors");

        // Locked partition references are keyed by project. A multi-targeted
        // dependency must keep the whole graph available to MSBuild.
        const string package = "Inner.Build.Fixture";
        string feed = Directory.CreateDirectory(Path.Combine(Scratch, "feed")).FullName;
        PackGroupPackage(package, "1.0.0", feed, 42);
        string project = Read(LibraryProject), source = Read("Library/Message.cs"), build = Read(BuildFile);
        Replace(LibraryProject, "</Project>", $"""<ItemGroup><PackageReference Include="{package}" Version="1.0.0" /></ItemGroup></Project>""");
        Replace("Library/Message.cs", """=> "portable library";""", """=> Number.Value() == 42 ? "portable library" : "wrong package";""");
        RestoreLockFiles("multi", feed, [AppProject, LibraryProject]);
        Write(BuildFile, $$"""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_nuget_package", "msbuild_package_lock")
            {{build}}
            {{NugetArchive("number", package, "1.0.0", $"packages/{package}.1.0.0.nupkg")}}
            msbuild_package_lock(name = "lock", packages = [":number"])
            """);
        Replace(BuildFile, """groups = [":app_group", ":tests_group"]""", """group = ":app_group", package_lock = ":lock" """);
        Replace(BuildFile, """["Library/Message.cs"]""", """["Library/Message.cs", "Library/packages.lock.json"]""");
        Replace(BuildFile, """["App/Program.cs"]""", """["App/Program.cs", "App/packages.lock.json"]""");
        Contains(BazelStdout("run", "//:app", "--jobs=1"), "portable library");
        Write(LibraryProject, project);
        Write("Library/Message.cs", source);
        Write(BuildFile, build);

        Replace("Tests/Tests.csproj", single, "<TargetFramework>net11.0-windows7.0</TargetFramework>");
        Replace(BuildFile, """project = "Tests/Tests.csproj", framework = "net11.0",""",
            """project = "Tests/Tests.csproj", framework = "net11.0-windows7.0",""");
        Contains(Fails("build", "//:contract"), "Grouped runtime copy requires a matching target framework");
        Replace("Tests/Tests.csproj", "net11.0-windows7.0", "net11.0");
        Replace(BuildFile, "net11.0-windows7.0", "net11.0");
        Replace(BuildFile, """TFMS = ["net11.0-windows", "net11.0"]""", """TFMS = ["net11.0-windows", "net11.0", "net10.0"]""");
        Contains(Fails("build", "//:contract"), "Missing declared project group configuration");

        // TargetFrameworks with one value still has an SDK outer node. Its
        // sole inner build can serve a compatible consumer with a different TFM.
        Replace(LibraryProject, multi, "<TargetFrameworks>net11.0</TargetFrameworks>");
        Replace(AppProject, multi, "<TargetFrameworks>net11.0-windows</TargetFrameworks>");
        // A single declared framework does not expose the SDK outer node to analysis.
        Replace(BuildFile, """frameworks = TFMS, framework = "net11.0",""", """frameworks = ["net11.0-windows"], cache_restore = False,""");
        Replace(BuildFile, "frameworks = TFMS,", """frameworks = ["net11.0"], cache_restore = False,""");
        Replace("App/Program.cs", "windows library", "portable library");
        Contains(BazelStdout("run", "//:app", "--jobs=1"), "portable library");
    }
}
