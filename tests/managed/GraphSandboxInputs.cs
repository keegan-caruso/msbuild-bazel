using System.Text.Json.Nodes;

public sealed class GraphSandboxInputs : ToolFixture
{
    [Fact]
    public void DirectSandboxInputsFailClosedBeforeAnyPrivateWrites()
    {
        if (OperatingSystem.IsWindows()) return;
        string outer = PathOf("execroot/_main"), root = PathOf("sandbox/processwrapper-sandbox/1/execroot/_main");
        const string path = "App/App.csproj";
        foreach (string parent in new[] { root, outer }) Directory.CreateDirectory(Path.Combine(parent, "App"));
        File.WriteAllText(Path.Combine(outer, path), "<Project />");
        File.CreateSymbolicLink(Path.Combine(root, path), Path.Combine(outer, path));
        var inputs = new JsonArray(path);
        var contract = new JsonObject
        {
            ["Version"] = 3, ["Entry"] = path, ["Entries"] = new JsonArray(path), ["Properties"] = new JsonObject(),
            ["SdkVersion"] = SdkVersion, ["SharedInputs"] = new JsonArray(), ["ExternalProjects"] = new JsonObject(), ["BatchRestoreEligible"] = true,
            ["Projects"] = new JsonObject { [path] = new JsonObject { ["Inputs"] = new JsonArray(), ["OutputDirectories"] = new JsonArray(),
                ["Configurations"] = new JsonArray(new JsonObject { ["Properties"] = new JsonObject(), ["Inputs"] = inputs, ["OutputDirectories"] = new JsonArray("App/bin/Release/net11.0") }) } }
        };
        Dictionary<string, string?> assets = new() { ["RULES_MSBUILD_PARTITION_ASSETS"] = PathOf("assets") };
        void Reject(string message, string? cwd = null, string[]? references = null, bool prepared = false)
        {
            Write("contract.json", contract.ToJsonString());
            var result = Run(Dotnet, new[] { GraphRunner, "sandbox-action", SDK, PathOf("contract.json"), PathOf("out"), PathOf("plan") }.Concat(references ?? []), cwd ?? root,
                new Dictionary<string, string?>(prepared ? assets : []) { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" });
            Assert.NotEqual(0, result.Code);
            Assert.Contains(message, result.Stderr);
            foreach (string directory in new[] { outer, root })
                foreach (string name in new[] { ".nuget", ".package-source", ".graph-refs", "App/obj" })
                    Assert.False(Path.Exists(Path.Combine(directory, name)), name);
            Assert.Equal("<Project />", File.ReadAllText(Path.Combine(outer, path)));
        }
        JsonObject External() => new() { ["Lib/Lib.csproj"] = new JsonObject { ["Framework"] = "net11.0", ["Implementation"] = "Lib/Lib.dll", ["Reference"] = "Lib/ref/Lib.dll", ["Symbols"] = "" } };
        Reject("requires a local Bazel sandbox", outer);
        var projects = contract["Projects"]!.AsObject();
        foreach (var folder in new[] { "App", "APP/Child", "src/obj/Child", "src/Child" })
        {
            string file = folder + "/Child.csproj";
            projects[file] = new JsonObject
            {
                ["Inputs"] = new JsonArray(), ["OutputDirectories"] = new JsonArray(),
                ["Configurations"] = new JsonArray(new JsonObject { ["Properties"] = new JsonObject(),
                    ["Inputs"] = new JsonArray(file), ["OutputDirectories"] = new JsonArray(folder + "/bin/Release/net11.0") })
            };
            if (folder == "src/Child")
            {
                Directory.CreateSymbolicLink(Path.Combine(root, "src"), Path.Combine(outer, "App"));
                Reject("Symlinks are not supported");
                Directory.Delete(Path.Combine(root, "src"));
            }
            else
            {
                Reject("requires disjoint project folders");
            }
            projects.Remove(file);
        }
        Reject("Unexpected sandbox reference", references: ["bazel-out/unexpected", ".graph-refs/App.dll"]);
        contract["BatchRestoreEligible"] = false;
        Reject("requires a plain synchronized SDK selection");
        contract["PackageDigests"] = new JsonArray(new string('0', 64));
        contract["SharedInputs"] = new JsonArray("App/packages.lock.json");
        Reject("requires a plain synchronized SDK selection", prepared: true);
        contract["PartitionReferences"] = new JsonObject { [path] = new JsonArray() };
        Reject("requires a plain synchronized SDK selection");
        contract["SharedInputs"]!.AsArray().Add("App/other.txt");
        Reject("requires a plain synchronized SDK selection", prepared: true);
        contract["SharedInputs"]!.AsArray().RemoveAt(1);
        Reject("Expected a regular sandbox source: App/packages.lock.json", prepared: true);
        contract["SharedInputs"] = new JsonArray();
        contract["ExternalProjects"] = External();
        foreach (string folder in new[] { outer, root }) Directory.CreateDirectory(Path.Combine(folder, "bazel-out"));
        File.WriteAllText(Path.Combine(outer, "bazel-out/Lib.dll"), "input");
        File.CreateSymbolicLink(Path.Combine(root, "bazel-out/Lib.dll"), PathOf("contract.json"));
        Reject("Sandbox input link changed", references: ["bazel-out/Lib.dll", ".graph-refs/Lib/Lib.dll"], prepared: true);
        contract.Remove("PartitionReferences");
        contract.Remove("PackageDigests");
        contract["BatchRestoreEligible"] = true;
        Reject("Sandbox input link changed", references: ["bazel-out/Lib.dll", ".graph-refs/Lib/Lib.dll"]);
        contract["ExternalProjects"] = new JsonObject();
        Directory.CreateSymbolicLink(Path.Combine(root, "App/bin"), Path.Combine(outer, "App"));
        Reject("Symlinks are not supported");
        Directory.Delete(Path.Combine(root, "App/bin"));
        File.Delete(Path.Combine(root, path));
        File.CreateSymbolicLink(Path.Combine(root, path), PathOf("contract.json"));
        Reject("Sandbox input link changed");
        File.Delete(Path.Combine(root, path));
        Directory.Delete(Path.Combine(root, "App"));
        Directory.CreateSymbolicLink(Path.Combine(root, "App"), Path.Combine(outer, "App"));
        Reject("Symlinks are not supported");
        Directory.Delete(Path.Combine(root, "App"));
        Directory.CreateDirectory(Path.Combine(root, "App"));
        Directory.CreateDirectory(Path.Combine(root, "inside/App"));
        File.WriteAllText(Path.Combine(root, "inside/App/App.csproj"), "<Project />");
        File.CreateSymbolicLink(Path.Combine(root, path), Path.Combine(root, "inside/App/App.csproj"));
        Reject("Sandbox input link changed");
        File.Delete(Path.Combine(root, path));
        File.CreateSymbolicLink(Path.Combine(root, path), Path.Combine(outer, path));
        string other = PathOf("other-execroot/_main");
        Directory.CreateDirectory(Path.Combine(other, "App"));
        File.WriteAllText(Path.Combine(other, "App/Other.cs"), "class Other {}");
        File.CreateSymbolicLink(Path.Combine(root, "App/Other.cs"), Path.Combine(other, "App/Other.cs"));
        inputs.Add("App/Other.cs");
        Reject("Sandbox input link changed");
        inputs.RemoveAt(1);
        File.Delete(Path.Combine(root, "App/Other.cs"));
        string custom = PathOf("sandbox/custom-sandbox/nested/execroot/_main");
        Directory.CreateDirectory(Path.Combine(custom, "App"));
        File.CreateSymbolicLink(Path.Combine(custom, path), Path.Combine(other, "App/Other.cs"));
        Reject("Sandbox input link changed", custom);
        File.Delete(Path.Combine(custom, path));
        File.WriteAllText(Path.Combine(other, path), "<Project />");
        File.CreateSymbolicLink(Path.Combine(custom, path), Path.Combine(other, path));
        contract["ExternalProjects"] = External();
        Reject("Missing sandbox references", custom);

        string[] candidateMetadata = ["bazel-out/Lib.dll.references.json", ".graph-refs/Lib/Lib.dll.references.json"];
        Reject("Unexpected sandbox reference", custom, references: candidateMetadata);
        contract["GroupRestoreEligible"] = true;
        Reject("Missing sandbox references", custom, references: candidateMetadata);
        Reject("Unexpected sandbox reference", custom, references: [.. candidateMetadata, .. candidateMetadata]);
        Reject("Unexpected sandbox reference", custom,
            references: ["bazel-out/Other.dll.references.json", ".graph-refs/Other/Other.dll.references.json"]);
        Reject("Unexpected sandbox reference", custom,
            references: ["outside/Lib.dll.references.json", ".graph-refs/Lib/Lib.dll.references.json"]);

        const string mapped = "App/Mapped.cs", generated = "bazel-out/Generated.cs";
        Reject("Unexpected sandbox reference", references: [generated, mapped]);
        inputs.Add("App/obj/Mapped.cs");
        Reject("Unexpected sandbox reference", references: [generated, "App/obj/Mapped.cs"]);
        inputs.RemoveAt(1);
        inputs.Add(mapped);
        File.WriteAllText(Path.Combine(outer, generated), "class Generated {}");
        File.CreateSymbolicLink(Path.Combine(root, generated), PathOf("contract.json"));
        Reject("Sandbox input link changed", references: [generated, mapped]);
        Assert.False(Path.Exists(Path.Combine(root, mapped)));

        // Stop after sandbox preparation and before Restore so the fixture can
        // inspect the actual adjacency layout without running MSBuild.
        Directory.CreateDirectory(Path.Combine(custom, "bazel-out"));
        Directory.CreateDirectory(Path.Combine(other, "bazel-out"));
        string target = Path.Combine(other, "bazel-out/Lib.dll");
        File.WriteAllText(target, "input");
        File.CreateSymbolicLink(Path.Combine(custom, "bazel-out/Lib.dll"), target);
        File.CreateSymbolicLink(Path.Combine(custom, generated), Path.Combine(outer, generated));
        Reject("Sandbox input link changed", custom, [generated, mapped]);
        Assert.False(Path.Exists(Path.Combine(custom, mapped)));
        File.Delete(Path.Combine(custom, generated));
        File.WriteAllText(Path.Combine(other, generated), "class Generated {}");
        File.CreateSymbolicLink(Path.Combine(custom, generated), Path.Combine(other, generated));
        contract["DefinitionDigests"] = new JsonObject { [path] = new string('0', 64) };
        Reject("Graph definition changed", custom, [generated, mapped, "bazel-out/Lib.dll", ".graph-refs/Lib/Lib.dll"]);
        Assert.Equal(Path.Combine(other, generated), new FileInfo(Path.Combine(custom, mapped)).LinkTarget);
        Assert.Equal(target, new FileInfo(Path.Combine(custom, ".graph-refs/Lib/Lib.dll")).LinkTarget);
    }
}
