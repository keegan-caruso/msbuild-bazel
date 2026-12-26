using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

// Private writable copies must not share inodes with declared inputs.
// CoW clones preserve that boundary; unsupported filesystems use ordinary copies.
internal static class SyncFiles
{
    private static readonly FileMaterializer Materializer = new(true, Environment.GetEnvironmentVariable("RULES_MSBUILD_SYNC_PROFILE") == "1");

    internal static void Copy(string source, string destination, bool overwrite = false, bool ensureDirectory = true)
    {
        if (!overwrite && Path.Exists(destination))
        {
            throw new IOException("Sync copy destination already exists: " + destination);
        }
        Materializer.Copy(source, destination, ensureDirectory);
        if (OperatingSystem.IsWindows())
        {
            // File.Copy preserves the Bazel output's read-only attribute. Only
            // the private copy must be writable for evaluation and cleanup.
            var attributes = File.GetAttributes(destination);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
            }
        }
    }

    internal static void Report()
    {
        if (Materializer.Report is { } report)
        {
            Console.Error.WriteLine("PROJECT_SYNC_FILES " + JsonSerializer.Serialize(report));
        }
    }
}
