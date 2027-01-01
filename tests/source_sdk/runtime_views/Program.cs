using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

string mode = args.Single();
if (mode == "stable") return 0;
if (mode is "native" or "jit")
{
    // A bare soname could fall back to the installed host or system libraries.
    string path = Path.Combine(AppContext.BaseDirectory, "probe.so");
    IntPtr handle;
    try { handle = NativeLibrary.Load(path); }
    catch (DllNotFoundException) { Console.Error.WriteLine("Missing declared probe.so"); return 1; }
    NativeLibrary.GetExport(handle, mode == "native" ? "SystemNative_GetPid" : "getJit");
    Report(path);
    NativeLibrary.Free(handle);
    return 0;
}

string root = Environment.GetEnvironmentVariable("DOTNET_ROOT")!;
foreach (string directory in new[] { "sdk", "packs", "templates" })
    if (Directory.Exists(Path.Combine(root, directory))) throw new Exception("SDK leak: " + directory);
string web = Path.Combine(root, "shared", "Microsoft.AspNetCore.App");
if (Directory.Exists(web) != (mode == "web")) throw new Exception("Wrong shared frameworks");
if (mode == "web")
    Assembly.LoadFrom(Path.Combine(web, "11.0.1", "Microsoft.AspNetCore.Html.Abstractions.dll"));

// Force a real framework P/Invoke and inspect the mapped implementation.
if (Environment.ProcessId <= 0) throw new Exception("Missing process id");
string loaded = File.ReadLines("/proc/self/maps")
    .Where(line => line.EndsWith("/libSystem.Native.so", StringComparison.Ordinal))
    .Select(line => line[line.IndexOf('/')..]).Distinct().Single();
Report(loaded);
return 0;

void Report(string path)
{
    Console.WriteLine($"runtime-probe {mode} {Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))}");
}
