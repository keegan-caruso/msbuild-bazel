using System.ComponentModel;
using System.Diagnostics;

namespace RulesMSBuild;

internal static class ProcessTree
{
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
}
