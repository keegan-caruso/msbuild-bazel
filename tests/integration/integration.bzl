"""One versioned integration case and its public manual suite."""

load("@bazel_binaries//:defs.bzl", "bazel_binaries")
load("@rules_bazel_integration_test//bazel_integration_test:defs.bzl", "bazel_integration_tests", "integration_test_utils")
load("@rules_shell//shell:sh_binary.bzl", "sh_binary")

LINUX = ["@platforms//os:linux"]
ARM = LINUX + ["@platforms//cpu:aarch64"]
UNIX = select({
    "@platforms//os:linux": [],
    "@platforms//os:osx": [],
    "//conditions:default": ["@platforms//:incompatible"],
})

FIXTURE_EXCLUDES = ["fixtures/**/bin/**", "fixtures/**/obj/**", "fixtures/**/bazel-*/**"]

# rules_shell 0.10 keeps its sources private. Export the Bash entry point
# through its public runfiles and stage the adjacent POSIX implementation.
def _runfiles_library(ctx):
    links = ctx.attr.library[DefaultInfo].default_runfiles.root_symlinks.to_list()
    files = {link.target_file.basename: link.target_file for link in links}
    return [DefaultInfo(
        files = depset([files["runfiles.bash"]]),
        runfiles = ctx.runfiles(files = [files["runfiles.bash"], files["runfiles.sh"]]),
    )]

runfiles_library = rule(
    implementation = _runfiles_library,
    attrs = {"library": attr.label(default = Label("@rules_shell//shell/runfiles"))},
)

def integration(name, fixture = "quickstart", platforms = [], suite = None, reuse = None, data = [], env = {}, inherit = [], helpers = [], steps = []):
    """Declare the fixture, runner inputs and constraints once for all pinned Bazel versions.

    Args:
        name: Scenario identifier.
        fixture: Public example or package-local fixture.
        platforms: Target compatibility constraints.
        suite: Public suite label if different from name.
        reuse: Reuse an existing runner for a different configuration.
        data: Extra case runfiles.
        env: Case-specific environment.
        inherit: Additional opt-in host variables.
        helpers: Additional runner inputs.
        steps: Ordered file operations and Bazel commands for declarative tests.
    """
    runner = (reuse or name) + "_runner"
    case = name + "_cases"
    if fixture in ["quickstart", "catalog-web"]:
        path = "examples/" + fixture
        files = ["//:" + fixture.replace("-", "_") + "_sources"]
    else:
        path = "tests/integration/fixtures/" + fixture
        files = native.glob(["fixtures/" + fixture + "/**"], exclude = FIXTURE_EXCLUDES)

    settings = dict(env, RULES_ARCHIVE = "$(rootpath :rules_archive)")
    inputs = [":rules_archive", ":Integration", "@test_dotnet//:dotnet", "@test_dotnet//:files"] + data
    settings.update(
        INTEGRATION_HOST = "$(rootpath @test_dotnet//:dotnet)",
        INTEGRATION_TOOL = "$(rootpath :Integration)",
        SCENARIO = reuse or name,
    )
    if steps:
        settings["INTEGRATION_STEPS"] = json.encode(steps).replace("$", "$$")
    if not reuse:
        sh_binary(
            name = runner,
            testonly = True,
            srcs = ["managed.sh"],
            data = helpers,
        )

    bazel_integration_tests(
        name = case,
        additional_env_inherit = ["BAZELISK_HOME", "RULES_MSBUILD_TEST_REPOSITORY_CACHE"] + inherit,
        bazel_binaries = bazel_binaries,
        bazel_versions = bazel_binaries.versions.all,
        data = inputs,
        env = settings,
        tags = ["exclusive", "local", "manual", "no-remote", "no-sandbox"] + (["external"] if name.endswith("_remote") else []),
        target_compatible_with = platforms,
        test_runner = ":" + runner,
        workspace_files = files,
        workspace_path = path,
    )
    native.test_suite(
        name = suite or name,
        tags = ["manual"],
        tests = integration_test_utils.bazel_integration_test_names(case, bazel_binaries.versions.all),
    )
