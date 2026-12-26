using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RulesMSBuild.ArtifactTools;

// The discovery host can exit before its descendants close the inherited pipes.
// A private Unix process group remains addressable after that exit. Create it
// inside a fresh copy of this tool so the launcher keeps its own terminal group.
internal static class DiscoveryGroup
{
    internal const string Command = "--internal-discovery-group";
    internal const string Host = "RULES_MSBUILD_DISCOVERY_HOST";

    [DllImport("libc", EntryPoint = "setpgid", SetLastError = true)]
    private static extern int SetProcessGroup(int pid, int group);

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Kill(int pid, int signal);

    internal static void Wrap(ProcessStartInfo start)
    {
        start.Environment[Host] = start.FileName;
        start.FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Missing ArtifactTools host");
        start.ArgumentList.Insert(0, Command);
        var entry = Environment.GetCommandLineArgs()[0];
        if (entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Insert(0, Path.GetFullPath(entry));
        }
    }

    internal static int Run(string host, string[] arguments)
    {
        Environment.SetEnvironmentVariable(Host, null);
        if (SetProcessGroup(0, 0) != 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        using var child = Process.Start(new ProcessStartInfo(host, arguments)) ?? throw new InvalidOperationException("Could not start discovery");
        child.WaitForExit();
        return child.ExitCode;
    }

    internal static void TryKill(int group)
    {
        const int sigkill = 9;
        _ = Kill(-group, sigkill);
    }
}
