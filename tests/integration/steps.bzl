"""Consumer edits and Bazel invocations, in execution order."""

def command(*args, **checks):
    return struct(args = args, **checks)

def write(path, text):
    return struct(write = path, text = text + "\n")

def _app(graph = False, library = False):
    loads = ['load("@rules_msbuild//msbuild:defs.bzl", "msbuild_workspace")']
    if graph:
        loads.append('load(":graph.generated.bzl", "app_graph")')
    if library:
        targets = 'name = "workspace", libraries = {"lib": "Library/Library.csproj"}, tests = {"unit": "Tests/Tests.csproj", "smoke": "App/App.csproj"}'
    else:
        targets = 'name = "workspace", apps = {"app": "App/App.csproj"}, tests = {"unit": "Tests/Tests.csproj"}, mappings = "sources.json"'
    return write("BUILD.bazel", "\n".join(loads + ['exports_files(["global.json"])', "msbuild_workspace(%s%s)" % (targets, ", graph = app_graph" if graph else "")]))

_SYNC = command("run", "//:sync")
_CHECK = command("run", "//:sync", "--", "--check")
_TEST = command("test", "//:tests", "--test_output=errors")

def _quickstart_app(contains = [], sync = 1):
    return command("run", "//:app", "--disk_cache=", "--remote_cache=", contains = contains, spawns = {"MSBuildSyncPrepare": sync, "MSBuildGraph": 1})

QUICKSTART = [
    command("query", "set(@dotnet//:sdk_win_x64 @dotnet//:runtime_win_x64)"),
    _quickstart_app(["Hello from MSBuild and Bazel"]),
    _TEST,
    write("App/Program.cs", 'System.Console.WriteLine("updated app body");'),
    _quickstart_app(["updated app body"], sync = 0),
    write("Library/Auto.cs", 'public class Auto { public const string Value = "auto source"; }'),
    write("App/Program.cs", "System.Console.WriteLine(Auto.Value);"),
    _quickstart_app(["auto source"]),
    struct(absent = "graph.generated.json"),
    struct(absent = "graph.generated.bzl"),
    struct(delete = "Library/Auto.cs"),
    write("App/Program.cs", "return 0;"),
    _quickstart_app(),
    write("Library/Library.csproj", """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
  <Target Name="ReadSource" BeforeTargets="Build"><ReadLinesFromFile File="Message.cs" /></Target>
</Project>"""),
    command("build", "//:contract", failure = True, contains = ["Compile membership requires plain C# SDK projects"]),
    write("Library/Library.csproj", """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
</Project>"""),
    _app(),
    write("sources.json", '{"projects":{"Library/Library.csproj":{"compileGlobs":["Library/*.cs"]}}}'),
    _SYNC,
    _app(graph = True),
    _CHECK,
    write("Library/Added.cs", 'public class Added { public const string Value = "new source"; }'),
    write("App/Program.cs", "System.Console.WriteLine(Added.Value);"),
    command("run", "//:app", contains = ["new source"]),
    _TEST,
    command("build", "//:app_publish", file = "bazel-bin/app_publish.layout/App.dll"),
    struct(delete = "Library/Added.cs"),
    _CHECK,
    write("App/Explicit.cs", "public class Explicit {}"),
    command("run", "//:sync", "--", "--check", failure = True, contains = ["Added App/Explicit.cs", "bazel run //:sync"]),
    write("App/Program.cs", "return 0;"),
    _app(graph = True, library = True),
    _SYNC,
    command("build", "//:lib", file = "bazel-bin/lib.layout/Library.dll"),
    _TEST,
]
