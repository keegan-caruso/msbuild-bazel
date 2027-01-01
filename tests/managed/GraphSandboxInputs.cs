using System.Text.Json.Nodes;

public sealed class GraphSandboxInputs : ToolFixture
{
    [Fact]
    public void DirectSandboxInputsFailClosedBeforeAnyPrivateWrites()
    {
        if (OperatingSystem.IsWindows()) return;
        // Match the physical working directory returned by the child process on macOS (/var vs /private/var).
        var root = RulesMSBuild.ShortDirectory.PhysicalPath(Root) + "/sandbox/processwrapper-sandbox/1/execroot/_main";
        var outer = PathOf("execroot/_main");
        const string path = "App/App.csproj";
        static void Link(string directory, string relative, string source)
        {
            var destination = Path.Combine(directory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.CreateSymbolicLink(destination, source);
        }
        Write(Path.Combine(outer, path), "<Project />");
        Link(root, path, Path.Combine(outer, path));
        static JsonNode Project(string file) => System.Text.Json.JsonSerializer.SerializeToNode(
            new RulesMSBuild.ProjectContract([], [], Configurations: [
                new([], [file], [file[..file.LastIndexOf('/')] + "/bin/Release/net11.0"])]))!;
        var projects = new JsonObject { [path] = Project(path) };
        var inputs = projects[path]!["Configurations"]![0]!["Inputs"]!.AsArray();
        var contract = new JsonObject
        {
            ["RestorePlan"] = "ProjectOnly", ["RestoreLockedMode"] = new JsonArray(), ["ExecutionEngine"] = "InProcess",
            ["Version"] = 3, ["Entry"] = path, ["Entries"] = new JsonArray(path), ["Properties"] = new JsonObject(),
            ["SdkVersion"] = SdkVersion, ["SharedInputs"] = new JsonArray(), ["ExternalProjects"] = new JsonObject(),
            ["BatchRestoreEligible"] = true, ["Projects"] = projects
        };
        Dictionary<string, string?> assets = new() { ["RULES_MSBUILD_PARTITION_ASSETS"] = PathOf("assets") };
        void Reject(string message, string? cwd = null, string[]? references = null, bool prepared = false)
        {
            Json("contract.json", contract);
            DotnetRun(new[] { GraphRunner, "sandbox-action", SDK, PathOf("contract.json"), PathOf("out"), PathOf("plan") }.Concat(references ?? []), cwd ?? root,
                new Dictionary<string, string?>(prepared ? assets : []) { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" }).Reject(message);
            foreach (string directory in new[] { outer, root })
                foreach (string name in new[] { ".nuget", ".package-source", ".graph-refs", "App/obj" })
                    Assert.False(Path.Exists(Path.Combine(directory, name)), name);
            Assert.Equal("<Project />", File.ReadAllText(Path.Combine(outer, path)));
        }
        JsonObject External() => new() { ["Lib/Lib.csproj"] = new JsonObject { ["Framework"] = "net11.0", ["Implementation"] = "Lib/Lib.dll", ["Reference"] = "Lib/ref/Lib.dll", ["Symbols"] = "" } };
        Reject("requires a local Bazel sandbox", outer);
        foreach (var folder in new[] { "App", "APP/Child", "src/obj/Child", "src/Child" })
        {
            string file = folder + "/Child.csproj";
            projects[file] = Project(file);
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
        contract["GroupRestoreEligible"] = false;
        Reject("requires a plain synchronized SDK selection", prepared: true);
        contract["GroupRestoreEligible"] = true;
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
        Write(Path.Combine(outer, "bazel-out/Lib.dll"), "input");
        Link(root, "bazel-out/Lib.dll", PathOf("contract.json"));
        Reject("Sandbox input link changed", references: ["bazel-out/Lib.dll", ".graph-refs/Lib/Lib.dll"], prepared: true);
        contract.Remove("PartitionReferences");
        contract.Remove("PackageDigests");
        contract.Remove("GroupRestoreEligible");
        contract["BatchRestoreEligible"] = true;
        Reject("Sandbox input link changed", references: ["bazel-out/Lib.dll", ".graph-refs/Lib/Lib.dll"]);
        contract["ExternalProjects"] = new JsonObject();
        Directory.CreateSymbolicLink(Path.Combine(root, "App/bin"), Path.Combine(outer, "App"));
        Reject("Symlinks are not supported");
        Directory.Delete(Path.Combine(root, "App/bin"));
        File.Delete(Path.Combine(root, path));
        Link(root, path, PathOf("contract.json"));
        Reject("Sandbox input link changed");
        File.Delete(Path.Combine(root, path));
        Directory.Delete(Path.Combine(root, "App"));
        Directory.CreateSymbolicLink(Path.Combine(root, "App"), Path.Combine(outer, "App"));
        Reject("Symlinks are not supported");
        Directory.Delete(Path.Combine(root, "App"));
        Write(Path.Combine(root, "inside/App/App.csproj"), "<Project />");
        Link(root, path, Path.Combine(root, "inside/App/App.csproj"));
        Reject("Sandbox input link changed");
        File.Delete(Path.Combine(root, path));
        Link(root, path, Path.Combine(outer, path));
        string other = PathOf("other-execroot/_main");
        Write(Path.Combine(other, "App/Other.cs"), "class Other {}");
        Link(root, "App/Other.cs", Path.Combine(other, "App/Other.cs"));
        inputs.Add("App/Other.cs");
        Reject("Sandbox input link changed");
        inputs.RemoveAt(1);
        File.Delete(Path.Combine(root, "App/Other.cs"));
        string custom = PathOf("sandbox/custom-sandbox/nested/execroot/_main");
        Link(custom, path, Path.Combine(other, "App/Other.cs"));
        Reject("Sandbox input link changed", custom);
        File.Delete(Path.Combine(custom, path));
        Write(Path.Combine(other, path), "<Project />");
        Link(custom, path, Path.Combine(other, path));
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
        Link(root, generated, PathOf("contract.json"));
        Reject("Sandbox input link changed", references: [generated, mapped]);
        Assert.False(Path.Exists(Path.Combine(root, mapped)));

        // Stop after sandbox preparation and before Restore so the fixture can
        // inspect the actual adjacency layout without running MSBuild.
        string target = Path.Combine(other, "bazel-out/Lib.dll");
        Write(target, "input");
        Link(custom, "bazel-out/Lib.dll", target);
        Link(custom, generated, Path.Combine(outer, generated));
        Reject("Sandbox input link changed", custom, [generated, mapped]);
        Assert.False(Path.Exists(Path.Combine(custom, mapped)));
        File.Delete(Path.Combine(custom, generated));
        Write(Path.Combine(other, generated), "class Generated {}");
        Link(custom, generated, Path.Combine(other, generated));
        contract["DefinitionDigests"] = new JsonObject { [path] = new string('0', 64) };
        Reject("Graph definition changed", custom, [generated, mapped, "bazel-out/Lib.dll", ".graph-refs/Lib/Lib.dll"]);
        Assert.Equal(Path.Combine(other, generated), new FileInfo(Path.Combine(custom, mapped)).LinkTarget);
        Assert.Equal(target, new FileInfo(Path.Combine(custom, ".graph-refs/Lib/Lib.dll")).LinkTarget);
    }
}
