"""Build the repository test tools without registering the SDK for analysis tests."""

load("@rules_python//python:defs.bzl", "py_test")
load("//msbuild/testing:defs.bzl", "NATIVE_TOOLS", "bootstrap_project", "build_launcher", "sdk_components")

def _sdk_version(dotnet, files):
    root = dotnet.dirname + "/"
    for file in files:
        if file.path.startswith(root + "sdk/"):
            parts = file.path[len(root):].split("/")
            if len(parts) > 1:
                return parts[1]
    return ""

def _adapter(ctx):
    output = ctx.actions.declare_directory(ctx.label.name + ".tool")
    packages = ctx.files.packages
    feed_files = packages
    feed_dir = None
    if packages:
        dirs = {f.dirname: True for f in packages}
        if len(dirs) == 1:
            feed_dir = packages[0].dirname
        else:
            # Bzlmod nuget.lock exposes each archive from its own repository.
            # Link them into one flat feed directory for offline Restore.
            links = []
            for f in packages:
                link = ctx.actions.declare_file(ctx.label.name + ".feed/" + f.basename)
                ctx.actions.symlink(output = link, target_file = f)
                links.append(link)
            feed_files = links
            feed_dir = links[0].dirname
    sdk = sdk_components(ctx.file.dotnet, ctx.files.sdk, _sdk_version(ctx.file.dotnet, ctx.files.sdk))
    bootstrap_project(
        ctx,
        ctx.file.dotnet,
        ctx.file.project,
        depset(feed_files, transitive = [ctx.attr.srcs[DefaultInfo].files]),
        [output],
        "MSBuildTestBootstrap",
        sdk_files = sdk.managed,
        packages = feed_dir,
        launcher = build_launcher(ctx),
    )
    return [DefaultInfo(files = depset([output]))]

_test_adapter = rule(
    implementation = _adapter,
    toolchains = [NATIVE_TOOLS],
    attrs = {
        "dotnet": attr.label(default = "@test_dotnet//:dotnet", allow_single_file = True, cfg = "exec"),
        "packages": attr.label(),
        "project": attr.label(allow_single_file = True),
        "sdk": attr.label(default = "@test_dotnet//:files", cfg = "exec"),
        "srcs": attr.label(),
    },
)

def test_adapter(name, project = None, srcs = None, packages = None, sdk = None, dotnet = None):
    """Declare one reusable output tree for the named tool.

    Args:
        name: Tool or test assembly.
        project: Optional explicit project label.
        srcs: Optional explicit input filegroup.
        packages: Verified archives in a single directory.
        sdk: Optional SDK files for a pinned control.
        dotnet: Corresponding SDK host.
    """
    _test_adapter(
        name = name,
        testonly = True,
        sdk = sdk,
        dotnet = dotnet,
        packages = packages,
        project = project or "//tools/%s:%s.csproj" % (name, name),
        srcs = srcs or "//tools/%s:sources" % name,
    )

def fixture_test(name, src = None, data = [], sdk = False, project = None):
    """Run a unittest module or managed qualification tool with declared inputs.

    Args:
        name: Bazel test name.
        src: Python entry point relative to the workspace.
        data: Additional workspace files or filegroup labels.
        sdk: Supply the declared SDK for .NET subprocesses.
        project: Repository-relative self-test project with a matching sources group.
    """
    files = [path if path.startswith("//") else "//:" + path for path in ([src] if src else []) + data]
    inputs = list(files)
    if project:
        tool = name + "_tool"
        test_adapter(name = tool, project = "//:" + project, srcs = "//:" + name + "_sources")
        inputs.append(":" + tool)
        args = ["--assembly", "$(rootpath :%s)/%s.dll" % (tool, project.split("/")[-1].removesuffix(".csproj"))]
    else:
        args = ["--source", src]
    if sdk or project:
        inputs.extend(["@test_dotnet//:files", "@test_dotnet//:dotnet"])
        args.extend(["--dotnet", "$(rootpath @test_dotnet//:dotnet)"])
    py_test(
        name = name,
        srcs = ["run_fixture.py"],
        main = "run_fixture.py",
        args = args + ["--"] + ["$(rootpaths %s)" % label for label in files],
        data = inputs,
        legacy_create_init = False,
        python_version = "3.15",
        size = "medium",
    )
