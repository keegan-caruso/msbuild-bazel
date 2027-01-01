global using static TarFixtures;
global using static SafePaths;
global using static Harness;
internal sealed partial class Qualification : BazelRunner
{
    private static string Here => Combine(Rules, "tests/source_sdk");

    private static void Main(string[] args)
    {
        var suite = new Qualification();
        switch (args.FirstOrDefault())
        {
            case "native-objects" when args.Length >= 2: NativeProbe.Objects(args[1], null, args[2..]); break;
            case "coreclr-objects" when args.Length >= 3: NativeProbe.Objects(args[1], args[2], args[3..]); break;
            case "native-components" when args.Length >= 3: NativeProbe.Component(args[1], args[2], [.. args[3..]]); break;
            case "native-installer" when args.Length >= 2: NativeProbe.Installer(args[1], [.. args[2..]]); break;
            case "runtime-views": RuntimeViews(args[1..]); break;
            case "native-metrics": NativeMetrics(args[1..]); break;
            case "prepare": Prepare(new(args[1..])); break;
            case "inventory": Definitions(new(args[1..])); break;
            case "bootstrap": suite.Bootstrap(new(args[1..])); break;
            case "compare": Compare(new(args[1..])); break;
            case "scenarios": suite.Scenarios(new(args[1..])); break;
            case "recover": suite.Recover(new(args[1..])); break;
            case "vb": suite.Language(new(args[1..]), vb: true); break;
            case "fsharp": suite.Language(new(args[1..]), vb: false); break;
            case "self-test" when args.Length == 1: SelfTest(); break;
            default: throw new ArgumentException("See tests/source_sdk/README.md for qualification commands.");
        }
    }
}
