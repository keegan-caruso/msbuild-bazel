using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RulesMSBuild.ArtifactTools;

internal static class ProcessRunner
{
    internal static int Run(ProcessStartInfo start, string startError = "Could not start process") =>
        Execute(start, startError).ExitCode;

    internal static void TryKillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or AggregateException or Win32Exception)
        {
            // Processes may exit during enumeration. Never throw out of a signal handler.
        }
    }

    internal static (int ExitCode, string Output, string Error) Execute(
        ProcessStartInfo start,
        string startError = "Could not start process",
        string operation = "Process",
        TimeSpan? streamTimeout = null,
        bool discovery = false)
    {
        var cancelled = 0;
        var privateGroup = discovery && !OperatingSystem.IsWindows();
        if (privateGroup)
        {
            DiscoveryGroup.Wrap(start);
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException(startError);
        var output = start.RedirectStandardOutput ? process.StandardOutput.ReadToEndAsync() : Task.FromResult("");
        var error = start.RedirectStandardError ? process.StandardError.ReadToEndAsync() : Task.FromResult("");
        void Stop()
        {
            if (privateGroup)
            {
                DiscoveryGroup.TryKill(process.Id);
            }
            TryKillTree(process);
        }
        void Cancel(PosixSignalContext context)
        {
            context.Cancel = true;
            Interlocked.CompareExchange(ref cancelled, (int)context.Signal, 0);
            Stop();
        }
        // Unregister before accepting a successful exit. A late signal must also
        // prevent the next operation (for example, publishing a staged graph).
        bool drained;
        using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel))
        using (PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel))
        {
            process.WaitForExit();
            drained = Task.WhenAll(output, error).Wait(streamTimeout ?? Timeout.InfiniteTimeSpan);
            if (!drained)
            {
                Stop();
            }
        }
        if (cancelled != 0)
        {
            throw new InvalidDataException($"{operation} cancelled by {(PosixSignal)cancelled}");
        }
        if (!drained)
        {
            throw new InvalidDataException(operation + " output streams remained open after process exit");
        }
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}
