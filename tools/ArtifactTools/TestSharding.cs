using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RulesMSBuild.ArtifactTools;

internal static class TestSharding
{
    internal static (int Total, int Index)? Configuration()
    {
        var totalText = Environment.GetEnvironmentVariable("TEST_TOTAL_SHARDS");
        var indexText = Environment.GetEnvironmentVariable("TEST_SHARD_INDEX");
        if (totalText is null && indexText is null)
        {
            return null;
        }
        if (!int.TryParse(totalText, NumberStyles.None, CultureInfo.InvariantCulture, out var total) || total < 1 ||
            !int.TryParse(indexText, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= total)
        {
            throw new InvalidDataException("Invalid TEST_TOTAL_SHARDS/TEST_SHARD_INDEX");
        }
        return (total, index);
    }

    internal static bool Configure(ProcessStartInfo start, TestOptions options, string stagingRoot, TestProtocol protocol)
    {
        if (Configuration() is not { } shard)
        {
            return true;
        }
        var (total, index) = shard;
        if (total == 1 && index == 0)
        {
            if (Environment.GetEnvironmentVariable("TEST_SHARD_STATUS_FILE") is { Length: > 0 } singleShardStatus)
            {
                File.WriteAllText(singleShardStatus, "");
            }
            return true;
        }
        var discovery = new ProcessStartInfo(start.FileName)
        {
            WorkingDirectory = start.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        discovery.Environment.Clear();
        foreach (var pair in start.Environment)
        {
            discovery.Environment[pair.Key] = pair.Value;
        }
        var list = Path.Combine(stagingRoot, "discovered-tests.txt");
        protocol.Discover(start, discovery, list);
        var result = TestExecution.Execute(discovery, "Test discovery", discovery: true);
        if (result.ExitCode != 0)
        {
            throw new InvalidDataException("Test shard discovery failed (MTP requires structured JSON discovery in version 2.3 or later): " + result.Error + result.Output);
        }
        var identities = protocol.ReadTests(result.Output, list);
        var names = identities.Keys.ToArray();
        if (names.Any(name => string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['\0', '\r', '\n']) >= 0))
        {
            throw new InvalidDataException("Invalid discovered test name");
        }
        if (Environment.GetEnvironmentVariable("TEST_SHARD_STATUS_FILE") is { Length: > 0 } status)
        {
            File.WriteAllText(status, "");
        }
        if (names.Length == 0 && !options.AllowEmpty)
        {
            throw new InvalidDataException("No tests were discovered for sharding. Set allow_empty_tests = True only for intentionally empty suites.");
        }
        if (protocol is VsTestProtocol && names.Length == 0 &&
            start.ArgumentList.Any(argument => argument.StartsWith("/TestCaseFilter:", StringComparison.OrdinalIgnoreCase)))
        {
            // Some adapters expose data rows only during execution. A filtered
            // discovery miss cannot distinguish those rows from a truly empty
            // suite: execute the original filter once, preserving its zero-test
            // policy, instead of broadening it or inventing success.
            Console.WriteLine("VSTest filter was not resolved by discovery; only shard 0 executes the original filter");
            return index == 0;
        }
        // Framework UIDs may include the physical assembly path, which differs
        // in each shard's private staging directory. Partition by display name;
        // colliding display names stay together, but execute every distinct UID.
        var selected = names.Where(name => Partition(identities[name], total) == index)
            .Order(StringComparer.Ordinal).ToArray();
        Console.WriteLine("Bazel shard " + index + "/" + total + ": selected " + selected.Length + " of " + names.Length + " discovered test identities");
        if (selected.Length == 0)
        {
            return false;
        }
        protocol.Select(start, options, selected);
        return true;
    }

    private static int Partition(string identity, int total)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return (int)(BinaryPrimitives.ReadUInt32BigEndian(digest) % (uint)total);
    }
}
