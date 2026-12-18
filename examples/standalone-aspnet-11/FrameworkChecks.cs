using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

internal static class FrameworkChecks
{
    internal static void Verify()
    {
        var host = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path");
        var root = Path.GetDirectoryName(host)!;
        var core = Path.Combine(root, "shared", "Microsoft.NETCore.App", "11.0.0");
        var web = Path.Combine(root, "shared", "Microsoft.AspNetCore.App", "11.0.0");
        using var runtime = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "source-runtime.json")));
        using var framework = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "source-aspnetcore.json")));
        if (Directory.Exists(Path.Combine(root, "sdk")) ||
            framework.RootElement.GetProperty("baseSourceCommit").GetString() != runtime.RootElement.GetProperty("sourceCommit").GetString() ||
            Path.GetDirectoryName(typeof(object).Assembly.Location) != core ||
            Path.GetDirectoryName(typeof(HttpContext).Assembly.Location) != web)
        {
            throw new InvalidOperationException($"Expected the standalone .NET 11 runtime at {root}");
        }

        var members = Directory.GetFiles(web, "*.dll");
        if (members.Length != 132)
        {
            throw new InvalidOperationException("Unexpected ASP.NET Core framework membership");
        }
        foreach (var member in members)
        {
            var assembly = Assembly.Load(AssemblyName.GetAssemblyName(member));
            if (assembly.Location != member || assembly.GetName().Version != new Version(11, 0, 0, 0))
            {
                throw new InvalidOperationException("Unexpected shared framework assembly " + assembly.Location);
            }
        }

        // The Linux build of the Windows-only EventLog API must throw.
        try
        {
            using var log = new System.Diagnostics.EventLog();
            throw new InvalidOperationException("EventLog unexpectedly supported");
        }
        catch (PlatformNotSupportedException)
        {
            // A failed Component constructor can still schedule finalization.
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Console.WriteLine("Verified 132 assemblies in the standalone ASP.NET Core framework");
    }
}
