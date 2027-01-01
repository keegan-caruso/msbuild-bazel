internal static partial class Desktop
{
    static void TestFixtureHost(string root)
    {
        var environment = new Dictionary<string, string?>();
        ProcessStartInfo Launch(string[] arguments, bool windows = false, string? rules = null) =>
            BazelRunner.Command(rules ?? Root, root, arguments, environment, windows);
        static string[] Words(ProcessStartInfo command) => [command.FileName, .. command.ArgumentList];
        void Equal(string[] actual, params string[] expected) => Require(actual.SequenceEqual(expected),
            "Unexpected Bazel command: " + string.Join(" | ", actual));

        Equal(Words(Launch(["query", "//..."])), "bazelisk", "query", "//...");
        environment["RULES_MSBUILD_BAZELISK"] = "/custom path/bazelisk";
        environment["RULES_MSBUILD_BAZEL_MODE"] = "batch";
        string[] flags = ["--output_base=/tmp/base with spaces", "--output_user_root=/tmp/user"];
        string[][] startup = [flags, ["--batch", .. flags]];
        foreach (var args in startup)
            Equal(Words(Launch(args)), ["/custom path/bazelisk", "--batch", .. flags]);
        Equal(Words(Launch(["--version"])), "/custom path/bazelisk", "--version");
        Equal(Words(Launch(["run", "//:app", "--", "--batch"])), "/custom path/bazelisk", "--batch", "run", "//:app", "--", "--batch");
        environment["RULES_MSBUILD_BAZEL"] = "/tools/bazel";
        Equal(Words(Launch(["info"])), "/tools/bazel", "--batch", "info");
        environment["RULES_MSBUILD_BAZEL_MODE"] = "invalid";
        Reject(() => Launch(["info"]), "RULES_MSBUILD_BAZEL_MODE");
        Equal(Words(Launch(["--version"])), "/tools/bazel", "--version");

        environment.Clear();
        Equal(Words(Launch(["info"], windows: true)), "bazelisk.exe", "info");
        environment["RULES_MSBUILD_BAZEL"] = @"C:\tools space\bazel.exe";
        Equal(Words(Launch(["--output_base=C:/space directory", "build"], windows: true)), @"C:\tools space\bazel.exe", "--output_base=C:/space directory", "build");
        environment["RULES_MSBUILD_BAZEL"] = "C:/custom/launcher.sh";
        Reject(() => Launch(["build"], windows: true), "RULES_MSBUILD_BASH");
        environment["RULES_MSBUILD_BASH"] = "C:/Git/bin/bash.exe";
        Equal(Words(Launch(["build"], windows: true)), "C:/Git/bin/bash.exe", "C:/custom/launcher.sh", "build");

        environment.Clear();
        var defaults = File.ReadAllLines(Combine(Root, ".bazelrc"));
        Require(defaults.Contains("startup --max_idle_secs=120") && defaults.Contains("test --test_output=errors"), "Repository Bazel defaults drifted");
        var expected = File.ReadAllText(Combine(Root, ".bazelversion")).Trim();
        Require(Launch(["info"]).Environment["USE_BAZEL_VERSION"] == expected, "Missing rules Bazel pin");
        environment["USE_BAZEL_VERSION"] = "8.8.0";
        Require(Launch(["info"]).Environment["USE_BAZEL_VERSION"] == "8.8.0", "Explicit version override ignored");
        environment["RULES_MSBUILD_BAZEL_VERSION"] = "ignored";
        environment["USE_BAZEL_VERSION"] = "9.4.0";
        Require(Launch(["info"]).Environment["USE_BAZEL_VERSION"] == "9.4.0", "Unexpected legacy override");
        environment["USE_BAZEL_VERSION"] = "";
        Put(Combine(root, ".bazelversion"), "0.0.0");
        Require(Launch(["info"], rules: root).Environment["USE_BAZEL_VERSION"] == "0.0.0", "Explicit rules root ignored");
        environment["RULES_MSBUILD_BAZEL"] = Host;
        var probe = Execute(Launch([typeof(Desktop).Assembly.Location, "self-test-environment"]), 30);
        Require(probe.ExitCode == 0, "Fixture environment probe failed: " + probe.Text);
        var lines = probe.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Require(lines.Length == 2 && Same(SafePaths.Resolved(lines[0]), SafePaths.Resolved(root)) && lines[1] == expected,
            "Nested workspace changed rules pin or working directory: " + probe.Stdout);

        var execution = Combine(root, "fixture-host.execution.json");
        JsonObject[] ReadAll() => ExecutionLogs.ExecutionLog(execution, [], ["mnemonic", "nested", "text"]).ToArray();
        foreach (var text in new[] { "", "  \r\n " })
        {
            Put(execution, text);
            Require(ReadAll().Length == 0, "Whitespace execution log produced records");
        }
        Put(execution, " " + """{"mnemonic":"Graph"}{"nested":{"list":[1,2]}}{"text":"a}b{c"}""" + "\n");
        var records = ReadAll();
        Require(records.Length == 3 && (string?)records[0]["mnemonic"] == "Graph" &&
            records[1]["nested"]!["list"]!.AsArray().Select(value => (int)value!).SequenceEqual([1, 2]) &&
            (string?)records[2]["text"] == "a}b{c", "Incorrect adjacent JSON decoding");
        Put(execution, """{"mnemonic":"Graph"}{broken""");
        using var rows = ExecutionLogs.ExecutionLog(execution, [], ["mnemonic"]).GetEnumerator();
        Require(rows.MoveNext() && (string?)rows.Current["mnemonic"] == "Graph", "Valid execution-log prefix was lost");
        Reject(() => rows.MoveNext());
        Reject(() => ReadAll());
    }
}
