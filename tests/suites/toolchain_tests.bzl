"""Validate the downloadable SDK and Bazelisk pins and probe the selected versions."""

load("@repo_toolchain_pins//:pins.bzl", "BAZEL", "EXPECTED_BAZEL", "PINS", "SDK")
load("@rules_shell//shell:sh_test.bzl", "sh_test")
load("@rules_testing//lib:unit_test.bzl", "unit_test")

def _error(pins, sdk):
    if pins["dotnet"]["version"] != sdk:
        return "Toolchain pins differ"
    for tool in ["dotnet", "bazelisk"]:
        pin = pins[tool]
        for platform in ["linux-x64", "linux-arm64", "win-arm64", "win-x64", "osx-arm64"]:
            download = pin if platform == "linux-x64" else pin.get("platforms", {}).get(platform)
            key = tool + "/" + platform
            if not download:
                return "Missing toolchain platform: " + key
            digest = download.get("sha256", "")
            if type(digest) != "string" or len(digest) != 64 or not all([c in "0123456789abcdef" for c in digest.elems()]):
                return "Invalid tool digest: " + key
            if not download.get("url", "").startswith("https://"):
                return "HTTPS download required: " + key
    return ""

def _manifest(env):
    env.expect.that_str(_error(PINS, SDK)).equals("")
    env.expect.that_str(_error(PINS, "invalid")).equals("Toolchain pins differ")
    for name, change, diagnostic in [
        ("dotnet", {"sha256": "A" * 64}, "Invalid tool digest"),
        ("bazelisk", {"sha256": "a" * 63}, "Invalid tool digest"),
        ("dotnet", {"url": "http://invalid.example/sdk"}, "HTTPS download required"),
    ]:
        pins = dict(PINS)
        pins[name] = pins[name] | change
        env.expect.that_str(_error(pins, SDK)).equals(diagnostic + ": " + name + "/linux-x64")
    platforms = dict(PINS["bazelisk"]["platforms"])
    platforms.pop("win-arm64")
    pins = dict(PINS, bazelisk = dict(PINS["bazelisk"], platforms = platforms))
    env.expect.that_str(_error(pins, SDK)).equals("Missing toolchain platform: bazelisk/win-arm64")

def toolchain_tests(name):
    """Check manifest data and the selected SDK and Bazel versions.

    Args:
        name: Name of the combined test suite.
    """
    unit_test(name = name + "_manifest", impl = _manifest)
    sh_test(
        name = name + "_versions",
        size = "small",
        srcs = ["check_toolchain.sh"],
        args = ["$(rootpath @test_dotnet//:dotnet)", SDK, BAZEL, EXPECTED_BAZEL],
        data = ["//:global.json", "@test_dotnet//:dotnet", "@test_dotnet//:files"],
    )
    native.test_suite(name = name, tests = [":" + name + "_manifest", ":" + name + "_versions"])
