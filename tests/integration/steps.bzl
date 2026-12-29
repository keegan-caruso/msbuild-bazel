"""Consumer edits and Bazel invocations, in execution order."""

def command(*args, **checks):
    return struct(args = args, **checks)

def write(path, text):
    return struct(write = path, text = text + "\n")

def _app(graph = False, library = False):
    loads = ['load("@rules_msbuild//msbuild:defs.bzl", "msbuild_app")']
    if graph:
        loads.append('load(":graph.generated.bzl", "app_graph")')
    targets = 'name = "lib", project = "Library/Library.csproj", library = True, tests = ["Tests/Tests.csproj", "App/App.csproj"]' if library else 'name = "app", project = "App/App.csproj", tests = ["Tests/Tests.csproj"], mappings = "sources.json"'
    return write("BUILD.bazel", "\n".join(loads + ['exports_files(["global.json"])', "msbuild_app(%s%s)" % (targets, ", graph = app_graph" if graph else "")]))

_SYNC = command("run", "//:sync")
_CHECK = command("run", "//:sync", "--", "--check")
_TEST = command("test", "//:tests", "--test_output=errors")

QUICKSTART = [
    command("run", "//:app", contains = ["Hello from MSBuild and Bazel"]),
    _TEST,
    write("Library/Auto.cs", 'public class Auto { public const string Value = "auto source"; }'),
    write("App/Program.cs", "System.Console.WriteLine(Auto.Value);"),
    command("run", "//:app", contains = ["auto source"]),
    struct(absent = "graph.generated.json"),
    struct(absent = "graph.generated.bzl"),
    struct(delete = "Library/Auto.cs"),
    write("App/Program.cs", "return 0;"),
    _app(),
    write("sources.json", '{"projects":{"Library/Library.csproj":{"compileGlobs":["Library/*.cs"]}}}'),
    _SYNC,
    _app(graph = True),
    _CHECK,
    write("Library/Added.cs", 'public class Added { public const string Value = "new source"; }'),
    write("App/Program.cs", "System.Console.WriteLine(Added.Value);"),
    command("run", "//:app", contains = ["new source"]),
    _TEST,
    command("build", "//:publish", file = "bazel-bin/publish.layout/App.dll"),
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
