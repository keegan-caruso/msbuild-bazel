internal static partial class Program
{
    static long Allocated(params string[] paths)
    {
        var dirs = paths.Where(Path.Exists).ToArray();
        if (dirs.Length == 0) return 0;
        var sizes = Output(Start(Repo, "du", ["-sk", .. dirs]));
        return sizes.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Sum(line => long.Parse(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0]) * 1024);
    }

    static DriveInfo Drive(string path) => DriveInfo.GetDrives()
        .Where(d => path.StartsWith(d.Name, StringComparison.Ordinal) && (d.Name == "/" || Within(d.Name, path)))
        .MaxBy(d => d.Name.Length) ?? throw new IOException("No filesystem for " + path);

    sealed record MemorySample(double seconds, long totalKiB, long availableKiB, long summedProcessRssBytes);

    sealed class GuestSampler : IDisposable
    {
        readonly double interval;
        readonly ManualResetEventSlim stopped = new();
        readonly List<MemorySample> memory = [];
        readonly List<object> disks = [];
        readonly Task worker;
        readonly string? prefix;
        public long PeakUsed { get; private set; }

        public GuestSampler(string? prefix, string? disk = null, double interval = .25)
        {
            this.interval = interval;
            this.prefix = prefix;
            var drive = disk == null ? null : Drive(disk);
            worker = Task.Run(() =>
            {
                var timer = Stopwatch.StartNew();
                do
                {
                    if (drive != null)
                    {
                        long filesystemUsedBytes = drive.TotalSize - drive.TotalFreeSpace;
                        PeakUsed = Math.Max(PeakUsed, filesystemUsedBytes);
                        disks.Add(new
                        {
                            monotonic = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency,
                            filesystemUsedBytes, availableBytes = drive.AvailableFreeSpace,
                            memoryEvents = File.ReadAllText("/sys/fs/cgroup/memory.events"),
                        });
                    }
                    var info = File.ReadLines("/proc/meminfo").Select(Split)
                        .ToDictionary(fields => fields[0], fields => long.Parse(fields[1]));
                    long rss = 0;
                    if (prefix != null) foreach (var dir in Directory.EnumerateDirectories("/proc").Where(d => int.TryParse(GetFileName(d), out _)))
                    {
                        try
                        {
                            var fields = Split(File.ReadAllText(Combine(dir, "statm")));
                            if (fields.Length > 1 && long.TryParse(fields[1], out long pages)) rss += pages * Environment.SystemPageSize;
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Process exited.
                    }
                    memory.Add(new(timer.Elapsed.TotalSeconds, info["MemTotal:"], info["MemAvailable:"], rss));
                }
                while (!stopped.Wait(TimeSpan.FromSeconds(interval)));
            });
        }

        static string[] Split(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        public void Dispose()
        {
            stopped.Set();
            try { worker.GetAwaiter().GetResult(); }
            finally
            {
                stopped.Dispose();
                if (prefix != null) Write(prefix + ".memory-samples.json", memory);
                if (disks.Count != 0) Write(prefix + ".disk-samples.json", disks);
            }
        }

        public object BenchmarkSummary() => new
        {
            vmTotalKiB = memory[^1].totalKiB, minimumAvailableKiB = memory.Min(m => m.availableKiB),
            maximumUsedKiB = memory[^1].totalKiB - memory.Min(m => m.availableKiB), samplingIntervalSeconds = interval,
        };

        public object Summary() => new
        {
            sampleIntervalSeconds = interval, minimumAvailableKiB = memory.Min(m => m.availableKiB),
            maximumUsedKiB = memory.Max(m => m.totalKiB - m.availableKiB),
            peakSummedProcessRssBytes = memory.Max(m => m.summedProcessRssBytes),
            rssScope = "all guest processes; shared pages counted per process",
        };
    }
}
