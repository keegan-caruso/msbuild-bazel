using System;
using System.IO;
using System.Reflection;

// Loaded by the test process before Main. Record only the selected products.
internal static class StartupHook
{
    public static void Initialize()
    {
        var names = Environment.GetEnvironmentVariable("DESKTOP_PRODUCT")!.Split(';');
        string output = Environment.GetEnvironmentVariable("DESKTOP_PROBE")!;
        void Record(Assembly assembly)
        {
            if (Array.IndexOf(names, assembly.GetName().Name) >= 0)
            {
                lock (names)
                    File.AppendAllText(output, assembly.Location + Environment.NewLine);
            }
        }

        AppDomain.CurrentDomain.AssemblyLoad += (_, args) => Record(args.LoadedAssembly);
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Record(assembly);
        }
    }
}
