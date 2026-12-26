using System.Diagnostics;

namespace RulesMSBuild.ArtifactTools;

internal abstract class TestProtocol
{
    private static readonly MtpProtocol Mtp = new();
    private static readonly VsTestProtocol VsTest = new();

    internal static TestProtocol For(TestOptions options) => options.Protocol switch
    {
        "mtp" => Mtp,
        "vstest" => VsTest,
        _ => throw new InvalidDataException("Unknown test protocol: " + options.Protocol)
    };

    internal abstract void Configure(ProcessStartInfo start, TestOptions options, Runfiles runfiles, string output, string? settings);
    internal abstract void ConfigureCoverage(ProcessStartInfo start);
    internal abstract void Discover(ProcessStartInfo start, ProcessStartInfo discovery, string list);
    internal abstract Dictionary<string, string> ReadTests(string output, string list);
    internal abstract void Select(ProcessStartInfo start, TestOptions options, string[] selected);

    protected static void Add(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
    }
}
