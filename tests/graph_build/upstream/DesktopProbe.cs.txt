using System;
using System.IO;
using System.Reflection;

// Loaded by the test process before Main. Record only the selected product.
internal static class StartupHook
{
    public static void Initialize()
    {
        string name = Environment.GetEnvironmentVariable("DESKTOP_PRODUCT")!;
        string output = Environment.GetEnvironmentVariable("DESKTOP_PROBE")!;
        void Record(Assembly assembly)
        {
            if (assembly.GetName().Name == name)
            {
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
