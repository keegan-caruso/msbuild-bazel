using System.Diagnostics;
using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

internal static class WorkspaceUpdate
{
    internal static void Run(string root, string sdk, bool packages, string[] args)
    {
        var check = args is ["--check"];
        if (args.Length != 0 && !check)
        {
            throw new ArgumentException("Usage: bazel run //:update [-- --check]");
        }
        // Sibling staging preserves ../ local_path_override declarations.
        var parent = Directory.GetParent(root) ?? throw new InvalidDataException("Expected a workspace below a writable parent");
        var stage = parent.CreateSubdirectory(".msbuild-update-" + Guid.NewGuid().ToString("N")).FullName;
        var output = Directory.CreateTempSubdirectory("msbuild-update-");
        var launched = false;
        void Bazel(params string[] command)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("RULES_MSBUILD_BAZEL") ?? "bazel")
            {
                WorkingDirectory = stage,
                UseShellExecute = false,
                ArgumentList = { "--max_idle_secs=60", "--output_base=" + output.FullName },
            };
            // Outer runner paths identify the updater, not the staged target.
            foreach (var key in new[] { "RUNFILES_DIR", "RUNFILES_MANIFEST_FILE", "RUNFILES_MANIFEST_ONLY", "JAVA_RUNFILES", "MSBUILD_EXE_PATH", "MSBuildSDKsPath", "DOTNET_HOST_PATH", "TEST_SRCDIR", "RULES_MSBUILD_RUNFILES" })
            {
                start.Environment.Remove(key);
            }
            foreach (var argument in command)
            {
                start.ArgumentList.Add(argument);
            }
            using var process = Process.Start(start)!;
            launched = true;
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException($"Bazel {string.Join(' ', command)} failed. No workspace files published.");
            }
        }

        try
        {
            var originals = new Dictionary<string, string>(StringComparer.Ordinal);
            NuGetUpdate.Copy(root, stage, originals);
            var files = new List<string> { "graph.generated.json", "graph.generated.bzl" };
            if (WorkspaceInit.Refresh(stage, sdk, packages))
            {
                files.Add("BUILD.bazel");
            }
            if (packages)
            {
                Bazel("run", "//:update_packages");
                files.Add("nuget.lock.json");
                using var inventory = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(stage, "nuget.lock.json")));
                foreach (var path in inventory.RootElement.GetProperty("lockFiles").EnumerateArray())
                {
                    var relative = WorkspaceView.Safe(path.GetString()!);
                    if (!Path.GetFileName(relative).StartsWith("packages.", StringComparison.Ordinal) ||
                        !relative.EndsWith(".lock.json", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Unexpected project lock path " + relative);
                    }
                    files.Add(relative);
                }
            }
            Bazel("run", "//:sync");
            if (File.Exists(Path.Combine(stage, "MODULE.bazel.lock")))
            {
                files.Add("MODULE.bazel.lock");
            }
            var changes = new Dictionary<string, string>();
            foreach (var file in files)
            {
                var source = Path.Combine(stage, file);
                var target = Path.Combine(root, file);
                var content = File.ReadAllText(source);
                if (!File.Exists(target) || content != File.ReadAllText(target))
                {
                    if (!originals.ContainsKey(target) && (Path.Exists(target) || new FileInfo(target).LinkTarget is not null))
                    {
                        throw new InvalidDataException("New file appeared during update: " + file);
                    }
                    changes.Add(target, content);
                    Console.WriteLine("Changed " + file);
                }
            }
            if (check && changes.Count != 0)
            {
                throw new InvalidDataException("Stale workspace. Run bazel run //:update");
            }
            foreach (var (path, digest) in originals)
            {
                if (!File.Exists(path) || NuGetUpdate.Digest(path) != digest)
                {
                    throw new InvalidDataException("Input changed during update: " + path);
                }
            }
            NuGetUpdate.Publish(changes);
            Console.WriteLine(changes.Count == 0 ? "Workspace is current." : "Review and commit the updated declarations.");
        }
        finally
        {
            try
            {
                if (launched && File.Exists(Path.Combine(output.FullName, "DO_NOT_BUILD_HERE")))
                {
                    // Bazel owns read-only trees and the server in this private output base.
                    Bazel("clean", "--expunge");
                }
                if (Directory.Exists(output.FullName))
                {
                    output.Delete(recursive: true);
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Could not clean private Bazel base {output.FullName}: {error.Message}");
            }
            Directory.Delete(stage, recursive: true);
        }
    }
}
