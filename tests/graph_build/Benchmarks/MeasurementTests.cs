internal sealed partial class Qualification
{
    private void TestSharedMeasurements(string folder)
    {
        string log = Combine(folder, "failed.log");
        var result = MeasuredCommand(new ProcessStartInfo(Dotnet,
            new[] { typeof(Qualification).Assembly.Location, "--measurement-child", "fail" }) { WorkingDirectory = folder }, log);
        var record = Read(log + ".measurement.json");
        Require(result.Status == 7 && (int)record["exitCode"]! == 7 && (double)record["wallSeconds"]! == result.Seconds &&
            (string)record["timingScope"]! == "end-to-end" && File.ReadAllText(log).Contains("failed", StringComparison.Ordinal), "Lost failed process observation");
        log = Combine(folder, "timeout.log");
        try
        {
            MeasuredCommand(new ProcessStartInfo(Dotnet, new[] { typeof(Qualification).Assembly.Location, "--measurement-child", "sleep" }) { WorkingDirectory = folder }, log, .05);
            throw new InvalidOperationException("Expected timeout");
        }
        catch (TimeoutException) { Require(Read(log + ".measurement.json")["failure"] != null, "Lost timeout observation"); }
        string csv = Combine(folder, "raw.csv"), benchmarkLog = Combine(folder, "benchmark.log");
        void Samples(params int[] statuses) => File.WriteAllText(csv, "bazel_commit,wall,exit_status\n" +
            string.Join('\n', statuses.Select((status, index) => $"bazel-9.3.0,{index + 1},{status}")) + "\n");
        Samples(0, 0, 0);
        var summary = JsonSerializer.SerializeToNode(Summarize(csv, 3, 1))!;
        Require((double)summary["bazel-9.3.0"]!["medianSeconds"]! == 2, "Wrong median");
        File.WriteAllText(benchmarkLog, "Bazel command failed with exit code 1");
        Reject(() => Summarize(csv, 3, 1), "failed");
        File.Delete(benchmarkLog);
        Samples(0, 1, 0); Reject(() => Summarize(csv, 3, 1), "failed");
        Samples(0, 0); Reject(() => Summarize(csv, 3, 1), "Missing");
        foreach (string wall in new[] { "NaN", "Infinity", "-1" })
        {
            File.WriteAllText(csv, "bazel_commit,wall,exit_status\na," + wall + ",0\n");
            Reject(() => Summarize(csv, 1, 1), "Invalid");
        }
        File.WriteAllText(csv, "bazel_commit,wall,exit_status\r\n\"a,b\",1,00\r\n\r\n\"a,b\",3,0\n");
        Require(Summarize(csv, 2, 1).ContainsKey("a,b"), "Quoted CSV unit");
        File.WriteAllText(csv, "bazel_commit,wall,exit_status\na,1,0\nb,3,0\n");
        Reject(() => Summarize(csv, 2, 1), "repetition");
        string source = Fresh(Combine(folder, "snapshot-source"));
        File.WriteAllText(Combine(source, "input.cs"), "original");
        File.WriteAllText(Combine(source, "Input.csproj"), "<Project />");
        Directory.CreateDirectory(Combine(source, "bin"));
        File.WriteAllText(Combine(source, "bin/output.dll"), "output");
        Directory.CreateDirectory(Combine(source, ".cache"));
        File.WriteAllText(Combine(source, ".cache/cache"), "cache");
        File.WriteAllText(Combine(source, ".gitignore"), "*.nupkg\n");
        File.WriteAllText(Combine(source, "locked.nupkg"), "locked");
        string snapshot = Snapshot(source, Combine(folder, "snapshot"));
        File.WriteAllText(Combine(source, "input.cs"), "changed");
        Require(File.ReadAllText(Combine(snapshot, "input.cs")) == "original" && !Directory.Exists(Combine(snapshot, "bin")) &&
            !Directory.Exists(Combine(snapshot, ".cache")), "Snapshot shares input bytes or retains outputs");
        Require(Run(snapshot, ["ls-files", "locked.nupkg"], executable: "git").Output.Trim() == "locked.nupkg", "Snapshot lost ignored package inputs");
        Reject(() => Snapshot(source, Combine(source, "nested")), "outside");
        Reject(() => Percentiles([1, 2, 3, 4]), "At least five");
        Reject(() => Percentiles([1, 2, 3, 4, double.NaN]), "At least five");
        Reject(() => Percentiles([1, 2, 3, 4, -1]), "At least five");
        var tails = JsonSerializer.SerializeToNode(Percentiles([5, 1, 4, 2, 3]))!;
        Require((double)tails["p50Seconds"]! == 3 && (double)tails["p95Seconds"]! == 5, "Wrong tail percentiles");
        if (!OperatingSystem.IsWindows())
        {
            string disk = Fresh(Combine(folder, "disk")); File.WriteAllBytes(Combine(disk, "data"), new byte[16384]);
            Require(AllocatedBytes(disk, Combine(disk, "missing")) >= 16384, "Owned disk count");
        }
        if (OperatingSystem.IsLinux())
        {
            GuestMemory? sampler = null;
            try { using (sampler = new()) { throw new InvalidOperationException("workload failure"); } }
            catch (InvalidOperationException error) when (error.Message == "workload failure") { }
            Require(sampler != null && !sampler.IsAlive && JsonSerializer.SerializeToNode(sampler.Summary())!["minimumAvailableKiB"]!.GetValue<long>() > 0,
                "Sampler failed to stop after workload failure");
        }
    }
}
