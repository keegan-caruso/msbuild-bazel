using System.IO.Compression;

internal sealed partial class Scenario
{
    private void PackageSdks()
    {
        const string archive = "microsoft.dotnet.arcade.sdk.1.0.0.nupkg";
        using (var package = ZipFile.Open(archive, ZipArchiveMode.Create))
            foreach (var (path, text) in new[] {
                ("Microsoft.DotNet.Arcade.Sdk.nuspec", "<package><metadata><id>Microsoft.DotNet.Arcade.Sdk</id><version>1.0.0</version><authors>fixture</authors><description>fixture</description><packageTypes><packageType name=\"MSBuildSdk\" /></packageTypes></metadata></package>"),
                ("sdk/Sdk.props", "<Project><PropertyGroup><DefineConstants>$(DefineConstants);PACKAGE_SDK</DefineConstants></PropertyGroup><ItemGroup><GlobalAnalyzerConfigFiles Include=\"$(MSBuildProjectDirectory)/../../missing.globalconfig\" /></ItemGroup></Project>"),
                ("sdk/Sdk.targets", "<Project />") })
            {
                using var writer = new StreamWriter(package.CreateEntry(path).Open());
                writer.Write(text);
            }
        var global = Json("global.json");
        global["msbuild-sdks"] = new JsonObject { ["Microsoft.DotNet.Arcade.Sdk"] = "1.0.0", ["Unused.Sdk"] = "9.9.9" };
        Save("global.json", global);
        const string config = "<configuration><packageSources><clear /></packageSources></configuration>";
        Write("NuGet.Config", config);
        Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><Import Project="Sdk.props" Sdk="Microsoft.DotNet.Arcade.Sdk" /><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><Content Include="../NuGet.Config" Link="NuGet.Config" CopyToOutputDirectory="Always" /></ItemGroup></Project>
            """);
        Write("App/Program.cs", "#if PACKAGE_SDK\nSystem.Console.WriteLine(\"declared SDK\");\n#else\n#error Missing package SDK\n#endif");
        Write("mapping.json", """{"projectDefaults":{"referenceBoundary":true}}""");
        string authored = $$"""
            load("@rules_msbuild//msbuild:defs.bzl","msbuild_nuget_package","msbuild_package_lock","msbuild_graph_binary")
            load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")
            msbuild_nuget_package(name="sdk",package_id="Microsoft.DotNet.Arcade.Sdk",version="1.0.0",archive="{{archive}}",archive_sha256="{{Hash(archive)}}",content_hash="{{Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(archive)))}}")
            msbuild_package_lock(name="packages",packages=[":sdk"])
            msbuild_sync(name="sync",package_build=True,package_lock=":packages",mappings="mapping.json",projects=["App/App.csproj"])

            """;
        void Sync(bool prepared)
        {
            Write(BuildFile, authored);
            Bazel("run", "//:sync");
            Bazel("run", "//:sync", "--", "--check");
            Append(BuildFile, "load(\":graph.generated.bzl\",\"app_graph\")\napp_graph(name=\"graph\"" +
                (prepared ? ",linux_stable_paths=True" : "") + ")\nmsbuild_graph_binary(name=\"app\",graph=\":graph\",project=\"App/App.csproj\")\n");
        }
        void ConfigUnchanged()
        {
            Check(Read("NuGet.Config") == config && Read(GraphWorkspace + "/App/bin/Release/net11.0/NuGet.Config") == config,
                "Package SDK bootstrap changed authored NuGet.Config");
        }
        void RejectMissingSdk()
        {
            Write(BuildFile, authored.Replace("packages=[\":sdk\"]", "packages=[]"));
            Contains(Fails("run", "//:sync"), "Microsoft.DotNet.Arcade.Sdk");
        }
        // Always exercise ordinary Restore before enabling the optional preparation action.
        Sync(prepared: false);
        Contains(Bazel("run", "//:app").Replace("\r\n", "\n"), "\ndeclared SDK\n");
        ConfigUnchanged();
        RejectMissingSdk();
        if (Rid == "linux-arm64")
        {
            Write("mapping.json", """{"projectDefaults":{"referenceBoundary":true,"preparedRestore":true}}""");
            Sync(prepared: true);
            Check(Json(Contract)["Restore"] != null, "Missing prepared Restore contract");
            Contains(Bazel("run", "//:app").Replace("\r\n", "\n"), "\ndeclared SDK\n");
            Check((bool?)Json(GraphReport)["preparedRestore"] == true, "Restore was not prepared");
            Replace("App/Program.cs", "declared SDK", "edited SDK");
            string events = Path.Combine(Temp, "package-sdk-body.bep");
            Contains(Bazel("run", "//:app", "--build_event_json_file=" + events).Replace("\r\n", "\n"), "\nedited SDK\n");
            var metrics = File.ReadLines(events).Select(line => JsonNode.Parse(line)).First(n => n?["buildMetrics"] != null)!["buildMetrics"]!["actionSummary"]!;
            Check(metrics["actionData"]!.AsArray().Where(a => (string?)a!["mnemonic"] == "MSBuildGraphRestore")
                .Sum(a => (int?)a!["actionsExecuted"] ?? 0) == 0, "Body edit repeated package-SDK Restore");
            ConfigUnchanged();
            RejectMissingSdk();
        }
    }
}
