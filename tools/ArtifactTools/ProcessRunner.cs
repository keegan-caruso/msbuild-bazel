using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RulesMSBuild.ArtifactTools;

internal static class ProcessRunner
{
    internal static int Run(ProcessStartInfo start, string startError = "Could not start process") =>
        Execute(start, startError).ExitCode;

    internal static (int ExitCode, string Output, string Error) Execute(
        ProcessStartInfo start,
        string startError = "Could not start process",
        string? cancelError = null,
        TimeSpan? streamTimeout = null,
        string? streamTimeoutError = null)
    {
        var cancelled = 0;
        using var process = Process.Start(start) ?? throw new InvalidOperationException(startError);
        var output = start.RedirectStandardOutput ? process.StandardOutput.ReadToEndAsync() : Task.FromResult("");
        var error = start.RedirectStandardError ? process.StandardError.ReadToEndAsync() : Task.FromResult("");
        void Cancel(PosixSignalContext context)
        {
            context.Cancel = true;
            Interlocked.Exchange(ref cancelled, 1);
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // Completed concurrently with cancellation.
            }
        }
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
        process.WaitForExit();
        if (cancelled != 0 && cancelError is not null)
        {
            throw new InvalidDataException(cancelError);
        }
        if (streamTimeout is { } timeout)
        {
            if (!Task.WhenAll(output, error).Wait(timeout))
            {
                throw new InvalidDataException(streamTimeoutError ?? "Process output streams remained open after exit");
            }
        }
        else
        {
            Task.WaitAll(output, error);
        }
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}
