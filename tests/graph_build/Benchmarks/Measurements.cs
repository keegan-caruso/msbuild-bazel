using System.Globalization;

internal sealed partial class Qualification
{
    private static (int Status, double Seconds) MeasuredCommand(ProcessStartInfo start, string log, double? timeout = null)
    {
        long begin = Stopwatch.GetTimestamp();
        int? status = null;
        double? seconds = null;
        string? failure = null;
        try
        {
            status = StreamLog(start, log, check: false, timeout: timeout);
            seconds = Stopwatch.GetElapsedTime(begin).TotalSeconds;
            return (status.Value, seconds.Value);
        }
        catch (Exception error)
        {
            failure = error.Message;
            throw;
        }
        finally
        {
            Write(log + ".measurement.json", new
            {
                command = new[] { start.FileName }.Concat(start.ArgumentList), cwd = start.WorkingDirectory,
                wallSeconds = seconds ?? Stopwatch.GetElapsedTime(begin).TotalSeconds, exitCode = status, failure, timingScope = "end-to-end",
            });
        }
    }

    private static Dictionary<string, object> Summarize(string path, int runs, int units)
    {
        string log = Combine(GetDirectoryName(path)!, "benchmark.log");
        Require(!File.Exists(log) || !File.ReadAllText(log).Contains("Bazel command failed with exit code", StringComparison.Ordinal),
            "Benchmark warm-up, sample or cleanup failed; inspect benchmark.log");
        var rows = Csv(File.ReadAllText(path));
        Require(rows.Count > 0, "Missing benchmark header");
        int key = Array.IndexOf(rows[0], "bazel_commit"), wall = Array.IndexOf(rows[0], "wall"), status = Array.IndexOf(rows[0], "exit_status");
        Require(key >= 0 && wall >= 0 && status >= 0, "Missing benchmark columns");
        Dictionary<string, List<double>> groups = [];
        Require(rows.Count - 1 == runs * units, "Missing or failed benchmark samples; inspect raw.csv and benchmark.log");
        foreach (var row in rows.Skip(1))
        {
            Require(row.Length > Math.Max(key, Math.Max(wall, status)) &&
                int.TryParse(row[status], CultureInfo.InvariantCulture, out int exit) && exit == 0, "Missing or failed benchmark samples");
            Require(double.TryParse(row[wall], NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) && value >= 0,
                "Invalid wall-time sample");
            if (!groups.TryGetValue(row[key], out var values)) groups[row[key]] = values = [];
            values.Add(value);
        }
        Require(groups.Count == units && groups.Values.All(v => v.Count == runs), "Unexpected benchmark units or repetition counts");
        return groups.ToDictionary(p => p.Key, p => (object)new
        {
            samples = p.Value, medianSeconds = Median(p.Value), minSeconds = p.Value.Min(), maxSeconds = p.Value.Max(),
        });
    }

    private static List<string[]> Csv(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;
        for (int index = 0; index < text.Length; index++)
        {
            char c = text[index];
            if (c == '"')
            {
                if (quoted && index + 1 < text.Length && text[index + 1] == '"') { field.Append('"'); index++; }
                else quoted = !quoted;
            }
            else if (!quoted && c is ',' or '\n')
            {
                if (c == '\n' && row.Count == 0 && field.ToString().TrimEnd('\r').Length == 0) { field.Clear(); continue; }
                row.Add(field.ToString().TrimEnd('\r')); field.Clear();
                if (c == '\n') { rows.Add([.. row]); row.Clear(); }
            }
            else field.Append(c);
        }
        Require(!quoted, "Unclosed CSV field");
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString().TrimEnd('\r')); rows.Add([.. row]); }
        return rows;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 0 ? (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2 : sorted[sorted.Length / 2];
    }

    private static object Percentiles(double[] values)
    {
        Require(values.Length >= 5 && values.All(v => double.IsFinite(v) && v >= 0),
            "At least five finite, nonnegative successful observations are required");
        return new
        {
            count = values.Length, p50Seconds = Median(values), p95Seconds = values.Order().ElementAt((int)Math.Ceiling(.95 * values.Length) - 1),
            maximumSeconds = values.Max(), method = "nearest-rank p95; five samples make p95 the maximum",
        };
    }

    private string Snapshot(string source, string output)
    {
        source = Resolved(source); output = Absolute(output);
        Require(!Within(source, output), "Snapshot must be outside its source workspace");
        void Copy(string from, string to)
        {
            Fresh(to);
            bool project = Directory.EnumerateFiles(from, "*.csproj").Any();
            foreach (var entry in Directory.EnumerateFileSystemEntries(from))
            {
                string name = GetFileName(entry);
                if (name is ".git" or ".tools" or ".cache" or "__pycache__" ||
                    (project && name is "bin" or "obj") || (from == source && name.StartsWith("bazel-", StringComparison.Ordinal))) continue;
                if (Directory.Exists(entry)) Copy(entry, Combine(to, name));
                else File.Copy(entry, Combine(to, name));
            }
        }
        Copy(source, output);
        Run(output, ["init"], executable: "git");
        Run(output, ["add", "--force", "."], executable: "git");
        Run(output, ["-c", "user.name=Benchmark fixture", "-c", "user.email=benchmark@invalid", "commit", "-m", "Prepared benchmark inputs"], executable: "git");
        return output;
    }

    private static long AllocatedBytes(params string[] paths)
    {
        string[] existing = paths.Where(Path.Exists).ToArray();
        if (existing.Length == 0) return 0;
        var result = Execute(new ProcessStartInfo("du", new[] { "-sk" }.Concat(existing)));
        Require(result.Status == 0, result.Log);
        return result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Sum(line => long.Parse(line.Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries)[0], CultureInfo.InvariantCulture) * 1024);
    }

    private sealed class GuestMemory : IDisposable
    {
        private readonly ManualResetEventSlim stopped = new();
        private readonly Thread thread;
        private readonly double interval;
        private Exception? failure;
        internal readonly List<GuestSample> samples = [];
        internal sealed record GuestSample(double seconds, long totalKiB, long availableKiB, long summedProcessRssBytes);

        internal GuestMemory(double interval = .25)
        {
            this.interval = interval;
            thread = new Thread(Sample) { IsBackground = true };
            thread.Start();
        }

        private void Sample()
        {
            long begin = Stopwatch.GetTimestamp();
            try
            {
                do
                {
                    var memory = File.ReadLines("/proc/meminfo").Select(line => line.Split(':', 2))
                        .ToDictionary(p => p[0], p => long.Parse(p[1].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0], CultureInfo.InvariantCulture));
                    long rss = 0;
                    foreach (string folder in Directory.EnumerateDirectories("/proc"))
                    {
                        if (!int.TryParse(GetFileName(folder), out _)) continue;
                        try { rss += long.Parse(File.ReadAllText(Combine(folder, "statm")).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) * Environment.SystemPageSize; }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException) { }
                    }
                    samples.Add(new(Stopwatch.GetElapsedTime(begin).TotalSeconds, memory["MemTotal"], memory["MemAvailable"], rss));
                } while (!stopped.Wait(TimeSpan.FromSeconds(interval)));
            }
            catch (Exception error) { failure = error; }
        }

        public void Dispose() { stopped.Set(); thread.Join(); stopped.Dispose(); }
        internal object Summary()
        {
            if (failure != null) throw new IOException("Guest memory sampling failed", failure);
            Require(samples.Count > 0, "No guest memory observations recorded");
            return new
            {
                sampleIntervalSeconds = interval, minimumAvailableKiB = samples.Min(s => s.availableKiB),
                maximumUsedKiB = samples.Max(s => s.totalKiB - s.availableKiB), peakSummedProcessRssBytes = samples.Max(s => s.summedProcessRssBytes),
                rssScope = "all guest processes; shared pages counted per process",
            };
        }
        internal bool IsAlive => thread.IsAlive;
    }
}
