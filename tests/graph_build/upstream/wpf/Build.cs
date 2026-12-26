#:property PublishAot=false
#:property UseAppHost=false
// Run from the rules checkout with SDK 11.0.100. See ../desktop11.md.
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using static System.IO.Path;

const string version = "11.0.100-rc.1.26425.128", runtime = "11.0.0-rc.1.26425.128";
const string commit = "ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f";
const string integrity = "w+7RZIdK3FJMNjRfdLDYZVIPRCeMHkKdrqW1S5TTi7jzhrddrraJoNa/heoH95WciZnrxeHpXywWZQVGiYI8Lw==";
const string src = "src/Microsoft.DotNet.Wpf/src/";
var full = args.Length == 5 && args[4] == "--runtime";
var entry = full ? "driver/Runtime.proj" : src + "PresentationFramework/PresentationFramework.csproj";
const string vc = "MSBuild/Microsoft/VC/v180";
const string bin = "MSBuild/Current/Bin";
const string native = src + "DirectWriteForwarder/DirectWriteForwarder.vcxproj";
var repo = Directory.GetCurrentDirectory();
if (!full && args.Length != 4)
    throw new ArgumentException("Expected NEW_DIR VS_ROOT BAZELISK WIN_WINDOWSBASE_JSON [--runtime]");
var work = GetFullPath(args[0]);
var vs = GetFullPath(args[1]);
var bazel = GetFullPath(args[2]);
var root = Combine(work, "w");
var feed = Combine(work, "feed");
var rc = Combine(work, "rc");
var sdk = Combine(rc, "sdk", version);
var sync = Combine(work, "sync-bin/ProjectSync.dll");
var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
if (string.IsNullOrWhiteSpace(dotnetRoot))
    throw new ArgumentException("Set DOTNET_ROOT to the 11.0.100 SDK root");
var dotnet = Combine(GetFullPath(dotnetRoot), "dotnet.exe");
if (Directory.Exists(work))
    throw new IOException("Use a fresh directory");
Directory.CreateDirectory(work);
string SystemTool(string relative, string fallback)
{
    var candidate = Combine(Environment.SystemDirectory, relative);
    return File.Exists(candidate) ? candidate : fallback;
}
void Run(string cwd, string file, IReadOnlyDictionary<string, string?>? env, params string[] arguments)
{
    Console.WriteLine($"> {GetFileName(file)} {string.Join(' ', arguments)}");
    var start = new ProcessStartInfo(file) { WorkingDirectory = cwd, UseShellExecute = false };
    foreach (var arg in arguments) start.ArgumentList.Add(arg);
    if (env is not null)
    {
        foreach (var (key, value) in env)
        {
            if (value is null) start.Environment.Remove(key);
            else start.Environment[key] = value;
        }
    }
    using var child = Process.Start(start)!;
    child.WaitForExit();
    if (child.ExitCode != 0) throw new Exception($"{file} exited {child.ExitCode}");
}
void Copy(string from, string to, bool replace = false)
{
    Directory.CreateDirectory(GetDirectoryName(to)!);
    File.Copy(from, to, replace);
}
void Tree(string from, string to, bool replace, params string[] dirs)
{
    foreach (var dir in dirs)
    {
        foreach (var file in Directory.EnumerateFiles(Combine(from, dir), "*", SearchOption.AllDirectories))
        {
            if (GetFileName(file).Equals("vctip.exe", StringComparison.OrdinalIgnoreCase)) continue;
            Copy(file, Combine(to, GetRelativePath(from, file)), replace);
        }
    }
}
bool EscapesRoot(string relative) =>
    IsPathRooted(relative) || relative == ".." ||
    relative.StartsWith(".." + DirectorySeparatorChar, StringComparison.Ordinal) ||
    relative.StartsWith("../", StringComparison.Ordinal);
void Fetch(string file, string url, string expected)
{
    Run(work, SystemTool("curl.exe", "curl.exe"), null, "-fsSL", "--retry", "3", url, "-o", file);
    using var stream = File.OpenRead(Combine(work, file));
    var digest = expected.Length == 64 ? Convert.ToHexStringLower(SHA256.HashData(stream)) : Convert.ToBase64String(SHA512.HashData(stream));
    if (digest != expected) throw new InvalidDataException("Archive mismatch: " + file);
}
void Extract(string file, string destination, params string[] options)
{
    Directory.CreateDirectory(destination);
    if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && options.Length == 0)
    {
        ZipFile.ExtractToDirectory(Combine(work, file), destination, overwriteFiles: false);
        return;
    }
    Run(work, SystemTool("tar.exe", "tar.exe"), null, ["-xf", file, "-C", destination, .. options]);
}
Dictionary<string, string?> IsolatedEnv(string prefix)
{
    var home = Combine(work, prefix, "home");
    var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
        ["NUGET_PACKAGES"] = Combine(work, prefix, "NUGET_PACKAGES"),
        ["NUGET_HTTP_CACHE_PATH"] = Combine(work, prefix, "NUGET_HTTP_CACHE_PATH"),
        ["NUGET_PLUGINS_CACHE_PATH"] = Combine(work, prefix, "NUGET_PLUGINS_CACHE_PATH"),
        ["DOTNET_CLI_HOME"] = home,
        ["HOME"] = home,
        ["USERPROFILE"] = home,
        ["APPDATA"] = Combine(home, "AppData", "Roaming"),
        ["LOCALAPPDATA"] = Combine(home, "AppData", "Local"),
        ["PROGRAMFILES"] = Combine(home, "ProgramFiles"),
        ["PROGRAMFILES(X86)"] = Combine(home, "ProgramFilesX86"),
    };
    foreach (var dir in env.Values) Directory.CreateDirectory(dir!);
    return env;
}
// Pin the compiler independently of both the installed VS default and the
// redistributable. Only this private layout is used by the graph and Tracker.
const string msvcVersion = "14.51.36231";
const string redistVersion = "14.52.37025";
const string compiler = "VC/Tools/MSVC/" + msvcVersion + "/";
const string markerFile = "VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt";
var stagedVs = Combine(feed, "vs");
Tree(vs, stagedVs, false, "VC/Auxiliary/Build", compiler + "bin/Hostx64/x64", compiler + "include",
    compiler + "lib/x64", compiler + "atlmfc/include", compiler + "atlmfc/lib/x64", compiler + "crt/src");
foreach (var (file, expected) in new[] { ("cl.exe", "19.51.36260.0"), ("c2.dll", "19.51.36260.0"), ("link.exe", "14.51.36260.0") })
{
    var path = Combine(stagedVs, compiler, "bin/Hostx64/x64", file);
    var actual = FileVersionInfo.GetVersionInfo(path).FileVersion;
    if (actual != expected)
        throw new InvalidDataException($"Expected MSVC {msvcVersion} {file} build {expected}, found {actual} at {path}");
    Console.WriteLine($"MSVC {msvcVersion} {file} {actual}");
}
File.WriteAllText(Combine(stagedVs, markerFile), msvcVersion);

JsonNode Read(string path) => JsonNode.Parse(File.ReadAllText(path))!;
var mapping = Read("tests/graph_build/upstream/wpf/native.json");
var defaultInputs = mapping["defaultInputs"]!.AsArray();
mapping.AsObject().Remove("defaultInputs");
foreach (var (_, document) in mapping["projectDefaults"]!["documents"]!.AsObject())
    document!["inputs"] ??= defaultInputs.DeepClone();
var defaults = mapping["projectDefaults"]!;
defaults["properties"]!["VCToolsVersion"] = msvcVersion;
defaults["properties"]!["VCToolsRedistVersion"] = redistVersion;
var managed = Read(args[3])["projectDefaults"]!;
var docs = defaults["documents"]!.AsObject();
foreach (var pair in managed["documents"]!.AsObject()) docs.Add(pair.Key, pair.Value!.DeepClone());
foreach (var key in new[] { "RunRefApiCompat", "RunNetFrameworkApiCompat" })
    defaults["properties"]![key] = managed["properties"]![key]!.DeepClone();
defaults["evaluationItems"] = managed["evaluationItems"]!.DeepClone();
foreach (var item in managed["evaluationItems"]!.AsArray())
    mapping["projects"]![native]!["evaluationItems"]!.AsArray().Add(item!.DeepClone());

Environment.SetEnvironmentVariable("MSBuildEnableWorkloadResolver", "false");
Environment.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1");
Environment.SetEnvironmentVariable("DOTNET_CLI_USE_MSBUILD_SERVER", "false");
Environment.SetEnvironmentVariable("DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE", "true");
// Build ProjectSync into work so the live checkout's obj/project.assets.json is never rewritten.
Run(repo, dotnet, IsolatedEnv("tools"), "build", "tools/ProjectSync", "-c", "Release",
    "-o", GetDirectoryName(sync)!, "-p:BaseIntermediateOutputPath=" + Combine(work, "sync-obj") + "\\");
Fetch("source.tar.gz", "https://codeload.github.com/dotnet/wpf/tar.gz/" + commit,
    "e4bcf934c9ae30d7c268c3bed947519a80bf967712d483f26d85020d19a26781");
Extract("source.tar.gz", root, "--strip-components", "1");
if (full)
{
    var path = Combine(work, "runtime.json");
    File.WriteAllText(path, mapping.ToJsonString());
    Run(repo, dotnet, IsolatedEnv("tools"), "run", "--file", "tests/graph_build/upstream/wpf/Runtime.cs", "--", root, path, commit);
    mapping = Read(path);
}
Fetch($"dotnet-sdk-{version}-win-x64.zip", $"https://builds.dotnet.microsoft.com/dotnet/Sdk/{version}/dotnet-sdk-{version}-win-x64.zip", integrity);
Extract($"dotnet-sdk-{version}-win-x64.zip", rc);
Fetch("perl.zip", "https://github.com/StrawberryPerl/Perl-Dist-Strawberry/releases/download/SP_5380_5361/strawberry-perl-5.38.0.1-64bit-portable.zip",
    "ca6402a466939d5d658cc0d09a20dc59635ae68f6903a92a747a802539e40908");
Extract("perl.zip", Combine(work, "perl"));
Tree(Combine(work, "perl"), Combine(feed, "perl"), false, "perl/bin", "perl/lib");
Environment.SetEnvironmentVariable("DOTNET_ROOT", rc);
Environment.SetEnvironmentVariable("PATH", rc + ";" + Environment.GetEnvironmentVariable("PATH"));
var perl = GetFullPath(Combine(work, "perl", "perl", "bin", "perl.exe"));
var pbt = Combine(work, "p");
Extract("source.tar.gz", pbt, "--strip-components", "1");
var taskEnv = IsolatedEnv("tasks");
foreach (var target in new[] { "Restore", "Publish" })
    Run(pbt, Combine(rc, "dotnet.exe"), taskEnv, "msbuild", src + "PresentationBuildTasks/PresentationBuildTasks.csproj",
        "-t:" + target, "-p:Configuration=Release", "-p:TargetFrameworks=net472", "-p:TargetFramework=net472",
        "-p:Platform=AnyCPU", "-p:RunRefApiCompat=false", "-p:RunNetFrameworkApiCompat=false",
        "-p:CopyTransitiveReferences=true", "-p:BuildWithNetFrameworkHostedCompiler=false",
        "-p:RestoreConfigFile=" + Combine(pbt, "NuGet.config"), "-p:RestorePackagesPath=" + taskEnv["NUGET_PACKAGES"],
        "-p:RestoreFallbackFolders=", "-p:RestoreAdditionalProjectFallbackFolders=",
        "-p:NuGetAudit=false", "-p:UseSharedCompilation=false",
        "-p:PerlCommand=" + perl, "-p:PublishDir=" + Combine(feed, "pbt") + "\\");

// The native project's generated helper has its own lock. Its Source Link
// references are visible to Sync but do not belong to the helper's restore.
var lockEnv = IsolatedEnv("locks");
var extra = Directory.CreateDirectory(Combine(work, "extra")).FullName;
foreach (var file in new[] { "NuGet.config", "global.json" }) Copy(Combine(root, file), Combine(extra, file));
File.WriteAllText(Combine(extra, "SourceLink.csproj"), """
    <Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
      <ItemGroup>
        <PackageReference Include="Microsoft.SourceLink.GitHub" Version="8.0.0-beta.23409.2" PrivateAssets="all" />
        <PackageReference Include="Microsoft.SourceLink.AzureRepos.Git" Version="8.0.0-beta.23409.2" PrivateAssets="all" />
      </ItemGroup>
    </Project>
    """);
Run(extra, dotnet, lockEnv, sync, "nuget-update", extra, rc, "SourceLink.csproj", "--sdk-version", version, "--distdir", feed);
var lockMapping = defaults.DeepClone();
lockMapping["properties"]!["PerlCommand"] = perl;
lockMapping["properties"]!["Platform"] = "x64";
var locks = Combine(work, "locks.json");
File.WriteAllText(locks, new JsonObject { ["projectDefaults"] = lockMapping, ["cppCliHelpers"] = mapping["cppCliHelpers"]!.DeepClone() }.ToJsonString());
lockEnv["VCTargetsPath"] = GetFullPath(Combine(vs, vc)) + "\\";
Run(root, dotnet, lockEnv, sync, "nuget-update", root, rc, entry, "--sdk-version", version, "--mappings", locks, "--distdir", feed);

Tree(vs, Combine(feed, "vc"), false, vc);
var kits = Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits/10");
const string kit = "10.0.26100.0";
Tree(kits, Combine(feed, "windows"), false, "DesignTime", "Include/" + kit, "Lib/" + kit, "bin/" + kit + "/x64", "UnionMetadata/" + kit, "References/" + kit);
const string redist = "VC/Redist/MSVC/" + redistVersion + "/x64/Microsoft.VC145.CRT/vcruntime140.dll";
const string d3d = "Redist/D3D/x64/D3DCompiler_47.dll";
if (full)
{
    Copy(Combine(vs, redist), Combine(stagedVs, redist));
    Copy(Combine(kits, d3d), Combine(feed, "windows", d3d));
}
Tree(kits, Combine(feed, "crt"), false, "DesignTime", "Include/" + kit + "/ucrt", "Lib/" + kit + "/ucrt/x64");
Copy(Combine(sdk, "Microsoft.Build.Tasks.Core.dll"), Combine(feed, "factory/Microsoft.Build.Tasks.Core.dll"));
Tree(Combine(rc, "packs/Microsoft.NETCore.App.Host.win-x64", runtime, "runtimes/win-x64/native"), Combine(feed, "ijw"), false, ".");

// Preserve VS-relative resolver paths, including dependencies outside Bin.
var host = Combine(feed, "host");
const string ide = "Common7/IDE/";
const string nuget = ide + "CommonExtensions/Microsoft/NuGet";
Tree(vs, host, false, bin, nuget, ide + "PublicAssemblies", ide + "PrivateAssemblies");
foreach (var dir in new[] { "Microsoft.Common.targets", "Imports" })
    if (Directory.Exists(Combine(vs, "MSBuild/Current", dir))) Tree(vs, host, false, "MSBuild/Current/" + dir);
const string common = "MSBuild/Current/Microsoft.Common.props";
Copy(Combine(vs, common), Combine(host, common));
foreach (var name in new[] { "Microsoft.Xaml.targets", "Microsoft.ServiceModel.targets", "Microsoft.WorkflowBuildExtensions.targets" })
    Copy(Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET/Framework/v4.0.30319", name),
        Combine(host, "MSBuild/Framework", name));
var amd64 = Combine(host, bin, "amd64");
void Dependency(string directory, string href)
{
    var dest = GetFullPath(Combine(directory, href));
    var relative = GetRelativePath(host, dest);
    if (EscapesRoot(relative) || File.Exists(dest)) return;
    var source = Combine(vs, relative);
    if (File.Exists(source)) Copy(source, dest);
}
foreach (var manifest in Directory.GetFiles(Combine(host, bin, "SdkResolvers"), "*.xml", SearchOption.AllDirectories))
    foreach (var path in XDocument.Load(manifest).Descendants().Where(x => x.Name.LocalName == "Path"))
    {
        var value = path.Value.Trim();
        if (value.Length == 0) continue;
        var file = GetFullPath(Combine(GetDirectoryName(manifest)!, value));
        var dir = GetRelativePath(host, GetDirectoryName(file)!);
        if (!EscapesRoot(dir) && dir != "." && !File.Exists(file) && File.Exists(Combine(vs, GetRelativePath(host, file))))
            Tree(vs, host, true, dir);
    }
var config = XDocument.Load(Combine(amd64, "MSBuild.exe.config"));
foreach (var code in config.Descendants().Where(x => x.Name.LocalName == "codeBase"))
    Dependency(amd64, code.Attribute("href")!.Value);
Copy(Combine(vs, nuget, "System.Memory.dll"), Combine(amd64, "System.Memory.dll"), true);
const string releases = "Microsoft.Deployment.DotNet.Releases";
var releasesDll = Combine(amd64, releases + ".dll");
Copy(Combine(sdk, "Sdks/Microsoft.NET.Sdk/tools/net472", releases + ".dll"), releasesDll, true);
var releasesVersion = System.Reflection.AssemblyName.GetAssemblyName(releasesDll).Version!.ToString();
Run(host, SystemTool("WindowsPowerShell/v1.0/powershell.exe", "powershell.exe"), null,
    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Combine(repo, "tools/DesktopGraphHost/build.ps1"), "-Layout", host);
var hostConfig = Combine(amd64, "DesktopGraphHost.exe.config");
var binding = config.Descendants().First(x => x.Name.LocalName == "assemblyBinding");
XNamespace ns = binding.Name.Namespace;
foreach (var existing in binding.Elements(ns + "dependentAssembly")
    .Where(e => string.Equals((string?)e.Element(ns + "assemblyIdentity")?.Attribute("name"), releases, StringComparison.OrdinalIgnoreCase)).ToArray())
    existing.Remove();
binding.AddFirst(new XElement(ns + "dependentAssembly",
    new XElement(ns + "assemblyIdentity", new XAttribute("name", releases), new XAttribute("publicKeyToken", "31bf3856ad364e35"), new XAttribute("culture", "neutral")),
    new XElement(ns + "bindingRedirect", new XAttribute("oldVersion", "0.0.0.0-" + releasesVersion), new XAttribute("newVersion", releasesVersion)),
    new XElement(ns + "codeBase", new XAttribute("version", releasesVersion), new XAttribute("href", releases + ".dll"))));
config.Save(hostConfig);

// native.json pins .graph-tools/0/ (vc) and .graph-tools/1/ (windows) by position.
(string Name, string Property, string Entry)[] tools = [
    ("vc", "VCTargetsPath", vc + "/Microsoft.Cpp.Default.props"),
    ("windows", "WindowsSdkDir", "DesignTime/CommonConfiguration/Neutral/ucrt.props"),
    ("crt", "UniversalCRTSdkDir", "DesignTime/CommonConfiguration/Neutral/ucrt.props"),
    ("vs", "VSInstallDir", markerFile),
    ("perl", "PerlCommand", "perl/bin/perl.exe"),
    ("factory", "TaskFactoryAssemblyToUse", "Microsoft.Build.Tasks.Core.dll"),
    ("host", "DesktopGraphHost", bin + "/amd64/DesktopGraphHost.exe"),
    ("pbt", "PbtDir", "PresentationBuildTasks.dll"),
    ("ijw", "IjwHostSourcePath", "ijwhost.dll")
];
if (tools[0].Name != "vc" || tools[1].Name != "windows")
    throw new InvalidOperationException("native.json expects vc at index 0 and windows at index 1");
if (full) tools = [.. tools, ("windows10", "Windows10SdkPath", tools.Single(t => t.Name == "windows").Entry)];
string Layout(string name) => name == "windows10" ? "windows" : name;
var packages = new[] { root, extra }.SelectMany(path => Read(Combine(path, "nuget.lock.json"))["packages"]!.AsArray())
    .Select(item => new {
        Id = (string)item!["id"]!, Version = (string)item["version"]!, Hash = (string)item["sha256"]!,
        Content = (string)item["archiveSha512"]!, Runfile = $"{item["id"]}.{item["version"]}.nupkg".ToLowerInvariant()
    }).DistinctBy(p => p.Runfile).ToArray();
var inputs = Combine(work, "inputs.json");
File.WriteAllText(inputs, JsonSerializer.Serialize(new {
    Inputs = Array.Empty<string>(), PackageLock = "//:packages",
    Packages = packages.Select(p => new { p.Id, p.Version, p.Runfile, Archive = true }),
    Bindings = tools.Select(t => new { Label = "//:" + t.Name, t.Property, Runfiles = new[] { Layout(t.Name) }, t.Entry, Closure = true })
}));
File.WriteAllText(Combine(root, "map.json"), mapping.ToJsonString());
Run(root, dotnet, IsolatedEnv("sync"), sync, root, sdk, entry, "--package-build", "--inputs", inputs, "--runfiles", feed, "--mappings", "map.json");
var projects = Read(Combine(root, "graph.generated.json"))["Projects"]!.AsObject();
if (projects.Count != (full ? 91 : 27) || !projects.ContainsKey(native))
    throw new Exception($"Unexpected graph with {projects.Count} projects");

// Move the very same closures that Sync checked into the workspace.
Directory.Move(feed, Combine(root, "inputs"));
File.WriteAllText(Combine(root, "MODULE.bazel"), $"""
    module(name="wpf_graph")
    bazel_dep(name="rules_msbuild",version="0.0.0")
    local_path_override(module_name="rules_msbuild",path="{repo.Replace('\\','/')}")
    dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")
    dotnet.sdk(name="dotnet",version="{version}",platforms=["win-x64"])
    use_repo(dotnet,"dotnet")
    register_toolchains("@dotnet//:all")
    """);
using (var build = File.CreateText(Combine(root, "BUILD.bazel")))
{
    if (full)
        build.WriteLine("""load("@rules_msbuild//tests/desktop/packs:defs.bzl","wpf_pack_targets")""");
    build.WriteLine("""
        load("@rules_msbuild//msbuild:defs.bzl","msbuild_tool","msbuild_file_binding","msbuild_layout","msbuild_nuget_package")
        load("@rules_msbuild//msbuild:nuget.bzl","nuget_inventory")
        load(":graph.generated.bzl","app_graph")
        """);
    foreach (var (i, p) in packages.Index())
        build.WriteLine($"""msbuild_nuget_package(name="pkg{i}",package_id="{p.Id}",version="{p.Version}",archive="inputs/{p.Runfile}",archive_sha256="{p.Hash}",content_hash="{p.Content}")""");
    build.WriteLine($"""nuget_inventory(name="packages",packages={JsonSerializer.Serialize(packages.Select((_, i) => ":pkg" + i))})""");
    foreach (var (name, _, marker) in tools)
    {
        if (name != Layout(name)) continue;
        var prefix = $"inputs/{name}/";
        build.WriteLine($$"""msbuild_layout(name="{{name}}_files",paths={p:p[{{prefix.Length}}:] for p in glob(["{{prefix}}**"])})""");
        build.WriteLine($"""msbuild_tool(name="{name}_tool",layout=":{name}_files",entry_point="{marker}")""");
    }
    foreach (var (name, property, _) in tools)
        build.WriteLine($"""msbuild_file_binding(name="{name}",tool=":{Layout(name)}_tool",property_name="{property}")""");
    build.WriteLine("""app_graph(name="graph",partitions=None,retain_intermediates=True)""");
    if (full)
        build.WriteLine("""
            wpf_pack_targets(name="wpf",graph=":graph")
            alias(name="wpf_packages",actual=":packages",visibility=["//visibility:public"])
            """);
}
Environment.SetEnvironmentVariable("USE_BAZEL_VERSION", File.ReadAllText(".bazelversion").Trim());
Environment.SetEnvironmentVariable("BAZEL_VC", Combine(vs, "VC"));
var output = Combine(work, "o");
Run(root, bazel, null, "--ignore_all_rc_files", "--batch", "--output_user_root=" + Combine(work, "b"), "--output_base=" + output,
    "build", "//:graph", "--distdir=" + work, "--jobs=2", "--output_groups=+workspace,+diagnostics,+intermediates", "--action_env=RULES_MSBUILD_GRAPH_SINGLE_NODE=1",
    "--execution_log_json_file=" + Combine(work, "execution.json"), "--noshow_progress", "--symlink_prefix=/");
var result = Directory.GetDirectories(Combine(output, "execroot/_main/bazel-out"), "*")
    .Select(path => Combine(path, "bin/graph.graph")).Single(path => File.Exists(Combine(path, "report.json")));
var expectedIjw = SHA256.HashData(File.ReadAllBytes(Combine(root, "inputs/ijw/ijwhost.dll")));
foreach (var owner in full ? new[] { "DirectWriteForwarder", "System.Printing" } : new[] { "DirectWriteForwarder" })
{
    var ijwCopy = Combine(result, "workspace/artifacts/bin", owner, "x64/Release/net11.0/Ijwhost.dll");
    if (!SHA256.HashData(File.ReadAllBytes(ijwCopy)).SequenceEqual(expectedIjw))
        throw new InvalidDataException("Ijwhost differs from declared input: " + owner);
}
string[] products = ["DirectWriteForwarder", "PresentationCore", "PresentationFramework"];
if (full) products = [.. products, "System.Printing", "wpfgfx", "PenImc", "PresentationNative", "D3DCompiler", "VCRuntime"];
foreach (var name in products)
{
    var dll = name switch
    {
        "wpfgfx" or "PenImc" or "PresentationNative" => name + "_cor3",
        "D3DCompiler" => "D3DCompiler_47_cor3",
        "VCRuntime" => "vcruntime140_cor3",
        _ => name
    };
    var file = Directory.GetFiles(Combine(result, "workspace/artifacts/bin", name, "x64/Release"), dll + ".dll", SearchOption.AllDirectories).Single();
    var hash = SHA256.HashData(File.ReadAllBytes(file));
    Console.WriteLine($"{file} {Convert.ToHexString(hash)}");
    if (name is "VCRuntime" or "D3DCompiler")
    {
        var input = name == "VCRuntime" ? Combine(root, "inputs/vs", redist) : Combine(root, "inputs/windows", d3d);
        if (!hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(input))))
            throw new InvalidDataException("Redist differs from declared input: " + name);
    }
    if (name == "PresentationNative")
    {
        const string transport = "runtime.win-x64.microsoft.dotnet.wpf.dnceng.11.0.0-preview.2.26270.1.nupkg";
        using var archive = ZipFile.OpenRead(Combine(root, "inputs", transport));
        var files = archive.Entries.Where(e => e.FullName.StartsWith("runtimes/win-x64/native/")).ToArray();
        using var copy = files.Single(e => e.Name.Equals(dll + ".dll", StringComparison.OrdinalIgnoreCase)).Open();
        if (!hash.SequenceEqual(SHA256.HashData(copy)) || !files.Any(e => e.Name.Equals("bilinearspan.lib", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("WPF transport mismatch");
    }
}
Console.WriteLine($"Verified {projects.Count} projects, {packages.Length} packages, {tools.Length} tool bindings");
