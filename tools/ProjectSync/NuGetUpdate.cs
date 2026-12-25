using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

// NuGet resolves in an owned workspace. Builds consume only the resulting locks.
internal static class NuGetUpdate
{
    internal static async Task Run(string[] args, Action<string, string, NuGetArchive[], Dictionary<string, string>>? prepare = null)
    {
        if (args.Length < 3)
        {
            throw new ArgumentException("nuget-update <workspace> <sdk-root> <project>... [--output nuget.lock.json] [--configuration Release] [--check]");
        }
        var source = WorkspaceView.PhysicalPath(args[0]);
        // Init passes its selected SDK view. Keep MSBuild imports under the same root
        // that the graph callback uses to distinguish SDK files from workspace inputs.
        var sdk = prepare is null ? WorkspaceView.PhysicalPath(args[1]) : args[1];
        var projects = new List<string>();
        var output = "nuget.lock.json";
        var configuration = "Release";
        string? sdkVersion = null;
        string? mappingPath = null;
        string? httpCache = null;
        string? distdir = null;
        var persistentHttpCache = true;
        var framework = "";
        var check = false;
        for (var i = 2; i < args.Length; i++)
        {
            if (args[i] == "--no-http-cache")
            {
                persistentHttpCache = false;
            }
            else if (args[i] == "--check")
            {
                check = true;
            }
            else if (args[i] is "--output" or "--configuration" or "--sdk-version" or "--mappings" or "--framework" or "--http-cache" or "--distdir")
            {
                var option = args[i];
                if (++i == args.Length)
                {
                    throw new ArgumentException(option + " requires a value");
                }
                if (option == "--output")
                {
                    output = WorkspaceView.Safe(args[i]);
                }
                else if (option == "--sdk-version")
                {
                    sdkVersion = WorkspaceView.Safe(args[i]);
                }
                else if (option == "--mappings")
                {
                    mappingPath = args[i];
                }
                else if (option == "--distdir")
                {
                    distdir = Path.GetFullPath(args[i]);
                }
                else if (option == "--http-cache")
                {
                    httpCache = Path.GetFullPath(args[i]);
                }
                else if (option == "--framework")
                {
                    framework = args[i];
                }
                else
                {
                    configuration = args[i];
                }
            }
            else if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException("Unknown NuGet update option: " + args[i]);
            }
            else
            {
                projects.Add(WorkspaceView.Safe(args[i]));
            }
        }
        if (projects.Count == 0 || configuration.Length == 0 || new[] { configuration, framework }.Any(value => value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '_' and not '-')))
        {
            throw new ArgumentException("NuGet update requires entry projects and a simple configuration name");
        }
        var version = sdkVersion ?? Directory.GetDirectories(Path.Combine(sdk, "sdk")).Select(Path.GetFileName).Single();
        var engine = Path.Combine(sdk, "sdk", version!);
        if (!Directory.Exists(engine))
        {
            throw new InvalidDataException("Selected SDK version is missing: " + version);
        }
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) => File.Exists(Path.Combine(engine, name.Name + ".dll"))
            ? context.LoadFromAssemblyPath(Path.Combine(engine, name.Name + ".dll")) : null;
        var mappings = new GraphMappings(mappingPath is null ? null : Path.GetFullPath(mappingPath, source));
        var properties = new Dictionary<string, string>(mappings.Properties, StringComparer.OrdinalIgnoreCase) { ["Configuration"] = configuration };
        if (framework.Length != 0)
        {
            properties["TargetFramework"] = framework;
        }
        GraphEntryProperties.Validate(projects, mappings.EntryProperties, []);
        GraphSolutions.Validate(source, projects, properties.Keys.Concat(mappings.EntryProperties.Values.SelectMany(values => values.Keys)));
        // Resolution must not override the updater's feeds, isolation or lock policy.
        GraphEntryProperties.Validate(projects, projects.Distinct().ToDictionary(entry => entry, _ => properties
            .Where(pair => !pair.Key.Equals("RestoreUseStaticGraphEvaluation", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)), []);
        var destination = Path.Combine(source, output);
        if (File.Exists(destination))
        {
            using var existing = JsonDocument.Parse(File.ReadAllText(destination));
            if (existing.RootElement.GetProperty("generatedBy").GetString() != "RulesMSBuild.NuGetUpdate")
            {
                throw new InvalidDataException("Refusing to overwrite an authored NuGet manifest");
            }
        }
        var scratch = WorkspaceView.PhysicalPath(Directory.CreateTempSubdirectory("nuget-update-").FullName);
        try
        {
            // Owned acquisition responses persist across update/check. Package
            // extraction and all source/configuration writes remain private;
            // native NuGet verifies cached responses before locks are published.
            if (!persistentHttpCache && httpCache is not null)
            {
                throw new ArgumentException("Choose --http-cache or --no-http-cache");
            }
            httpCache ??= persistentHttpCache
                ? DefaultHttpCache()
                : Path.Combine(scratch, "http");
            Directory.CreateDirectory(httpCache);
            var workspace = Path.Combine(scratch, "workspace");
            Directory.CreateDirectory(workspace);
            var originals = new Dictionary<string, string>(StringComparer.Ordinal);
            Copy(source, workspace, originals);
            NuGetConfigs.RequireRoot(workspace);
            var seeds = NuGetLocks.SeedSharedDirectories(workspace);
            var packageRoot = Path.Combine(scratch, "packages");
            var locks = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var lockOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var project in projects.Distinct())
            {
                await Restore(sdk, workspace, packageRoot, project, GraphEntryProperties.For(project, properties, mappings.EntryProperties),
                    scratch, engine, httpCache, cppRestore: mappings.CppCliHelpers.Count != 0);
                var metadata = NuGetRestoreMetadata.Read(workspace);
                CaptureLocks(workspace, metadata, locks, lockOwners);
                NuGetConfigs.Capture(workspace, metadata, source, Path.Combine(scratch, "home"), originals);
            }
            // Unselected siblings have no published lock. Remove only our placeholders
            // before default SDK globs can capture them as graph inputs.
            foreach (var seed in seeds)
            {
                if (!lockOwners.ContainsKey(RelativePathComponents.LogicalRelative(workspace, seed)))
                {
                    File.Delete(seed);
                }
            }
            foreach (var (name, value) in PrivateProfile(scratch))
            {
                Environment.SetEnvironmentVariable(name, value);
            }
            Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(engine, "MSBuild.dll"));
            Environment.SetEnvironmentVariable("MSBuildSDKsPath", Path.Combine(engine, "Sdks"));
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", Path.Combine(sdk, "dotnet"));
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", packageRoot);
            Environment.SetEnvironmentVariable("NUGET_HTTP_CACHE_PATH", httpCache);
            Environment.SetEnvironmentVariable("MSBuildEnableWorkloadResolver", "false");
            var finalMetadata = NuGetRestoreMetadata.Read(workspace);
            var restored = finalMetadata.Select(metadata => WorkspaceView.Safe(
                Path.GetRelativePath(workspace, metadata.ProjectPath).Replace('\\', '/'))).ToHashSet(StringComparer.Ordinal);
            string[] missing;
            Dictionary<string, Dictionary<string, string>> helperProperties;
            try
            {
                var defaults = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase)
                {
                    ["NETCoreSdkBundledVersionsProps"] = Path.Combine(engine, "Microsoft.NETCoreSdk.BundledVersions.props")
                };
                (missing, helperProperties) = NuGetGraph.Evaluate(workspace, projects.Distinct(), defaults, mappings, restored);
            }
            catch (Exception error)
            {
                throw new InvalidDataException("NuGet graph evaluation failed; existing locks were left unchanged: " + error.Message, error);
            }
            if (locks.Count == 0)
            {
                throw new InvalidDataException("Restore produced no project lockfiles");
            }
            if (missing.Length != 0)
            {
                throw new InvalidDataException("NuGet Restore skipped graph projects; existing locks were left unchanged: " +
                    string.Join(", ", missing));
            }
            if (mappings.CppCliHelpers.Count != 0)
            {
                var helperLocks = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (native, helper) in mappings.CppCliHelpers)
                {
                    var stable = CppCliHelper.LockPath(native);
                    var generated = Path.Combine(workspace, helper.Project);
                    if (File.Exists(generated) || File.Exists(NuGetLocks.ForProject(generated)) || lockOwners.ContainsKey(stable))
                    {
                        throw new InvalidDataException("Conflicting C++/CLI helper outputs: " + native);
                    }

                    if (check)
                    {
                        helper.StageLock(workspace, native);
                    }
                    await Restore(sdk, workspace, packageRoot, native, helperProperties[native], scratch, engine, httpCache, helper, locked: check);
                    helperLocks.Add(helper.Project, stable);
                }
                finalMetadata = NuGetRestoreMetadata.Read(workspace);
                foreach (var helper in mappings.CppCliHelpers.Values)
                {
                    helper.Verify(workspace, finalMetadata);
                }

                CaptureLocks(workspace, finalMetadata, locks, lockOwners, helperLocks);
                foreach (var stable in helperLocks.Values)
                {
                    File.WriteAllText(Path.Combine(workspace, stable), locks[stable]);
                }
            }
            var packages = await NuGetArchives.Read(packageRoot);
            var manifest = JsonSerializer.Serialize(new
            {
                generatedBy = "RulesMSBuild.NuGetUpdate",
                version = 1,
                sdkVersion = version,
                projects = projects.Distinct().Order(StringComparer.Ordinal).ToArray(),
                configuration,
                // Record authored configuration intent, including the build-only framework.
                properties,
                entryProperties = mappings.EntryProperties,
                configDigests = NuGetConfigs.Capture(workspace, finalMetadata, source, Path.Combine(scratch, "home"), originals),
                lockFiles = locks.Keys.ToArray(),
                packages,
            }, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n";
            var products = locks.ToDictionary(pair => Path.Combine(source, pair.Key), pair => pair.Value, StringComparer.Ordinal);
            if (!products.TryAdd(destination, manifest))
            {
                throw new InvalidDataException("NuGet manifest overlaps a project lockfile");
            }
            prepare?.Invoke(workspace, packageRoot, packages, products);
            foreach (var (path, digest) in originals)
            {
                if (!File.Exists(path) || Digest(path) != digest)
                {
                    throw new InvalidDataException("Input changed during NuGet update: " + Path.GetRelativePath(source, path));
                }
            }
            if (check)
            {
                if (products.Any(pair => !File.Exists(pair.Key) || File.ReadAllText(pair.Key) != pair.Value))
                {
                    throw new InvalidDataException("NuGet locks are stale; run the update target");
                }
            }
            else
            {
                Publish(products);
            }
            if (distdir is not null)
            {
                NuGetArchives.Export(packageRoot, packages, distdir);
            }
            Console.WriteLine($"NuGet locks: {packages.Length} archives, {locks.Count} projects; {(check ? "current" : "updated")}");
        }
        finally
        {
            Directory.Delete(scratch, true);
        }
    }

    private static string DefaultHttpCache()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathRooted(root))
        {
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify), ".cache");
        }
        if (!Path.IsPathRooted(root))
        {
            throw new InvalidDataException("A persistent NuGet cache requires an absolute user cache directory; supply --http-cache or --no-http-cache");
        }
        return Path.Combine(root, "rules-msbuild", "nuget-http");
    }

    private static Dictionary<string, string> PrivateProfile(string scratch)
    {
        var home = Path.Combine(scratch, "home");
        var environment = new Dictionary<string, string>
        {
            ["HOME"] = home,
            ["DOTNET_CLI_HOME"] = home
        };
        // NuGet reads the Windows roaming profile independently of HOME.
        if (OperatingSystem.IsWindows())
        {
            // NuGet probes ProgramFiles(x86) first for machine-wide settings.
            environment["PROGRAMFILES(X86)"] = Path.Combine(home, "ProgramFilesX86");
            environment["PROGRAMFILES"] = Path.Combine(home, "ProgramFiles");
            environment["USERPROFILE"] = home;
            environment["APPDATA"] = Path.Combine(home, "AppData", "Roaming");
            environment["LOCALAPPDATA"] = Path.Combine(home, "AppData", "Local");
        }
        foreach (var directory in environment.Values)
        {
            Directory.CreateDirectory(directory);
        }
        return environment;
    }

    private static async Task Restore(string sdk, string workspace, string packages, string project, Dictionary<string, string> properties,
        string scratch, string engine, string httpCache, CppCliHelper? helper = null, bool locked = false, bool cppRestore = false)
    {
        if (!File.Exists(Path.Combine(workspace, project)))
        {
            throw new InvalidDataException("Missing entry project: " + project);
        }
        var start = new ProcessStartInfo(Path.Combine(sdk, "dotnet")) { WorkingDirectory = workspace, UseShellExecute = false };
        if (cppRestore || helper is not null)
        {
            start.Environment[CppHelperBinding.RestorePhase] = "true";
        }
        string[] command = helper is not null
            ? ["msbuild", project, "-t:" + CppHelperBinding.Target(project, helper.Project), GraphEntryProperties.Argument("RestorePackagesPath", packages), "-p:RestoreForce=true"]
            : ["restore", project, "--packages", packages, "--force-evaluate"];
        foreach (var argument in command.Concat([
            "-p:RestorePackagesWithLockFile=true", locked ? "-p:RestoreLockedMode=true" : "-p:RestoreLockedMode=false", "-p:NuGetAudit=false",
            "-p:RestoreFallbackFolders=", "-p:RestoreAdditionalProjectFallbackFolders="]))
        {
            start.ArgumentList.Add(argument);
        }
        start.ArgumentList.Add(GraphEntryProperties.Argument("NETCoreSdkBundledVersionsProps", Path.Combine(engine, "Microsoft.NETCoreSdk.BundledVersions.props")));
        foreach (var (name, value) in properties.Where(pair => !pair.Key.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase)))
        {
            start.ArgumentList.Add(GraphEntryProperties.Argument(name, value));
        }
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["DOTNET_ROOT"] = sdk,
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
            ["NUGET_PACKAGES"] = packages,
            ["NUGET_HTTP_CACHE_PATH"] = httpCache,
            ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(scratch, "plugins"),
            ["DOTNET_MULTILEVEL_LOOKUP"] = "0",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "false",
            ["MSBUILDUSESERVER"] = "0"
        })
        {
            start.Environment[name] = value;
        }
        foreach (var (name, value) in PrivateProfile(scratch))
        {
            start.Environment[name] = value;
        }
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start NuGet Restore");
        await child.WaitForExitAsync();
        if (child.ExitCode != 0)
        {
            throw new InvalidDataException("NuGet Restore failed; existing locks were left unchanged");
        }
    }

    private static void CaptureLocks(string workspace, NuGetRestoreMetadata[] metadata, SortedDictionary<string, string> locks, Dictionary<string, string> owners, Dictionary<string, string>? helperLocks = null)
    {
        foreach (var project in metadata.Select(item => item.ProjectPath))
        {
            var native = NuGetLocks.ForProject(project);
            if (!File.Exists(native))
            {
                throw new InvalidDataException("Missing standard native lock for " + project + "; custom NuGetLockFilePath is unsupported");
            }
            var relative = helperLocks?.GetValueOrDefault(RelativePathComponents.LogicalRelative(workspace, project))
                ?? WorkspaceView.Safe(Path.GetRelativePath(workspace, native).Replace('\\', '/'));
            if (owners.TryGetValue(relative, out var owner) && owner != project)
            {
                throw new InvalidDataException("Project-specific NuGet lock names collide: " + relative);
            }
            owners[relative] = project;
            var content = File.ReadAllText(native);
            if (locks.TryGetValue(relative, out var previous) && previous != content)
            {
                throw new InvalidDataException("Conflicting configured NuGet locks for " + relative + "; use separate workspaces; existing locks were left unchanged");
            }
            locks[relative] = content;
        }
    }

    internal static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static void Copy(string source, string destination, Dictionary<string, string> originals)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            var name = Path.GetFileName(path);
            if (name is ".git" or ".tools" or ".cache" or ".nuget" or ".package-source" or ".cli" or "bin" or "obj" || name.StartsWith("bazel-", StringComparison.Ordinal) && Directory.Exists(path))
            {
                continue;
            }
            if (new FileInfo(path).LinkTarget is not null)
            {
                throw new InvalidDataException("NuGet update requires authored files without symlinks: " + path);
            }
            var target = Path.Combine(destination, name);
            if (Directory.Exists(path))
            {
                Directory.CreateDirectory(target);
                Copy(path, target, originals);
            }
            else
            {
                File.Copy(path, target);
                originals.Add(path, Digest(target));
            }
        }
    }

    internal static void Publish(Dictionary<string, string> products)
    {
        var previous = products.Keys.ToDictionary(path => path, path => File.Exists(path) ? File.ReadAllText(path) : null);
        try
        {
            foreach (var (path, content) in products)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
            }
        }
        catch
        {
            foreach (var (path, content) in previous)
            {
                if (content is null)
                {
                    File.Delete(path);
                }
                else
                {
                    File.WriteAllText(path, content);
                }
            }
            throw;
        }
    }
}
