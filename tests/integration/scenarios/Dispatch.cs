using System.Reflection;

internal sealed partial class Scenario
{
    private void DirectProbe(string name)
    {
        Directory.CreateDirectory(Consumer);
        Directory.SetCurrentDirectory(Consumer);
        if (name is "graph_framework" or "graph_paths")
        {
            Copy(Path.Combine(runfiles, "global.json"), "global.json");
            Environment.SetEnvironmentVariable("DOTNET_ROOT", HostSdk);
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", HostDotnet);
        }
        switch (name)
        {
            case "evaluation_reuse": WorkerProbe(true); break;
            case "evaluation_transfer": WorkerProbe(false); break;
            case "design_time": DesignTime(); break;
            case "graph_static_restore": StaticRestore(); break;
            case "graph_executable_probe":
                ProbeLauncher(Path.Combine(runfiles, "tests/suites/smoke_test" + (Windows ? ".exe" : "")),
                    Directory.GetParent(runfiles)!.FullName, Env("RUNFILES_MANIFEST_FILE"));
                break;
            case "graph_executable_launcher": Launcher(); break;
            case "graph_framework": FrameworkReferences(); break;
            case "graph_paths": LinuxPaths(); break;
            default: throw new ArgumentException(name);
        }
    }

    private void Execute(string name)
    {
        if (name.EndsWith("_remote", StringComparison.Ordinal))
        {
            Remote(name[..^7].ToUpperInvariant());
            return;
        }
        if (Env("GRAPH_PROBE") is { Length: > 0 } probe)
        {
            GraphProbe(probe);
            return;
        }
        // Only public instance methods declared on Scenario are integration entry points.
        var method = typeof(Scenario).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .SingleOrDefault(m => JsonNamingPolicy.SnakeCaseLower.ConvertName(m.Name) == name)
            ?? throw new ArgumentException($"Unknown integration scenario: {name}");
        method.CreateDelegate<Action>(this)();
    }
}
