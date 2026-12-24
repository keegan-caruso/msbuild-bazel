"""Fetch pinned Buildifier and Buildozer binaries from scripts/starlark-tools.json."""

load("@bazel_tools//tools/build_defs/repo:http.bzl", "http_file")

_PLATFORMS = {
    "Darwin-arm64": ("darwin_arm64", ["@platforms//os:osx", "@platforms//cpu:aarch64"]),
    "Linux-x86_64": ("linux_x86_64", ["@platforms//os:linux", "@platforms//cpu:x86_64"]),
    "Linux-aarch64": ("linux_aarch64", ["@platforms//os:linux", "@platforms//cpu:aarch64"]),
    "Windows-x86_64": ("windows", ["@platforms//os:windows"]),
}

def _tools_repo_impl(ctx):
    rows = ['package(default_visibility = ["//visibility:public"])']
    for _key, (name, constraints) in sorted(_PLATFORMS.items()):
        rows.append("config_setting(name = %s, constraint_values = %s)" % (json.encode(name), json.encode(constraints)))
    for tool in ["buildifier", "buildozer"]:
        choices = {}
        for key, (name, _constraints) in sorted(_PLATFORMS.items()):
            suffix = ".exe" if key.startswith("Windows-") else ""
            repo = "starlark_%s_%s" % (tool, name)
            choices[":" + name] = "@%s//file:%s%s" % (repo, tool, suffix)
        rows.append("alias(name = %s, actual = select(%s, no_match_error = %s))" % (
            json.encode(tool),
            json.encode(choices),
            json.encode("Unsupported host platform for " + tool),
        ))
    ctx.file("BUILD.bazel", "\n".join(rows) + "\n")
    return ctx.repo_metadata(reproducible = True)

_tools_repo = repository_rule(implementation = _tools_repo_impl)

def _starlark_tools_impl(ctx):
    pins = json.decode(ctx.read(Label("//:scripts/starlark-tools.json")))
    if pins["buildifier"]["version"] != pins["buildozer"]["version"]:
        fail("Buildifier and Buildozer releases must match")
    for tool in ["buildifier", "buildozer"]:
        platforms = pins[tool]["platforms"]
        for key, (name, _constraints) in sorted(_PLATFORMS.items()):
            artifact = platforms[key]
            suffix = ".exe" if key.startswith("Windows-") else ""
            http_file(
                name = "starlark_%s_%s" % (tool, name),
                urls = [artifact["url"]],
                sha256 = artifact["sha256"],
                canonical_id = artifact["sha256"],
                downloaded_file_path = tool + suffix,
                executable = True,
            )
    _tools_repo(name = "starlark_tools")
    return ctx.extension_metadata(reproducible = True)

starlark_tools = module_extension(implementation = _starlark_tools_impl)
