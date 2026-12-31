"""Build the repository test tools without registering the SDK for analysis tests."""

load("@rules_python//python:defs.bzl", "py_test")
load("@rules_shell//shell:sh_test.bzl", "sh_test")
load("//msbuild/testing:internal.bzl", "bootstrap_project", "sdk_components")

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
    version = _sdk_version(ctx.file.dotnet, ctx.files.sdk)
    sdk = sdk_components(ctx.file.dotnet, ctx.files.sdk, version)
    bootstrap_project(
        ctx,
        ctx.file.dotnet,
        ctx.file.project,
        depset(feed_files, transitive = [ctx.attr.srcs[DefaultInfo].files]),
        [output],
        "MSBuildTestBootstrap",
        sdk_version = version,
        sdk_files = sdk.managed,
        packages = feed_dir,
    )
    return [DefaultInfo(files = depset([output]))]

managed_tool = rule(
    implementation = _adapter,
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
    managed_tool(
        name = name,
        testonly = True,
        sdk = sdk,
        dotnet = dotnet,
        packages = packages,
        project = project or "//tools/%s:%s.csproj" % (name, name),
        srcs = srcs or "//tools/%s:sources" % name,
    )

def qualification_sources(name, directory, shared = []):
    """Expose a qualification project and its exact inputs to the test adapter.

    Args:
        name: Matching fixture test.
        directory: Project directory within the test package.
        shared: Linked sources outside the project directory.
    """
    projects = native.glob([directory + "/*.csproj"])
    visibility = ["//tests/suites:__pkg__"]
    native.exports_files(projects, visibility = visibility)
    native.filegroup(
        name = name + "_sources",
        testonly = True,
        srcs = projects + native.glob([directory + "/*.cs"]) + shared,
        visibility = visibility,
    )

def _fixture_label(path):
    if path.startswith("//"):
        return path
    if path.startswith("tests/"):
        _, package, file = path.split("/", 2)
        return "//tests/" + package + ":" + file
    return "//:" + path

def fixture_test(name, project, data, artifacts = False):
    """Run a managed self-test in a writable copy of its declared inputs.

    Args:
        name: Bazel test name.
        project: Repository-relative project with a matching sources group.
        data: Workspace files or filegroup labels.
        artifacts: Supply the managed ArtifactTools commands.
    """
    tool = name + "_tool"
    label = _fixture_label(project)
    test_adapter(name = tool, project = label, srcs = label.split(":")[0] + ":" + name + "_sources")
    files = [_fixture_label(path) for path in data]
    inputs = [":" + tool, "@test_dotnet//:files", "@test_dotnet//:dotnet"]
    args = [
        "$(rootpath @test_dotnet//:dotnet)",
        "$(rootpath :%s)/%s.dll" % (tool, project.split("/")[-1].removesuffix(".csproj")),
        "self-test",
    ]
    if artifacts:
        inputs.append(":ArtifactTools")
        args.append("RULES_MSBUILD_ARTIFACTTOOLS=$(rootpath :ArtifactTools)/ArtifactTools.dll")
    sh_test(
        name = name,
        srcs = ["run_managed.sh"],
        args = args + ["--"] + ["$(rootpaths %s)" % label for label in files],
        data = inputs + files,
        size = "medium",
    )

def python_fixture_test(name, src, data):
    """Run one Python unittest module with only its declared inputs.

    Args:
        name: Bazel test name.
        src: Python entry point relative to the workspace.
        data: Workspace files or filegroup labels.
    """
    files = [_fixture_label(path) for path in [src] + data]
    py_test(
        name = name,
        srcs = ["run_fixture.py"],
        main = "run_fixture.py",
        args = [src] + ["$(rootpaths %s)" % label for label in files],
        data = files,
        legacy_create_init = False,
        python_version = "3.15",
        size = "medium",
    )
