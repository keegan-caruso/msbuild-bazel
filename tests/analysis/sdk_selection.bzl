"""SDK policy checks independent of repository fetching."""

load("@rules_testing//lib:unit_test.bzl", "unit_test")
load("//msbuild/testing:internal.bzl", "global_json_sdk", "select_sdk_version")
load(":helpers.bzl", "failure_test")

def _select(contents, version = "10.0.400"):
    releases = json.encode({"releases": [{"sdk": {"version": version}}]})
    return select_sdk_version(releases, global_json_sdk(contents))

def _policies(env):
    settings = global_json_sdk("""{"$schema":"https://example.test/global.json", /* block */
        "sdk":{"version":"10.0.400","rollForward":"disable","allowPrerelease":false}} // tail""")
    env.expect.that_str(settings["rollForward"]).equals("disable")
    env.expect.that_bool(settings["allowPrerelease"]).equals(False)
    for contents in [
        '{"sdk":{"version":"10.0.400","rollForward":"latestPatch"}}',
        '{"sdk":{"version":"10.0.100","rollForward":"latestFeature"}}',
        '{"sdk":{"version":"10.0.100","rollForward":"LATESTFEATURE"}}',
        '{"sdk":{"version":"10.0.400"},"msbuild-sdks":{"Example.Sdk":"1.0.0"}}',
    ]:
        env.expect.that_str(_select(contents)).equals("10.0.400")
    preview = '{"sdk":{"version":"10.0.400-preview.1","rollForward":"latestPatch","allowPrerelease":false}}'
    env.expect.that_str(_select(preview, "10.0.400-preview.2")).equals("10.0.400-preview.2")

def _validate(ctx):
    _select(ctx.attr.settings)
    return []

_declaration = rule(
    implementation = _validate,
    attrs = {
        "settings": attr.string(),
    },
)

def sdk_selection_tests(name):
    """Exercise release selection and reject invalid global.json.

    Args:
        name: Test prefix.
    """
    unit_test(name = name, impl = _policies)
    for case, contents, message in [
        ("missing", '{"sdk":{}}', "requires sdk.version"),
        ("policy", '{"sdk":{"version":"10.0.400","rollForward":"latestMajor"}}', "rollForward must be disable, patch, latestPatch or latestFeature"),
        ("band", '{"sdk":{"version":"10.0.399","rollForward":"latestPatch"}}', "no SDK satisfying global.json"),
        ("paths", '{"sdk":{"version":"10.0.400","paths":[".dotnet"]}}', "Unsupported global.json sdk field: paths"),
        ("test", '{"sdk":{"version":"10.0.400"},"test":{"runner":"Microsoft.Testing.Platform"}}', "Unsupported global.json field: test"),
        ("msbuild", '{"sdk":{"version":"10.0.400"},"msbuild-sdks":{"Example.Sdk":42}}', "msbuild-sdks"),
    ]:
        label = name + "_" + case
        _declaration(name = label + "_invalid", tags = ["manual"], settings = contents)
        failure_test(label, ":" + label + "_invalid", message)
