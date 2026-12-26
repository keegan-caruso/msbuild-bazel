using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

// NuGet resolves in an owned workspace. Builds consume only the resulting locks.
internal static class NuGetUpdate
{
    internal sealed record PreparedUpdate(string Workspace, string PackageRoot, NuGetArchive[] Packages, Dictionary<string, string> Products);

    private sealed record Options(
        string Workspace,
        string SdkRoot,
        string[] Projects,
        string Output,
        string Configuration,
        string? SdkVersion,
        string? MappingPath,
        string? HttpCache,
        string? Distdir,
        bool PersistentHttpCache,
        string Framework,
        bool Check);

    internal static Command CreateCommand()
    {
        var command = CliHost.CreateCommand("nuget-update", "Resolve NuGet packages and write native lock files and nuget.lock.json.");
        var (bind, _) = Configure(command);
        command.SetAction(async (parseResult, _) =>
        {
            await Execute(bind(parseResult), prepare: null);
            return 0;
        });
        return command;
    }

    private static (Func<ParseResult, Options> Bind, Command Command) Configure(Command command)
    {
        var workspaceArg = new Argument<string>("workspace");
        var sdkArg = new Argument<string>("sdk-root");
        var projectsArg = new Argument<string[]>("projects") { Arity = ArgumentArity.OneOrMore };
        CliHost.RejectUnknownOptions(projectsArg, "Unknown NuGet update option: ");
        var outputOpt = new Option<string>("--output") { DefaultValueFactory = _ => "nuget.lock.json" };
        var configurationOpt = new Option<string>("--configuration") { DefaultValueFactory = _ => "Release" };
        var sdkVersionOpt = new Option<string?>("--sdk-version");
        var mappingsOpt = new Option<string?>("--mappings");
        var frameworkOpt = new Option<string>("--framework") { DefaultValueFactory = _ => "" };
        var httpCacheOpt = new Option<string?>("--http-cache");
        var distdirOpt = new Option<string?>("--distdir");
        var noHttpCacheOpt = new Option<bool>("--no-http-cache");
        var checkOpt = new Option<bool>("--check");

        command.Add(workspaceArg);
        command.Add(sdkArg);
        command.Add(projectsArg);
        command.Add(outputOpt);
        command.Add(configurationOpt);
        command.Add(sdkVersionOpt);
        command.Add(mappingsOpt);
        command.Add(frameworkOpt);
        command.Add(httpCacheOpt);
        command.Add(distdirOpt);
        command.Add(noHttpCacheOpt);
        command.Add(checkOpt);

        Options Bind(ParseResult parseResult) => new(
            parseResult.GetRequiredValue(workspaceArg),
            parseResult.GetRequiredValue(sdkArg),
            parseResult.GetRequiredValue(projectsArg).Select(WorkspaceView.Safe).ToArray(),
            WorkspaceView.Safe(parseResult.GetRequiredValue(outputOpt)),
            parseResult.GetRequiredValue(configurationOpt),
            parseResult.GetValue(sdkVersionOpt) is { } sdkVer ? WorkspaceView.Safe(sdkVer) : null,
            parseResult.GetValue(mappingsOpt),
            parseResult.GetValue(httpCacheOpt) is { } cache ? Path.GetFullPath(cache) : null,
            parseResult.GetValue(distdirOpt) is { } dist ? Path.GetFullPath(dist) : null,
            !parseResult.GetValue(noHttpCacheOpt),
            parseResult.GetValue(frameworkOpt) ?? "",
            parseResult.GetValue(checkOpt));

        return (Bind, command);
    }

    internal static Task Run(string[] args, Action<PreparedUpdate>? prepare = null)
    {
        var root = CliHost.CreateRoot("Resolve NuGet packages.");
        var (bind, _) = Configure(root);
        var parseResult = root.Parse(args, CliHost.Parser);
        if (parseResult.Errors.Count > 0)
        {
            throw new ArgumentException(string.Join(Environment.NewLine, parseResult.Errors.Select(error => error.Message)));
        }
        return Execute(bind(parseResult), prepare);
    }

    private static async Task Execute(Options options, Action<PreparedUpdate>? prepare)
    {
        var source = WorkspaceView.PhysicalPath(options.Workspace);
        // Init passes its selected SDK view. Keep MSBuild imports under the same root
        // that the graph callback uses to distinguish SDK files from workspace inputs.
        var sdk = prepare is null ? WorkspaceView.PhysicalPath(options.SdkRoot) : options.SdkRoot;
        var projects = options.Projects.ToList();
        var output = options.Output;
        var configuration = options.Configuration;
        var sdkVersion = options.SdkVersion;
        var mappingPath = options.MappingPath;
        var httpCache = options.HttpCache;
        var distdir = options.Distdir;
        var persistentHttpCache = options.PersistentHttpCache;
        var framework = options.Framework;
        var check = options.Check;
        if (projects.Count == 0 || !RelativePathComponents.IsSimpleAsciiName(configuration) ||
            (framework.Length != 0 && !RelativePathComponents.IsSimpleAsciiName(framework)))
        {
            throw new ArgumentException("NuGet update requires entry projects and a simple configuration name");
        }
        var version = sdkVersion ?? Directory.GetDirectories(Path.Combine(sdk, "sdk")).Select(Path.GetFileName).Single();
        var engine = Path.Combine(sdk, "sdk", version!);
        if (!Directory.Exists(engine))
        {
            throw new InvalidDataException("Selected SDK version is missing: " + version);
        }
        MSBuildContext.Bind(engine);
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
            var originals = Copy(source, workspace);
            NuGetConfigs.RequireRoot(workspace);
            var seeds = NuGetLocks.SeedSharedDirectories(workspace);
            var packageRoot = Path.Combine(scratch, "packages");
            var home = Path.Combine(scratch, "home");
            var locks = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var lockOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            NuGetRestoreMetadata[] finalMetadata = [];
            // Capture conflicting locks at each restore boundary, but hash every
            // distinct config used across the entire update only once.
            var configPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var project in projects.Distinct())
            {
                await Restore(sdk, workspace, packageRoot, project, GraphEntryProperties.For(project, properties, mappings.EntryProperties),
                    scratch, home, engine, httpCache, cppRestore: mappings.CppCliHelpers.Count != 0);
                finalMetadata = NuGetRestoreMetadata.Read(workspace);
                CaptureLocks(workspace, finalMetadata, locks, lockOwners);
                configPaths.UnionWith(finalMetadata.SelectMany(item => item.ConfigFilePaths));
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
            using var environment = new EnvironmentScope();
            environment.ApplyProfile(home);
            MSBuildContext.ConfigureEnvironment(engine, disableWorkloadResolver: true);
            environment.Set("NUGET_PACKAGES", packageRoot);
            environment.Set("NUGET_HTTP_CACHE_PATH", httpCache);
            var restored = finalMetadata.Select(metadata => WorkspaceView.Safe(
                Path.GetRelativePath(workspace, metadata.ProjectPath).Replace('\\', '/'))).ToHashSet(StringComparer.Ordinal);
            string[] missing;
            Dictionary<string, Dictionary<string, string>> helperProperties;
            try
            {
                var defaults = new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase)
                {
                    ["NETCoreSdkBundledVersionsProps"] = MSBuildPolicy.BundledVersionsProps(engine)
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
                    await Restore(sdk, workspace, packageRoot, native, helperProperties[native], scratch, home, engine, httpCache, helper, locked: check);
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
                configPaths.UnionWith(finalMetadata.SelectMany(item => item.ConfigFilePaths));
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
                configDigests = NuGetConfigs.Capture(workspace, configPaths, home, originals),
                lockFiles = locks.Keys.ToArray(),
                packages,
            }, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n";
            var products = locks.ToDictionary(pair => Path.Combine(source, pair.Key), pair => pair.Value, StringComparer.Ordinal);
            if (!products.TryAdd(destination, manifest))
            {
                throw new InvalidDataException("NuGet manifest overlaps a project lockfile");
            }
            prepare?.Invoke(new(workspace, packageRoot, packages, products));
            VerifyAndPublish(source, originals, products, check);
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

    private static void VerifyAndPublish(string source, Dictionary<string, string> originals, Dictionary<string, string> products, bool check)
    {
        foreach (var (relative, digest) in originals)
        {
            var path = Path.Combine(source, relative);
            if (!File.Exists(path) || Digest(path) != digest)
            {
                throw new InvalidDataException("Input changed during NuGet update: " + relative);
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

    private static async Task Restore(string sdk, string workspace, string packages, string project, Dictionary<string, string> properties,
        string scratch, string home, string engine, string httpCache, CppCliHelper? helper = null, bool locked = false, bool cppRestore = false)
    {
        if (!File.Exists(Path.Combine(workspace, project)))
        {
            throw new InvalidDataException("Missing entry project: " + project);
        }
        var start = OfflineRestore.CreateStartInfo(sdk, workspace, cppRestorePhase: cppRestore || helper is not null);
        string[] command = helper is not null
            ? ["msbuild", project, "-t:" + CppHelperBinding.Target(project, helper.Project), GraphEntryProperties.Argument("RestorePackagesPath", packages), "-p:RestoreForce=true"]
            : ["restore", project, "--packages", packages, "--force-evaluate"];
        foreach (var argument in command.Concat([
            "-p:RestorePackagesWithLockFile=true", locked ? "-p:RestoreLockedMode=true" : "-p:RestoreLockedMode=false", "-p:NuGetAudit=false",
            "-p:RestoreFallbackFolders=", "-p:RestoreAdditionalProjectFallbackFolders="]))
        {
            start.ArgumentList.Add(argument);
        }
        start.ArgumentList.Add(GraphEntryProperties.Argument("NETCoreSdkBundledVersionsProps", MSBuildPolicy.BundledVersionsProps(engine)));
        foreach (var (name, value) in properties.Where(pair => !pair.Key.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase)))
        {
            start.ArgumentList.Add(GraphEntryProperties.Argument(name, value));
        }
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["DOTNET_ROOT"] = sdk,
            ["NUGET_PACKAGES"] = packages,
            ["NUGET_HTTP_CACHE_PATH"] = httpCache,
            ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(scratch, "plugins"),
            ["DOTNET_MULTILEVEL_LOOKUP"] = "0",
        })
        {
            start.Environment[name] = value;
        }
        IsolatedDotnet.ApplyProfile(start.Environment, home);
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

    internal static string Digest(string path) => FileDigests.Sha256Upper(path);

    internal static Dictionary<string, string> Copy(string source, string destination)
    {
        var originals = new Dictionary<string, string>(RelativePathComponents.NativeComparer);
        CopyDirectory(source, destination);
        return originals;

        void CopyDirectory(string directory, string output)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var name = Path.GetFileName(path);
                var isDirectory = Directory.Exists(path);
                if (MSBuildPolicy.IsIgnoredWorkspaceEntry(name, isDirectory))
                {
                    continue;
                }
                if (new FileInfo(path).LinkTarget is not null || (OperatingSystem.IsWindows() && isDirectory && new DirectoryInfo(path).LinkTarget is not null))
                {
                    throw new InvalidDataException("NuGet update requires authored files without symlinks: " + path);
                }
                var target = Path.Combine(output, name);
                if (isDirectory)
                {
                    Directory.CreateDirectory(target);
                    CopyDirectory(path, target);
                }
                else
                {
                    originals.Add(RelativePathComponents.LogicalRelative(source, path), FileDigests.CopyAndSha256Upper(path, target));
                }
            }
        }
    }

    internal static void Publish(Dictionary<string, string> products)
    {
        var previous = new Dictionary<string, byte[]?>(products.Comparer);
        try
        {
            foreach (var (path, content) in products)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                previous.Add(path, File.Exists(path) ? File.ReadAllBytes(path) : null);
                File.WriteAllText(path, content);
            }
        }
        catch
        {
            foreach (var (path, content) in previous)
            {
                if (content is not null)
                {
                    File.WriteAllBytes(path, content);
                }
                else if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            throw;
        }
    }
}
