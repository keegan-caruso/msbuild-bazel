using static System.IO.Path;

internal sealed partial class RuntimeSetup
{
    internal static int Fixture(string[] args)
    {
        try
        {
            return new RuntimeSetup(args, Env("FIXTURE_SYSTEM") == "Darwin")
            {
                ManifestPath = Combine(Env("RULES_MSBUILD_TEST_ROOT")!, "containers/debian-trixie.lock.json"),
                MemoryPath = Combine(Env("FIXTURE")!, "meminfo"),
                FreeSpace = _ => 128L << 30,
            }.Execute();
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
