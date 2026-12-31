using System.CommandLine;
using System.Diagnostics;
using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

internal static class WorkspaceUpdate
{
    internal static void Run(string root, string sdk, bool packages, bool upgrade, string[] args)
    {
        string? version = null;
        var check = false;
        if (upgrade)
        {
            var command = CliHost.CreateRoot("Upgrade the workspace SDK pin and regenerate files.");
            var sdkOption = new Option<string>("--sdk") { Required = true };
            command.Add(sdkOption);
            var parsed = command.Parse(args, CliHost.Parser);
            if (parsed.Errors.Count > 0)
            {
                throw new ArgumentException("Usage: bazel run //:upgrade -- --sdk 11.0.101");
            }
            version = parsed.GetRequiredValue(sdkOption);
        }
        else
        {
            var command = CliHost.CreateRoot("Refresh generated workspace locks and graph files.");
            var checkOption = new Option<bool>("--check");
            command.Add(checkOption);
            var parsed = command.Parse(args, CliHost.Parser);
            if (parsed.Errors.Count > 0)
            {
                throw new ArgumentException("Usage: bazel run //:update [-- --check]");
            }
            check = parsed.GetValue(checkOption);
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
            var originals = NuGetUpdate.Copy(root, stage);
            var files = new List<string> { "graph.generated.json", "graph.generated.bzl" };
            if (WorkspaceInit.Refresh(stage, sdk, packages, out var refreshGraph))
            {
                files.Add("BUILD.bazel");
            }
            if (version is not null)
            {
                ChangePin(Path.Combine(stage, "global.json"), version);
                files.Add("global.json");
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
            Bazel(refreshGraph ? ["run", "//:sync", "--", "--refresh-workspace"] : ["run", "//:sync"]);
            if (version is not null)
            {
                using var graph = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(stage, "graph.generated.json")));
                if (graph.RootElement.GetProperty("SdkVersion").GetString() != version)
                {
                    throw new InvalidDataException($"Expected SDK {version}. Register global_json in MODULE.bazel and select an exact SDK.");
                }
                Bazel("build", "//:graph");
            }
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
                    if (!originals.ContainsKey(file) && (Path.Exists(target) || new FileInfo(target).LinkTarget is not null))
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
            foreach (var (relative, digest) in originals)
            {
                var path = Path.Combine(root, relative);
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

    // Keep comments, indentation and unrelated SDK policy fields intact.
    private static void ChangePin(string path, string version)
    {
        if (!File.Exists(path) || !Version.TryParse(version.Split('-', 2)[0], out var number) || number.Build < 0 ||
            number.Revision != -1 || version.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-'))
        {
            throw new ArgumentException("Provide a valid --sdk version and an existing global.json with sdk.version");
        }
        var data = File.ReadAllBytes(path);
        var offset = data.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
        var reader = new Utf8JsonReader(data.AsSpan(offset), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var inSdk = false;
        var start = -1;
        var end = -1;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }
            if (reader.CurrentDepth == 1)
            {
                inSdk = reader.ValueTextEquals("sdk");
            }
            else if (inSdk && reader.CurrentDepth == 2 && reader.ValueTextEquals("version"))
            {
                if (start >= 0 || !reader.Read() || reader.TokenType != JsonTokenType.String)
                {
                    throw new InvalidDataException("Expected a single sdk.version string in global.json");
                }
                start = offset + (int)reader.TokenStartIndex;
                end = offset + (int)reader.BytesConsumed;
            }
        }
        if (start < 0)
        {
            throw new InvalidDataException("Missing global.json sdk.version");
        }
        byte[] updated = [.. data[..start], .. JsonSerializer.SerializeToUtf8Bytes(version), .. data[end..]];
        File.WriteAllBytes(path, updated);
    }
}
