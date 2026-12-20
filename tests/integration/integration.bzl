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
        files = native.glob(["fixtures/" + fixture + "/**"])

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
        tags = ["exclusive", "manual", "no-sandbox"],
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
