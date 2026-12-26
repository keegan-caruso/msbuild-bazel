using System.Diagnostics;
using System.Text.Json;

namespace RulesMSBuild.ArtifactTools;

internal sealed class MtpProtocol : TestProtocol
{
    internal override void Configure(ProcessStartInfo start, TestOptions options, Runfiles runfiles, string output, string? settings)
    {
        // Own the reporting destination: arbitrary arguments must not disable or redirect it.
        foreach (var argument in start.ArgumentList.Skip(1))
        {
            if (new[] { "--report-trx", "--results-directory", "--minimum-expected-tests", "--ignore-exit-code", "--list-tests", "--help", "--config-file" }.Any(option => argument.Split('=')[0].StartsWith(option, StringComparison.Ordinal)))
            {
                throw new InvalidDataException("Test argument is controlled by the Bazel test adapter: " + argument);
            }
        }

        Add(start, "--report-trx", "--report-trx-filename", "results.trx", "--results-directory", output);
        if (settings is not null)
        {
            Add(start, "--config-file", settings);
        }

        var filter = Environment.GetEnvironmentVariable("TESTBRIDGE_TEST_ONLY");
        if (!string.IsNullOrEmpty(filter))
        {
            if (options.FilterArgument.Length == 0)
            {
                throw new InvalidDataException("MTP filtering requires an explicit test_filter_argument supported by the test framework");
            }

            Add(start, options.FilterArgument, filter);
        }
    }

    internal override void ConfigureCoverage(ProcessStartInfo start)
    {
        foreach (var argument in start.ArgumentList)
        {
            if (argument.StartsWith("--coverlet", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Coverlet options are controlled by the Bazel coverage adapter");
            }
        }
        foreach (var argument in new[] { "--coverlet", "--coverlet-output-format", "lcov", "--coverlet-file-prefix", "bazel", "--coverlet-exclude-assemblies-without-sources", "None" })
        {
            start.ArgumentList.Add(argument);
        }
    }

    internal override void Discover(ProcessStartInfo start, ProcessStartInfo discovery, string list)
    {
        var arguments = start.ArgumentList;
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (argument is "--report-trx-filename" or "--results-directory")
            {
                i++;
            }
            else if (argument != "--report-trx")
            {
                discovery.ArgumentList.Add(argument);
            }
        }
        Add(discovery, "--list-tests", "json", "--no-banner");
    }

    internal override Dictionary<string, string> ReadTests(string output, string list)
    {
        var identities = new Dictionary<string, string>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(output);
        if (document.RootElement.GetProperty("schemaVersion").GetInt32() != 1)
        {
            throw new InvalidDataException("Unsupported MTP discovery schema");
        }
        foreach (var test in document.RootElement.GetProperty("tests").EnumerateArray())
        {
            var uid = test.GetProperty("uid").GetString() ?? throw new InvalidDataException("Missing discovered test UID");
            var name = test.GetProperty("displayName").GetString() ?? throw new InvalidDataException("Missing discovered test display name");
            if (identities.TryGetValue(uid, out var previous) && previous != name)
            {
                throw new InvalidDataException("Conflicting discovered test UID");
            }
            identities[uid] = name;
        }
        if (identities.Values.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidDataException("Missing discovered test display name");
        }
        return identities;
    }

    internal override void Select(ProcessStartInfo start, TestOptions options, string[] selected)
    {
        // Discovery applied the caller's framework filter already. Select
        // only the resulting UIDs rather than combining incompatible filters.
        if (options.FilterArgument.Length != 0)
        {
            var prefix = options.FilterArgument + "=";
            for (var i = start.ArgumentList.Count - 1; i >= 0; i--)
            {
                if (start.ArgumentList[i].StartsWith(prefix, StringComparison.Ordinal))
                {
                    start.ArgumentList.RemoveAt(i);
                }
                else if (start.ArgumentList[i] == options.FilterArgument)
                {
                    if (i + 1 == start.ArgumentList.Count)
                    {
                        throw new InvalidDataException("Missing MTP filter value");
                    }
                    start.ArgumentList.RemoveAt(i + 1);
                    start.ArgumentList.RemoveAt(i);
                }
            }
        }
        start.ArgumentList.Add("--filter-uid");
        foreach (var name in selected)
        {
            start.ArgumentList.Add(name);
        }
    }
}
