internal sealed partial class Scenario
{
    private void SdkPolicy()
    {
        string module = Read(ModuleFile);
        const string metadata = "policy-metadata.json", policyKey = "sdk-policy-v1", latest = "@latest_patch//:files";
        var releases = new JsonArray();
        foreach (string version in new[] { "9.0.203-preview.2", "9.0.203-preview.10", "10.0.100", "10.0.101", "10.0.109",
            "10.0.200", "10.0.204-preview.1", "10.0.204", "11.0.100" })
        {
            var release = SdkRelease("sdk", version, version + ".tar.gz", "10.0.0");
            release["sdks"] = new JsonArray(release["sdk"]!.DeepClone());
            releases.Add(release);
        }
        var data = new JsonObject { ["releases"] = releases };
        Save(metadata, data);
        Write(ModuleFile, SdkExtension);
        Write(BuildFile, """exports_files(glob(["*.json"]))""");
        var expected = new JsonObject();
        string PolicyKey(string version, string policy, bool preview) =>
            JsonSerializer.Serialize(new object[] { version, policy, preview || version.Contains('-'), new[] { SdkUri(metadata) } });
        void Case(string name, string version, string rollForward, bool allowPrerelease, string selected)
        {
            Write(name + ".json", JsonSerializer.Serialize(new { sdk = new { version, rollForward, allowPrerelease } }));
            Append(ModuleFile, $"dotnet.sdk(name=\"{name}\",global_json=\"//:{name}.json\",platforms=[\"{Rid}\"],metadata_urls=[\"{SdkUri(metadata)}\"])\nuse_repo(dotnet,\"{name}\")\n");
            if (rollForward != "disable") expected[PolicyKey(version, rollForward, allowPrerelease)] = selected;
        }
        Case("patch", "10.0.100", "patch", true, "10.0.100");
        Case("fallback", "10.0.102", "patch", true, "10.0.109");
        Case("latest_patch", "10.0.100", "latestPatch", true, "10.0.109");
        Case("latest_feature", "10.0.100", "latestFeature", false, "10.0.204");
        Case("preview", "10.0.100", "latestFeature", true, "10.0.204");
        Case("preview_patch", "9.0.203-preview.2", "latestPatch", true, "9.0.203-preview.10");
        Case("explicit_preview_false", "9.0.203-preview.2", "latestPatch", false, "9.0.203-preview.10");
        Case("stable_patch", "10.0.204-preview.1", "latestPatch", true, "10.0.204");
        Case("exact", "10.0.100", "disable", true, "10.0.100");
        void Verify()
        {
            var facts = SdkFacts(policyKey);
            Check(JsonNode.DeepEquals(facts[policyKey], expected), facts.ToString());
            Check(facts["sdk-v1"]!.AsObject().Any(p => JsonNode.Parse(p.Key)![0]!.ToString() == "10.0.109"), "Missing SDK fact");
        }
        Bazel("build", latest, "@preview//:files");
        Verify();
        var newer = releases[0]!["sdk"]!.DeepClone();
        newer["version"] = "10.0.110";
        releases.Add(new JsonObject { ["sdk"] = newer });
        Save(metadata, data);
        RefreshSdkExtension();
        Bazel("build", latest);
        Verify();
        ExpandSdkPlatforms();
        Bazel("build", latest);
        Verify();
        Shutdown();
        Delete(metadata);
        SdkClone("recovery", () => SdkBatch("recovery-base", ["build", latest, StrictLock]), Directory.GetFiles(".", "*.json"));
        Replace("latest_patch.json", "latestPatch", "latestFeature");
        // The preview declaration already locked this policy. Reuse it offline.
        Bazel("build", latest, StrictLock);
        Replace("latest_patch.json", "latestFeature", "latestPatch");
        Replace("latest_patch.json", "10.0.100", "10.0.101");
        Save(metadata, data);
        Contains(Fails("build", latest, StrictLock), "changed its facts");
        Delete(metadata);
        Replace("latest_patch.json", "10.0.101", "10.0.100");

        void EditFacts(Action<JsonObject> edit)
        {
            var facts = SdkFacts(policyKey);
            edit(facts[policyKey]!.AsObject());
            var doc = facts.Root;
            doc["moduleExtensions"] = new JsonObject();
            Save(ModuleLock, doc);
        }
        EditFacts(policies => policies.Remove(PolicyKey("10.0.100", "patch", true)));
        Bazel("query", "@patch//:all");
        Verify();
        var previous = SdkFacts(policyKey);
        EditFacts(policies =>
        {
            foreach (var key in policies.Select(p => p.Key).Where(k => JsonNode.Parse(k)![1]!.ToString() == "latestPatch").ToArray())
                policies[key] = "11.0.100";
        });
        Contains(Fails("query", "@latest_patch//:all"), "SDK selection does not satisfy global.json");
        Save(ModuleLock, previous.Root);
        Save(metadata, data);
        string wrapper = IntegrationDir + "/sdk_update_fixture.sh";
        Environment.SetEnvironmentVariable("SDK_UPDATE_OUTPUT_BASE", OutputBase);
        string[] update = ["run", "@latest_patch//:update", "--", "--bazel", wrapper];
        var selected = PolicyKey("10.0.100", "latestPatch", true);
        Bazel(update);
        var after = SdkFacts(policyKey);
        Check(after[policyKey]![selected]!.ToString() == "10.0.110", "SDK update");
        foreach (var group in new[] { "sdk-v1", policyKey })
            foreach (var (key, value) in previous[group]!.AsObject())
                if (key != selected) Check(JsonNode.DeepEquals(value, after[group]![key]), key);
        Check(JsonNode.DeepEquals(previous["runtime-v1"], after["runtime-v1"]), "Unrelated runtime facts changed");
        Replace(metadata, "10.0.110", "10.0.111");
        Bazel(update);
        Bazel("query", "@latest_patch//:all", StrictLock);
        var valid = SdkFacts(policyKey);
        Check(valid[policyKey]![selected]!.ToString() == "10.0.111", "Repeated SDK update");
        Delete(metadata);
        Fails(update);
        Check(JsonNode.DeepEquals(valid, SdkFacts(policyKey)), "Failed update changed facts");

        Write(ModuleFile, module);
        QuickstartSync();
        SelectSdk(metadata: Env("SDK_POLICY_METADATA"));
        Write("global.json", """{"sdk":{"version":"10.0.300","rollForward":"latestPatch","allowPrerelease":false}}""");
        Write("NuGet.Config", """<configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>""");
        const string project = "App/App.csproj";
        Replace(project, "</Project>", """<ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup></Project>""");
        Replace(BuildFile, "\"msbuild_sync\")", "\"msbuild_sync\", \"msbuild_nuget_update\")");
        Append(BuildFile, "\nmsbuild_nuget_update(name=\"update_packages\", projects=[\"App/App.csproj\", \"Tests/Tests.csproj\"])\n");
        Bazel("run", "//:update_packages");
        Append(ModuleFile, """

            nuget = use_extension("@rules_msbuild//msbuild:extensions.bzl", "nuget")
            nuget.lock(name="nuget", lockfile="//:nuget.lock.json")
            use_repo(nuget, "nuget")
            """);
        Replace(BuildFile, "name = \"sync\",", "name = \"sync\", package_lock=\"@nuget//:packages\", qualification=\"auto\",");
        Bazel("run", "//:sync");
        QuickstartTargets();
        string[] combined = ["run", "@dotnet//:update", "--", "--bazel", wrapper, "--nuget-update", "//:update_packages", "--sync", "//:sync"];
        var graph = Hash("graph.generated.json");
        var packages = Hash("nuget.lock.json");
        Replace(project, "13.0.3", "99.0.0");
        Contains(Fails(combined), "existing locks were left unchanged");
        Check(graph == Hash("graph.generated.json") && packages == Hash("nuget.lock.json"), "Package failure changed graph or locks");
        Replace(project, "99.0.0", "12.0.3");
        Contains(Fails("run", "//:sync"), "NU1004");
        Bazel(combined);
        Bazel("run", "//:sync", "--", "--check");
        var manifest = Json("nuget.lock.json");
        Check(manifest["sdkVersion"]!.ToString() == "10.0.302" && manifest["packages"]!.AsArray().Any(p =>
            p!["id"]!.ToString() == "Newtonsoft.Json" && p["version"]!.ToString() == "12.0.3"), "NuGet manifest");
        Check(Json("App/packages.lock.json")["dependencies"]!["net10.0"]!["Newtonsoft.Json"]!["resolved"]!.ToString() == "12.0.3", "NuGet lock");
        Contains(Bazel("run", "//:app"), Greeting);
        Check((string?)Json("graph.generated.json")["SdkVersion"] == "10.0.302", "SDK version");
        Bazel("test", "//:tests", "--test_output=errors");
    }
}
