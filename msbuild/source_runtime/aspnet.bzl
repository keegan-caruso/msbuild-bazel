"""Pinned Linux ASP.NET Core shared framework source and project graph."""

_SOURCE = "eaa350d1b3433cb72cdc1c80529274914e73374e"
_MESSAGEPACK = "be938cda59c823ee4a672d45d1d7d642a3f34396"
_KEYS = {
    "adb9793829ddae60": "AspNetCore",
    "b03f5f7f11d50a3a": "MSFT",
    "cc7b13ffcd2ddd51": "Open",
}

def _sources(ctx):
    source = ctx.download_and_extract(
        url = "https://codeload.github.com/dotnet/aspnetcore/tar.gz/" + _SOURCE,
        sha256 = "5cf0b477c85a2cfaf07141c4cfea36f14a6f532a43521b572fb7d51dfd5997a6",
        type = "tar.gz",
        output = "upstream",
        stripPrefix = "aspnetcore-" + _SOURCE,
    )
    message_pack = ctx.download_and_extract(
        url = "https://codeload.github.com/aspnet/MessagePack-CSharp/tar.gz/" + _MESSAGEPACK,
        sha256 = "4efc2a1ec72c30757e5622e11ee30e49e091829f49a06589bd60d4dc7daa50fc",
        type = "tar.gz",
        output = "upstream/src/submodules/MessagePack-CSharp",
        stripPrefix = "MessagePack-CSharp-" + _MESSAGEPACK,
    )
    packages = json.decode(ctx.read(ctx.attr.inventory))["packages"]
    arcade = [p for p in packages if p["id"] == "Microsoft.DotNet.Arcade.Sdk"][0]
    ctx.download_and_extract(url = arcade["urls"], sha256 = arcade["sha256"], type = "zip", output = "arcade")

    return {
        "sourceCommit": _SOURCE,
        "sourceArchiveSha256": source.sha256,
        "messagePackCommit": _MESSAGEPACK,
        "messagePackArchiveSha256": message_pack.sha256,
        "arcade": arcade["version"],
        "arcadeArchiveSha256": arcade["sha256"],
    }

def _runtime_sources(ctx, inputs):
    # Reuse exactly the runtime repository that produced the CoreCLR packs.
    # Avoid extracting the entire source archive a second time.
    root = ctx.path(ctx.attr.runtime_build).dirname
    for path in inputs:
        if not path.startswith("runtime/"):
            continue
        source = root.get_child(path.removeprefix("runtime/"))
        if path.startswith("runtime/src/libraries/System.Diagnostics.EventLog/ref/"):
            # Keep empty disposal methods. Component.Finalize calls Dispose
            # even when a Windows-only constructor failed on Linux.
            body = "throw new System.PlatformNotSupportedException();"
            lines = [
                line if "void Dispose(" in line else line.replace("throw null;", body).replace("{ }", "{ " + body + " }")
                for line in ctx.read(source).split("\n")
            ]
            ctx.file(path, "\n".join(lines), executable = False)
        else:
            ctx.file(path, ctx.read(source), executable = False)

def _project(member, public_key):
    runtime = member["project"].startswith("runtime/")
    settings = {
        "RootNamespace": member["rootNamespace"],
        "Nullable": member["nullable"],
        "PublicSign": "true",
        "SignAssembly": "true",
        "ImplicitUsings": "disable" if runtime else "enable",
        "AssemblyOriginatorKeyFile": "../../arcade/tools/snk/" + _KEYS[member["token"]] + ".snk",
        "GenerateResxSourceEmitFormatMethods": "false" if runtime else "true",
        "GenerateResxSourceOmitGetResourceString": "true" if runtime else "false",
        "DefineConstants": ";".join(member["constants"]),
    }
    lines = ['<Project Sdk="Microsoft.NET.Sdk%s">' % (".Razor" if member["razor"] else ""), "  <PropertyGroup>"]
    lines.extend(["    <%s>%s</%s>" % (key, value, key) for key, value in settings.items()])
    lines.extend(["  </PropertyGroup>", "  <ItemGroup>", '    <Using Remove="System.Net.Http;System.Linq" />'])
    for dep in member["references"]:
        lines.append('    <ProjectReference Include="../%s/%s.csproj" Private="false" />' % (dep, dep))
    for friend in member["friends"]:
        lines.append('    <InternalsVisibleTo Include="%s" Key="%s" />' % (friend, public_key))
    for path in member["sources"]:
        lines.append('    <Compile Include="../../%s" />' % path)
    for path in member["razor"]:
        lines.append('    <RazorComponent Include="../../%s" Link="%s" />' % (path, path.split("/")[-1]))
    for path, class_name, manifest, logical in member["resources"]:
        metadata = {"ClassName": class_name, "ManifestResourceName": manifest, "LogicalName": logical}
        attributes = "".join([' %s="%s"' % (key, value) for key, value in metadata.items() if value])
        lines.append('    <EmbeddedResource Include="../../%s"%s />' % (path, attributes))
    lines.extend(["  </ItemGroup>", "</Project>", ""])
    return "\n".join(lines)

def _prepare(ctx):
    provenance = _sources(ctx)
    plan = json.decode(ctx.read(ctx.attr.plan))
    public_key = ctx.read("arcade/tools/StrongName.props").split("<MicrosoftAspNetCorePublicKey>")[1].split("<")[0]
    shared = plan["tools"] + ["arcade/tools/GenerateResxSource.targets"] + ["arcade/tools/snk/" + key + ".snk" for key in _KEYS.values()]
    for file in [ctx.attr.props, ctx.attr.targets]:
        ctx.file(file.name.split("/")[-1], ctx.read(file), executable = False)
        shared.append(file.name.split("/")[-1])
    projects = {}
    outputs = {}
    inputs = {p: True for p in shared}
    for name, member in plan["members"].items():
        directory = "framework/" + name + "/"
        project = directory + name + ".csproj"
        ctx.file(project, _project(member, public_key), executable = False)
        files = [project] + member["sources"] + member["razor"] + [r[0] for r in member["resources"]]
        inputs.update({p: True for p in files})
        output = directory + "bin/Release/net11.0"
        projects[project] = {"Inputs": files, "OutputDirectories": [output, directory + "obj/Release/net11.0"]}
        outputs[project + "|net11.0"] = [output, name + ".dll", "Library"]

    _runtime_sources(ctx, inputs)

    # One aggregate root keeps offline Restore to a single graph walk.
    entry = "Framework.csproj"
    references = ['    <ProjectReference Include="%s" />' % project for project in projects]
    ctx.file(entry, '<Project Sdk="Microsoft.NET.Sdk">\n  <ItemGroup>\n' + "\n".join(references) + "\n  </ItemGroup>\n</Project>\n", executable = False)
    inputs[entry] = True
    projects[entry] = {"Inputs": [entry], "OutputDirectories": ["bin/Release/net11.0", "obj/Release/net11.0"]}
    ctx.file("graph.json", json.encode({
        "Version": 1,
        "SdkVersion": "11.0.101",
        "RestorePlan": "ProjectOnly",
        "RestoreLockedMode": [],
        "ExecutionEngine": "InProcess",
        "Properties": {"Configuration": "Release"},
        "Entry": entry,
        "SharedInputs": shared + plan["corePack"],
        "Projects": projects,
    }), executable = False)
    ctx.file("BUILD.bazel", """load(%s, "aspnet_framework")
package(default_visibility = ["//visibility:public"])
aspnet_framework(
    name = "web_layout",
    core = %s,
    platform = %s,
    inputs = %s,
    outputs = %s,
    provenance = %s,
)
""" % (
        json.encode(str(ctx.attr._product)),
        json.encode(ctx.attr.core),
        json.encode(ctx.attr.platform),
        json.encode(sorted(inputs.keys())),
        json.encode(outputs),
        json.encode(provenance),
    ))
    return ctx.repo_metadata(reproducible = True)

aspnet_repository = repository_rule(
    implementation = _prepare,
    attrs = {
        "core": attr.string(mandatory = True),
        "platform": attr.string(mandatory = True),
        "runtime_build": attr.label(mandatory = True),
        "inventory": attr.label(mandatory = True),
        "plan": attr.label(default = Label(":11.0.1/aspnet/projects.json")),
        "props": attr.label(default = Label(":11.0.1/aspnet/Directory.Build.props")),
        "targets": attr.label(default = Label(":11.0.1/aspnet/Directory.Build.targets")),
        "_product": attr.label(default = Label(":aspnet_product.bzl")),
    },
)
