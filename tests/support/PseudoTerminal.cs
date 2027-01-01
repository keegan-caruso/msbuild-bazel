using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// Start a new session in a separate process. Never fork a running CLR and return to managed code.
internal sealed class PseudoTerminal : IDisposable
{
    [DllImport("libc", SetLastError = true)] static extern int openpty(out int master, out int slave, IntPtr name, IntPtr term, IntPtr size);
    [DllImport("libc", SetLastError = true)] static extern int fcntl(int fd, int command, int arg);
    [DllImport("libc", SetLastError = true)] static extern int setsid();
    [DllImport("libc", SetLastError = true)] static extern int dup2(int fd, int target);
    [DllImport("libc", SetLastError = true)] static extern int execv(string path, string?[] args);
    [DllImport("libc", SetLastError = true)] static extern int kill(int pid, int signal);
    [DllImport("libc", SetLastError = true)] static extern int tcgetattr(int fd, [Out] byte[] data);
    [DllImport("libc", SetLastError = true)] static extern int ioctl(int fd, nuint request, int arg);
    [DllImport("libc", SetLastError = true)] static extern int poll(ref PollFd fd, uint count, int timeout);

    [StructLayout(LayoutKind.Sequential)]
    struct PollFd { public int Descriptor; public short Events, Returned; }

    static void Check(int result)
    {
        if (result < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    readonly FileStream terminal;
    public Process Child { get; }

    public PseudoTerminal(ProcessStartInfo command, string? log = null)
    {
        Check(openpty(out int master, out int slave, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
        using var peer = new SafeFileHandle(slave, true);
        terminal = new FileStream(new SafeFileHandle(master, true), FileAccess.ReadWrite, 1);
        try
        {
            // Darwin ARM64 passes fcntl's variadic flag on the stack. FIOCLEX takes no flag.
            if (OperatingSystem.IsMacOS()) Check(ioctl(master, 0x20006601u, 0)); // FIOCLEX
            else Check(fcntl(master, 2, 1)); // F_SETFD, FD_CLOEXEC
            int flags = fcntl(master, 1, 0); // F_GETFD
            Check(flags);
            if ((flags & 1) == 0) throw new IOException("PTY master must be close-on-exec");
            string[] args = [typeof(PseudoTerminal).Assembly.Location, "--pty", slave.ToString(), log ?? "", command.FileName, .. command.ArgumentList];
            command.FileName = Environment.ProcessPath!;
            command.ArgumentList.Clear();
            foreach (string arg in args) command.ArgumentList.Add(arg);
            command.RedirectStandardInput = command.RedirectStandardOutput = command.RedirectStandardError = false;
            Child = Process.Start(command)!;
        }
        catch { terminal.Dispose(); throw; }
    }

    public static int Exec(string descriptor, string log, string[] command)
    {
        Check(setsid());
        using (var slave = new SafeFileHandle(int.Parse(descriptor), true))
            Check(dup2((int)slave.DangerousGetHandle(), 0));
        if (log.Length == 0)
        {
            // TIOCSCTTY makes the launcher the foreground group on Darwin as well as Linux.
            Check(ioctl(0, OperatingSystem.IsMacOS() ? 0x20007461u : 0x540Eu, 0));
            Check(dup2(0, 1));
        }
        else
        {
            using var output = File.OpenHandle(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            Check(dup2((int)output.DangerousGetHandle(), 1));
        }
        Check(dup2(1, 2));
        Check(execv(command[0], [.. command, null]));
        return 127;
    }

    public void Send(ReadOnlySpan<byte> bytes) => terminal.Write(bytes);

    public bool ReadyForEof()
    {
        if (!OperatingSystem.IsLinux()) return true;
        // On Linux Ctrl-D would be consumed by the canonical line discipline before .NET takes over.
        byte[] termios = new byte[128];
        Check(tcgetattr((int)terminal.SafeFileHandle.DangerousGetHandle(), termios));
        return (BitConverter.ToUInt32(termios, 12) & 2) == 0;
    }

    public string WaitForTranscript(int timeout)
    {
        using var output = new MemoryStream();
        var fd = new PollFd { Descriptor = (int)terminal.SafeFileHandle.DangerousGetHandle(), Events = 1 }; // POLLIN
        byte[] bytes = new byte[8192];
        var elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < timeout)
        {
            bool exited = Child.HasExited;
            int ready = poll(ref fd, 1, exited ? 0 : 50);
            if (ready < 0 && Marshal.GetLastPInvokeError() == 4) continue; // EINTR
            Check(ready);
            if (ready == 0)
            {
                if (exited) return System.Text.Encoding.UTF8.GetString(output.ToArray());
                continue;
            }
            if ((fd.Returned & 1) == 0) break;
            try
            {
                int length = terminal.Read(bytes);
                if (length == 0) break;
                output.Write(bytes, 0, length);
            }
            catch (IOException ex) when (OperatingSystem.IsLinux() && ex.HResult == 5) { break; }
        }
        if (Child.WaitForExit(Math.Max(0, timeout - (int)elapsed.ElapsedMilliseconds)))
            return System.Text.Encoding.UTF8.GetString(output.ToArray());
        throw new TimeoutException("Launcher hung: " + System.Text.Encoding.UTF8.GetString(output.ToArray()));
    }

    public void Dispose()
    {
        try
        {
            if (Child.HasExited) return;
            kill(-Child.Id, 2);
            if (!Child.WaitForExit(15000))
            {
                kill(-Child.Id, 9);
                if (!Child.HasExited) Child.Kill(entireProcessTree: true);
                Child.WaitForExit(15000);
            }
        }
        finally { terminal.Dispose(); Child.Dispose(); }
    }
}
