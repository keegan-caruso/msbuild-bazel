using System.Text.RegularExpressions;
using static Harness;

internal static class WorkspaceFixtures
{
    // Accept pre-quoted paths so SDK fixtures can use ProjectSync's Starlark encoder.
    internal static string Override(string module, string pathLiteral) =>
        $"bazel_dep(name=\"{module}\",version=\"0.0.0\")\nlocal_path_override(module_name=\"{module}\",path={pathLiteral})\n";

    internal static string Module(string name, string rulesLiteral) =>
        $"module(name=\"{name}\")\n" + Override("rules_msbuild", rulesLiteral);

    internal static string SdkModule(string name, string rulesLiteral, string declaration) =>
        Module(name, rulesLiteral) + $"""
        dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")
        {declaration}
        use_repo(dotnet,"dotnet")
        register_toolchains("@dotnet//:all")

        """;

    internal static string RewriteRulesOverride(string text, string pathLiteral, bool required = true)
    {
        var pattern = new Regex("""(local_path_override\(\s*module_name\s*=\s*"rules_msbuild",\s*path\s*=\s*)"[^"]+"(?=\s*,?\s*\))""");
        if (required) Harness.Require(pattern.Count(text) == 1, "Expected a single local_path_override");
        return pattern.Replace(text, match => match.Groups[1].Value + pathLiteral);
    }

    internal static string QuickstartWorkspace(string rules, string workspace)
    {
        SafePaths.CopyWorkspace(Combine(rules, "examples/quickstart"), workspace, excludeBuildOutputs: true);
        var module = Combine(workspace, "MODULE.bazel");
        File.WriteAllText(module, RewriteRulesOverride(File.ReadAllText(module), Literal(rules)));
        return workspace;
    }

    internal static void AddLayout(string workspace)
    {
        var build = Combine(workspace, "BUILD.bazel");
        File.WriteAllText(build, "load(\"@rules_msbuild//msbuild:defs.bzl\", \"msbuild_layout\")\n" + File.ReadAllText(build) +
            "\nmsbuild_layout(name=\"layout\", paths={\"global.json\": \"sdk.json\"})\n");
    }

    internal static string AddNativeTools(string workspace, string tools, string rid, string binary)
    {
        var helper = Combine(workspace, binary);
        File.Copy(Combine(tools, binary), helper);
        var build = Combine(workspace, "BUILD.bazel");
        File.WriteAllText(build, "load(\"@rules_msbuild//msbuild:defs.bzl\", \"msbuild_native_tools\")\n" + File.ReadAllText(build) +
            $"\nmsbuild_native_tools(name=\"tools\", runtime_identifier={Literal(rid)}, artifact_tools={Literal(binary)})\n");
        File.AppendAllText(Combine(workspace, "MODULE.bazel"), "\nregister_toolchains(\"//:tools\", \"//:tools_target\")\n");
        return helper;
    }
}
