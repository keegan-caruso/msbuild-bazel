internal sealed partial class Scenario
{
    private void WorkspaceSdk()
    {
        const string init = "@rules_msbuild//:init", global = "global.json", selected = "11.0.101";
        const string export = "exports_files([\"global.json\"])\n";
        var original = Read(ModuleFile);
        var metadata = SdkUri(Env("WORKSPACE_SDK_METADATA"));
        Write(ModuleFile, FixtureSdk(original, $"{GlobalPin} platforms = [\"{Rid}\"], metadata_urls = [\"{metadata}\"],"));
        Environment.SetEnvironmentVariable("RULES_MSBUILD_BAZEL", Env("BIT_BAZEL_BINARY"));
        foreach (var (version, rollForward) in new[] { ("11.0.100", "patch"), ("11.0.1", "latestFeature") })
        {
            Delete(Contract, GraphDefs);
            Write(BuildFile, export);
            Write(global, JsonSerializer.Serialize(new { sdk = new { version, rollForward, allowPrerelease = false } }));
            var pin = Hash(global);
            Bazel("run", init);
            Check((string?)Json(Contract)["SdkVersion"] == selected, "Init selected the wrong SDK");
            var generated = Hash(GraphDefs);
            Append(GraphDefs, "# stale\n");
            Bazel("run", "//:update");
            Check(Hash(GraphDefs) == generated && (string?)Json(Contract)["SdkVersion"] == selected, "Update did not refresh the selected SDK");
            Contains(BazelStdout("run", "//:app"), Greeting);
            Check(Hash(global) == pin, "Workspace maintenance changed the SDK request");
        }

        // Use a fixed declaration so the mismatch reaches ProjectSync even on a fresh lockfile.
        Write(ModuleFile, InitModule(original));
        Write(global, """{"sdk":{"version":"11.0.100","rollForward":"disable"}}""");
        Bazel("build", "//:update", init);
        string[] Snapshot() => new[] { ModuleFile, ModuleLock, global, BuildFile, Contract, GraphDefs }
            .Select(path => File.Exists(path) ? Hash(path) : "absent").ToArray();
        foreach (string target in new[] { "//:update", init })
        {
            if (target == init)
            {
                Delete(Contract, GraphDefs);
                Write(BuildFile, export);
            }
            var before = Snapshot();
            Contains(Fails("run", target), "global.json requests 11.0.100");
            Check(before.SequenceEqual(Snapshot()), $"Rejected {target} modified workspace files");
        }
    }
}
