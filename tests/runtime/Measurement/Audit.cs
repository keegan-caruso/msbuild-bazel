using System.Text.RegularExpressions;
using Case = (string Name, string Outcome);

internal static partial class Measurement
{
    const string Frozen = "System.Collections.Frozen.Tests.";
    const string Equality = "System.Collections.Generic.Tests.EqualityComparerTests.";

    // Only reviewed nondeterministic MemberData fields may vary across processes.
    static string Normalize(string name)
    {
        string method = name.Split('(', 2)[0];
        switch (method)
        {
            case Frozen + "FrozenFromKnownValuesTests.FrozenDictionary_Int32String":
            case Frozen + "FrozenFromKnownValuesTests.FrozenSet_Int32String":
            case Frozen + "FrozenDictionaryAlternateLookupTests.AlternateLookup_Int32_AlternateKeyString":
            case Frozen + "FrozenSetAlternateLookupTests.AlternateLookup_Int32_AlternateKeyString":
                return method;
            case "System.Collections.Tests.DebugView_Tests.TestDebuggerAttributes_Null":
            case "System.Collections.Tests.DebugView_Tests.TestDebuggerAttributes_Dictionary":
                return name.Replace("obj: [[b, B], [a, 1]]", "obj: [[a, 1], [b, B]]");
            case Equality + "GetHashCodeTest<Object>":
            case Equality + "GetHashCodeTest<String>":
            case Equality + "GetHashCodeTest<NonEquatableValueType>":
            case Equality + "NullableGetHashCode<NonEquatableValueType>":
            case "System.Collections.Tests.StructuralComparisonsTests.StructuralEqualityComparer_GetHashCode":
                return Regex.Replace(name, @"expected: -?\d+\)$", "expected: <process hash>)");
            case "System.Threading.Tasks.Tests.TaskAwaiterTests.OperationCanceledException_PropagatesThroughCanceledTask":
                var match = Regex.Match(name, @"\(lineNumber: (\d+), task:");
                Require(match.Success, name);
                return method + "(lineNumber: " + match.Groups[1].Value + ")";
            case "System.Threading.Tests.MutexTests.Ctor_ValidName":
            case "System.Threading.Tests.MutexTests.AbandonExisting":
            case "System.Threading.Tests.MutexTests.OpenExisting":
                return Regex.Replace(name, "name: \"[0-9a-f]{32}\"", "name: \"<unique mutex>\"");
        }
        if (!method.StartsWith("System.IO.Tests.", StringComparison.Ordinal)) return name;
        var suffix = method["System.IO.Tests.".Length..];
        if (Regex.IsMatch(suffix, @"^(FileInfo_CopyTo_str|File_Copy_str_str)(_b)?\.CopyFileWithData$"))
        {
            var start = name.IndexOf("data: [", StringComparison.Ordinal);
            var end = name.LastIndexOf("], readOnly:", StringComparison.Ordinal);
            Require(start >= 0 && end >= start + 7, name);
            var payload = name[(start + 7)..end];
            var shape = "truncated";
            if (!payload.EndsWith("···", StringComparison.Ordinal))
            {
                var tokens = Regex.Matches(payload, @"0x[0-9a-f]+|'(?:\\.|[^'\\])*'");
                Require(string.Join(", ", tokens.Select(t => t.Value)) == payload, payload);
                shape = tokens.Count.ToString();
            }
            return name[..start] + $"data: <random {shape} characters>" + name[(end + 1)..];
        }
        if (Regex.IsMatch(suffix, @"^(Buffered|Unbuffered)(Async|Sync)FileStreamStandaloneConformanceTests\.CopyTo_CopiesAllDataFromRightPosition_Success$"))
            return Regex.Replace(name, @"expected: \[.*?\]", "expected: <random bytes>");
        if (Regex.IsMatch(suffix, @"^(CreateDirectoryWithUnixFileMode|DirectoryInfo_CreateSubDirectory|DirectoryInfo_Create|Directory_CreateDirectory)\.ValidPathWith(out)?TrailingSlash$") ||
            Regex.IsMatch(suffix, @"^(Path)?(File|Directory)_Exists\.(ValidPathExists_ReturnsTrue|NonExistentValidPath_ReturnsFalse)$"))
            return Regex.Replace(name, "\"[a-z0-9]{8}\\.[a-z0-9]{3}\"", "\"<random path component>\"");
        return name;
    }

    static Case[] Cases(string file)
    {
        var xml = XDocument.Load(file);
        if (file.EndsWith(".trx", StringComparison.Ordinal))
            return xml.Descendants(XName.Get("UnitTestResult", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"))
                .Select(x => ((string)x.Attribute("testName")!, (string)x.Attribute("outcome")! switch
                {
                    "Passed" => "passed", "NotExecuted" => "skipped", "Failed" => "failed",
                    var other => throw new InvalidDataException(other)
                })).ToArray();
        return xml.Descendants("testcase").Select(x => ((string)x.Attribute("name")!,
            x.Element("failure") != null || x.Element("error") != null ? "failed" : x.Element("skipped") != null ? "skipped" : "passed")).ToArray();
    }

    // Retain the canonical JSON spelling in existing producer seed signatures.
    static string Quote(string text)
    {
        var result = new StringBuilder("\"");
        foreach (var c in text)
            result.Append(c switch
            {
                '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\t' => "\\t", '\r' => "\\r", '\b' => "\\b", '\f' => "\\f",
                < ' ' or > '~' => $"\\u{(int)c:x4}", _ => c.ToString()
            });
        return result.Append('"').ToString();
    }
    static string Signature(Case[] cases, bool normalize = true)
    {
        var rows = cases.CountBy(c => (Name: normalize ? Normalize(c.Name) : c.Name, c.Outcome))
            .OrderBy(p => p.Key.Name, StringComparer.Ordinal).ThenBy(p => p.Key.Outcome, StringComparer.Ordinal)
            .Select(p => $"[{Quote(p.Key.Name)}, {Quote(p.Key.Outcome)}, {p.Value}]");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("[" + string.Join(", ", rows) + "]")));
    }

    static JsonObject[] Proofs(string folder)
    {
        Dictionary<string, JsonObject> proofs = [];
        if (!Directory.Exists(folder)) return [];
        foreach (var file in Directory.EnumerateFiles(folder, "runtime-*.json")) proofs.Add(GetFileName(file), Read(file));
        if (File.Exists(Combine(folder, "outputs.zip")))
        {
            using var zip = ZipFile.OpenRead(Combine(folder, "outputs.zip"));
            foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith("runtime-") && e.FullName.EndsWith(".json")))
            {
                using var stream = entry.Open();
                var observation = JsonNode.Parse(stream)!.AsObject();
                Require(proofs.TryAdd(entry.FullName, observation) || JsonNode.DeepEquals(proofs[entry.FullName], observation), "Conflicting runtime observation");
            }
        }
        return proofs.Values.ToArray();
    }

    static IEnumerable<(string Name, string Source, string Target)> Managed(JsonObject app, string workspace, string host)
    {
        foreach (var scope in new[] { "managed", "private" })
        foreach (var (name, producer) in app[scope]?.AsObject() ?? [])
        {
            var directory = scope == "managed" ? "shared/Microsoft.NETCore.App/" + app["framework"] : scope;
            yield return (name, Combine(workspace, (string)producer!["path"]!), Combine(host, directory, name));
        }
    }
    static void Publish(JsonObject app, string workspace, string host, bool verify)
    {
        foreach (var (name, source, target) in Managed(app, workspace, host))
        {
            Require(!verify || Digest(source) == Digest(target), name);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, (UnixFileMode)420);
            File.Copy(source, target, true);
        }
    }
    static HashSet<(string, string)> Expected(JsonObject app, string workspace, string? graph, string? host)
    {
        var expected = Managed(app, workspace, "").Select(m => (m.Name, Digest(m.Source).ToUpperInvariant())).ToHashSet();
        foreach (var (name, producer) in app["native"]!.AsObject())
        {
            var fromHost = host == null ? null : Combine(host, (string)producer!["path"]!);
            var hash = Digest(graph == null ? fromHost! : Combine(graph, "bazel-bin", (string)producer!["producer"]!, "runtime.generated", name));
            if (graph != null && fromHost != null) Require(hash == Digest(fromHost), name);
            expected.Add((name, hash.ToUpperInvariant()));
        }
        return expected;
    }
    static Dictionary<string, SortedSet<string>> Observe(IEnumerable<JsonObject> proofs, HashSet<(string, string)> expected, bool strict)
    {
        string[] required = ["System.Private.CoreLib.dll", "libcoreclr.so", "libclrjit.so", "dotnet", "libhostfxr.so", "libhostpolicy.so"];
        Dictionary<string, SortedSet<string>> observed = [];
        foreach (var proof in proofs)
        {
            var files = proof["files"]!.AsObject();
            Require(required.All(files.ContainsKey), "Missing runtime binaries");
            foreach (var (name, record) in files)
            {
                var hash = (string)record!["sha256"]!;
                if (!strict && !expected.Any(p => p.Item1 == name)) continue;
                Require(expected.Contains((name, hash)), "Unexpected runtime binary " + name);
                if (!observed.ContainsKey(name)) observed[name] = [];
                observed[name].Add(hash);
            }
        }
        Require(observed.Count > 0, "Missing runtime observations");
        return observed;
    }
    static (JsonObject Signatures, Dictionary<string, int> Outcomes, int Observations) Audit(
        JsonArray tests, string folder, HashSet<(string, string)> expected, bool raw)
    {
        JsonObject signatures = [];
        Dictionary<string, int> outcomes = [];
        int observations = 0;
        foreach (var test in tests)
        {
            string target = (string)test!["target"]!;
            var evidence = Combine(folder, target[3..]);
            var cases = Cases(Combine(evidence, raw ? "trx/results.trx" : "test.xml"));
            foreach (var c in cases) outcomes[c.Outcome] = outcomes.GetValueOrDefault(c.Outcome) + 1;
            signatures.Add(target, Node(new { cases = cases.Length, sha256 = Signature(cases) }));
            var proofs = Proofs(Combine(evidence, raw ? "proof" : "test.outputs"));
            Observe(proofs, expected, raw);
            observations += proofs.Length;
        }
        Require(outcomes.Count == 2 && outcomes["passed"] == 118952 && outcomes["skipped"] == 64, "Unexpected suite outcomes");
        return (signatures, outcomes, observations);
    }
}
