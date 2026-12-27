using System.Diagnostics;

internal static class ProcessCapture
{
    // RunAndCaptureText does not close redirected stdin or guarantee tree cleanup.
    public static (int Code, string Stdout, string Stderr) Run(ProcessStartInfo start, TimeSpan? timeout,
        string? stdin = null, string? timeoutMessage = null)
    {
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        using var process = Process.Start(start)!;
        var capture = process.ReadAllTextAsync();
        if (start.RedirectStandardInput)
        {
            if (stdin != null) process.StandardInput.Write(stdin);
            process.StandardInput.Close();
        }
        Wait(process, timeout, timeoutMessage ?? start.FileName);
        var (stdout, stderr) = capture.GetAwaiter().GetResult();
        return (process.ExitCode, stdout, stderr);
    }

    public static void Wait(Process process, TimeSpan? timeout, string? message)
    {
        if (process.WaitForExit(timeout ?? Timeout.InfiniteTimeSpan)) return;
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
        throw new TimeoutException(message);
    }
}
