internal sealed partial class Qualification
{
    private static string Here => Combine(Rules, "tests/source_sdk");

    private static void Main(string[] args)
    {
        var suite = new Qualification();
        switch (args.FirstOrDefault())
        {
            case "assemble": suite.Assemble(new(args[1..])); break;
            case "prepare": suite.Prepare(new(args[1..])); break;
            case "inventory": Definitions(new(args[1..])); break;
            case "bootstrap": suite.Bootstrap(new(args[1..])); break;
            case "compare": Compare(new(args[1..])); break;
            case "scenarios": suite.Scenarios(new(args[1..])); break;
            case "recover": suite.Recover(new(args[1..])); break;
            case "vb": suite.Language(new(args[1..]), vb: true); break;
            case "fsharp": suite.Language(new(args[1..]), vb: false); break;
            case "self-test" when args.Length == 1: SelfTest(); break;
            default: throw new ArgumentException("Expected assemble, prepare, inventory, bootstrap, compare, scenarios, recover, vb, fsharp or self-test. See tests/source_sdk/README.md.");
        }
    }
}
