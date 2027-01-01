using System.Formats.Tar;
using System.Text;

internal sealed partial class SourceDistribution
{
    internal static void Test(string root)
    {
        foreach (var failure in new[] { "", "query", "output", "hit", "count" })
        {
            var directory = Combine(root, "lifecycle-" + (failure == "" ? "ok" : failure));
            var shutdowns = new List<string>();
            var archives = 0;
            var revision = 0;
            var runner = new SourceDistribution
            {
                simulate = command =>
                {
                    var args = command.ArgumentList.ToArray();
                    if (command.FileName == "git")
                    {
                        if (args[0] == "archive")
                        {
                            archives++;
                            var path = args.Single(arg => arg.StartsWith("--output=", StringComparison.Ordinal))[9..];
                            using var writer = new TarWriter(File.Create(path));
                            using var data = new MemoryStream(Encoding.UTF8.GetBytes("# Fixture rules\n"));
                            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "msbuild/defs.bzl") { DataStream = data });
                        }
                        if (args.Contains("commit")) revision++;
                        return new(0, args[0] == "rev-parse" ? "commit-" + revision : "");
                    }
                    Require(command.FileName == "/fixture/bazel", "Explicit Bazel launcher ignored");
                    var phase = GetFileName(args.Single(arg => arg.StartsWith("--output_base=", StringComparison.Ordinal))[14..]).Replace("-base", "", StringComparison.Ordinal);
                    if (args.Contains("shutdown")) { shutdowns.Add(phase); return new(0, ""); }
                    if (args.Contains("aquery")) return new(0, failure == "query" ? "no graph" : "Mnemonic: MSBuildGraph");
                    Require(args.Contains("--jobs=1") && args.Contains("--remote_cache="), "Lifecycle cache policy changed");
                    var bin = Directory.CreateDirectory(Combine(command.WorkingDirectory, "bazel-bin")).FullName;
                    var marker = phase == "upgrade" ? "revision-b" : "revision-a";
                    File.WriteAllText(Combine(bin, "identity.txt"), failure == "output" ? "wrong" : marker);
                    var log = args.Single(arg => arg.StartsWith("--execution_log_json_file=", StringComparison.Ordinal))[26..];
                    var row = new JsonObject { ["mnemonic"] = "Genrule", ["cacheHit"] = failure == "hit" || phase == "rollback" };
                    File.WriteAllText(log, row.ToJsonString() + (failure == "count" ? row.ToJsonString() : ""));
                    return new(0, "");
                }
            };
            if (failure == "")
            {
                runner.Lifecycle(directory, directory + "-cache", "/fixture/bazel");
                var report = ReadNode(Combine(directory, "report.json")).AsArray();
                Require(report.Count == 3 && (string?)report[0]!["commit"] == "commit-1" && (string?)report[1]!["commit"] == "commit-2" &&
                    (string?)report[2]!["commit"] == "commit-1" && (bool?)report[2]!["actionCacheHit"] == true, "Incorrect source lifecycle report");
                Require(shutdowns.SequenceEqual(["install", "upgrade", "rollback"]), "Missing lifecycle server shutdown");
            }
            else
            {
                Reject(() => runner.Lifecycle(directory, directory + "-cache", "/fixture/bazel"));
                Require(shutdowns.SequenceEqual(["install"]), "Failed lifecycle did not shut down its server");
            }
            Require(archives == 1 && revision == 2, "Expected one tracked snapshot and two synthetic commits");
        }
    }
}
