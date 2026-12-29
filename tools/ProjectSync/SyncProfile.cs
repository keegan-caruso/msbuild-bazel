using System.Diagnostics;
using System.Text.Json;

namespace RulesMSBuild.ProjectSync;

// Diagnostics are opt-in. Nested phase times overlap; never use them as scores.
internal static class SyncProfile
{
    internal static bool Enabled { get; } = Environment.GetEnvironmentVariable("RULES_MSBUILD_SYNC_PROFILE") == "1";
    internal static IDisposable? Measure(string phase) => Enabled ? new Scope(phase) : null;
    internal static ConcurrentPhase? Accumulate(string phase) => Enabled ? new(phase) : null;

    internal static T Run<T>(string phase, Func<T> operation)
    {
        using var scope = Measure(phase);
        return operation();
    }

    private sealed class Scope(string phase) : IDisposable
    {
        private readonly long allocated = GC.GetTotalAllocatedBytes();
        private readonly Stopwatch timer = Stopwatch.StartNew();

        public void Dispose()
        {
            var seconds = timer.Elapsed.TotalSeconds;
            var allocatedBytes = GC.GetTotalAllocatedBytes() - allocated;
            long? processPeakRssBytes = null;
            if (phase == "sync-total" && (OperatingSystem.IsLinux() || OperatingSystem.IsWindows()))
            {
                using var process = Process.GetCurrentProcess();
                processPeakRssBytes = process.PeakWorkingSet64;
            }
            Write(new
            {
                phase,
                seconds,
                allocatedBytes,
                processPeakRssBytes
            });
        }
    }

    internal sealed class ConcurrentPhase(string phase) : IDisposable
    {
        private long ticks;
        private long calls;

        internal IDisposable Measure() => new Sample(this);

        public void Dispose() => Write(new { phase, seconds = TimeSpan.FromTicks(ticks).TotalSeconds, calls, elapsedKind = "sum" });

        private sealed class Sample(ConcurrentPhase owner) : IDisposable
        {
            private readonly long start = Stopwatch.GetTimestamp();

            public void Dispose()
            {
                Interlocked.Add(ref owner.ticks, Stopwatch.GetElapsedTime(start).Ticks);
                Interlocked.Increment(ref owner.calls);
            }
        }
    }

    private static void Write<T>(T value) => Console.Error.WriteLine("PROJECT_SYNC_PROFILE " + JsonSerializer.Serialize(value));
}
