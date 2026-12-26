using System.Diagnostics;

namespace RulesMSBuild.ArtifactTools;

internal sealed class VsTestProtocol : TestProtocol
{
    internal override void Configure(ProcessStartInfo start, TestOptions options, Runfiles runfiles, string output, string? settings)
    {
        foreach (var argument in start.ArgumentList.Skip(1))
        {
            if (new[] { "/logger", "--logger", "/resultsdirectory", "--resultsdirectory", "/listtests", "--listtests", "/settings", "--settings", "/testadapterpath", "--testadapterpath", "/testadapterloadingstrategy", "--testadapterloadingstrategy", "/?", "--help", "--" }.Contains(argument.Split(':', '=')[0], StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Test argument is controlled by the Bazel test adapter: " + argument);
            }
        }

        if (options.Runner is null)
        {
            throw new InvalidDataException("VSTest requires an explicit runner");
        }

        start.ArgumentList.Insert(0, runfiles.Resolve(Staging.Safe(options.Runner)));
        Add(start, "/Logger:trx;LogFileName=results.trx", "/ResultsDirectory:" + output);
        if (options.Diagnostics)
        {
            Add(start, "/Diag:" + Path.Combine(output, "vstest.log"));
        }

        if (settings is not null)
        {
            Add(start, "/Settings:" + settings);
        }

        var adapterSearchPaths = new List<string>();
        if (options.Adapters is { Length: > 0 })
        {
            var adapters = options.Adapters.Select(p => runfiles.Resolve(Staging.Safe(p))).ToArray();
            foreach (var adapter in adapters)
            {
                if (!Directory.Exists(adapter))
                {
                    throw new InvalidDataException("Missing declared test adapter directory: " + adapter);
                }
            }
            // DotnetTestHostManager discovers adapters beside the test
            // assembly, even when the console has TestAdapterPath set.
            // Compose the declared adapter files with collision checks.
            foreach (var adapter in adapters)
            {
                foreach (var file in Directory.GetFiles(adapter, "*", SearchOption.AllDirectories))
                {
                    TestProtocolLaunch.CopyInput(file, Path.Combine(start.WorkingDirectory, Staging.Safe(RelativePathComponents.LogicalRelative(adapter, file))));
                }
            }

            adapterSearchPaths.AddRange(adapters);
        }
        if (options.CoverageCollector is { } collector)
        {
            var directory = runfiles.Resolve(Staging.Safe(collector));
            if (!Directory.Exists(directory))
            {
                throw new InvalidDataException("Missing declared coverage collector directory: " + directory);
            }
            adapterSearchPaths.Add(directory);
        }
        if (adapterSearchPaths.Count > 0)
        {
            Add(start, "/TestAdapterPath:" + string.Join(';', adapterSearchPaths));
        }
        var filter = Environment.GetEnvironmentVariable("TESTBRIDGE_TEST_ONLY");
        if (!string.IsNullOrEmpty(filter))
        {
            Add(start, "/TestCaseFilter:" + filter);
        }
        // VSTest launches another dotnet process; the declared host must
        // also govern that child instead of a path in captured settings.
        Add(start, "--", "RunConfiguration.DotNetHostPath=" + start.FileName);
    }

    internal override void ConfigureCoverage(ProcessStartInfo start)
    {
        if (start.ArgumentList.Any(argument => new[] { "/collect", "--collect" }.Contains(argument.Split(':', '=')[0], StringComparer.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Coverage collection is controlled by the Bazel coverage adapter");
        }
        var position = start.ArgumentList.IndexOf("--");
        start.ArgumentList.Insert(position < 0 ? start.ArgumentList.Count : position, "/Collect:XPlat Code Coverage;Format=lcov;ExcludeAssembliesWithoutSources=None");
    }

    internal override void Discover(ProcessStartInfo start, ProcessStartInfo discovery, string list)
    {
        foreach (var argument in start.ArgumentList)
        {
            if (argument.StartsWith("/Logger:", StringComparison.OrdinalIgnoreCase) ||
                argument.StartsWith("/ResultsDirectory:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (argument == "--")
            {
                Add(discovery, "/ListFullyQualifiedTests", "/ListTestsTargetPath:" + list);
            }
            discovery.ArgumentList.Add(argument);
        }
    }

    internal override Dictionary<string, string> ReadTests(string output, string list)
    {
        // Group equivalent VSTest names and parameterized cases on the same shard.
        return File.ReadAllLines(list).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(name => name, name => name.ToUpperInvariant(), StringComparer.Ordinal);
    }

    internal override void Select(ProcessStartInfo start, TestOptions options, string[] selected)
    {
        var selectedFilter = "(" + string.Join('|', selected.Select(name => "FullyQualifiedName=" + Escape(name))) + ")";
        var existing = start.ArgumentList.Select((value, position) => (value, position))
            .Where(argument => argument.value.StartsWith("/TestCaseFilter:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (existing.Length > 1)
        {
            throw new InvalidDataException("Multiple VSTest filters are not supported");
        }
        if (existing.Length == 1)
        {
            // Parameterized rows can share an FQN but differ in display
            // name or traits. Keep the caller's constraint at execution.
            var original = existing[0].value["/TestCaseFilter:".Length..];
            start.ArgumentList[existing[0].position] = "/TestCaseFilter:(" + original + ")&" + selectedFilter;
        }
        else
        {
            var position = start.ArgumentList.IndexOf("--");
            start.ArgumentList.Insert(position < 0 ? start.ArgumentList.Count : position, "/TestCaseFilter:" + selectedFilter);
        }
    }

    private static string Escape(string value) => string.Concat(value.Select(character => "\\()&|=!~".Contains(character) ? "\\" + character : character.ToString()));
}
