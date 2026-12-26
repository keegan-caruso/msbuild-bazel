using System.Collections.Concurrent;
using Microsoft.Build.Framework;

namespace RulesMSBuild;

// Graph evaluation happens before BuildManager starts. Events here count fresh
// evaluations performed by build nodes after receiving the evaluated instances.
internal sealed class MSBuildEvaluationCounter(bool trackCompilerTiming = false, LoggerVerbosity verbosity = LoggerVerbosity.Diagnostic) : ILogger
{
    private long evaluations;
    private long compilerTasks;
    private long compilerTicks;
    private readonly ConcurrentDictionary<string, int> compilerProjects = new(StringComparer.Ordinal);

    internal double CompilerSeconds => TimeSpan.FromTicks(Interlocked.Read(ref compilerTicks)).TotalSeconds;
    internal IReadOnlyDictionary<string, int> CompilerProjects => compilerProjects;
    internal long CompilerTasks => Interlocked.Read(ref compilerTasks);
    internal long Evaluations => Interlocked.Read(ref evaluations);
    public LoggerVerbosity Verbosity { get; set; } = verbosity;
    public string? Parameters
    {
        get; set;
    }

    public void Initialize(IEventSource source)
    {
        // Use event timestamps because log delivery can lag behind execution.
        // Concurrent task durations add up to more than wall time.
        var starts = trackCompilerTiming
            ? new ConcurrentDictionary<BuildEventContext, DateTime>()
            : null;
        if (starts is not null)
        {
            source.TaskFinished += (_, args) =>
            {
                if (args.BuildEventContext is { } key && starts.TryRemove(key, out var start))
                {
                    Interlocked.Add(ref compilerTicks, (args.Timestamp - start).Ticks);
                }
            };
        }
        source.TaskStarted += (_, args) =>
        {
            if (args.TaskName is "Csc" or "Vbc" or "Fsc")
            {
                if (starts is not null && args.BuildEventContext is { } key)
                {
                    starts[key] = args.Timestamp;
                }
                Interlocked.Increment(ref compilerTasks);
                compilerProjects.AddOrUpdate(args.ProjectFile ?? "", 1, (_, count) => count + 1);
            }
        };
        source.StatusEventRaised += (_, args) =>
        {
            if (args is ProjectEvaluationStartedEventArgs)
            {
                Interlocked.Increment(ref evaluations);
            }
        };
    }

    public void Shutdown()
    {
    }
}
