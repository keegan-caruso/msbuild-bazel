using System.Formats.Tar;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal sealed partial class RuntimeSetup
{
    RuntimeSetup(string root, string output) : this(["source", output], mac: false) => Root = root;

    static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException error) when (error.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidDataException("Expected rejection: " + message);
    }

    internal static void StateChecks(string temporaryDirectory)
    {
        string output = Combine(temporaryDirectory, "owned");
        var setup = new RuntimeSetup(["source", output], mac: false);
        setup.CheckOwnership();
        setup.CheckAcquisition();
        setup.CheckExtraction();
        setup.CheckPins(Combine(temporaryDirectory, "inputs"));
    }

    void CheckOwnership()
    {
        const string kind = "linux-source-runtime";
        string other = Directory.CreateDirectory(Output + "-unowned").FullName;
        string keep = Combine(other, "keep");
        File.WriteAllText(keep, "user data");
        var unowned = new RuntimeSetup(Root, other);
        foreach (bool create in new[] { false, true })
            Reject(() => { using var held = unowned.LockOutput(kind, create); }, "unowned");
        Require(!Path.Exists(Combine(other, "setup.lock")) && File.ReadAllText(keep) == "user data", "Touched unowned output");

        var state = new JsonObject { ["version"] = 1, ["kind"] = kind, ["completed"] = new JsonArray("tools") };
        using (LockOutput(kind, true))
        {
            Require(Saved == null, "Unexpected initial state");
            // A concurrent reader must fail on the lock before parsing an unfinished write.
            File.WriteAllText(Combine(Output, "setup.json"), "{");
            try
            {
                using var concurrent = new RuntimeSetup(Root, Output).LockOutput(kind, false);
                throw new InvalidDataException("Concurrent setup acquired the lock");
            }
            catch (IOException) { }
            Save(state);
        }
        Reject(() => { using var held = LockOutput("apple-source-runtime", false); }, "another workflow");
        foreach (bool create in new[] { false, true })
        {
            var resumed = new RuntimeSetup(Root, Output);
            using var held = resumed.LockOutput(kind, create);
            Require(JsonNode.DeepEquals(resumed.Saved, state), "Lost setup state on resume");
        }
        Require(!CachePolicy(state), "Legacy state should allow cache writes");
        var readOnly = new RuntimeSetup(["source", Output, "--bazel-cache-read-only"], mac: false);
        Reject(() => readOnly.CachePolicy(state), "policy changed");
    }

    void CheckAcquisition()
    {
        string source = Combine(Output, "source"), destination = Combine(Output, "download.tar.gz");
        const string hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        File.WriteAllText(source, "abc");
        Reject(() => StageSource(destination, new string('0', 64), source), "Supplied source archive differs");
        Require(!Directory.EnumerateFiles(Output, "download*").Any(), "Rejected source left a partial download");

        // Older setups could leave a hard link to the original archive after an interrupted copy.
        string original = Combine(Output, "original");
        File.WriteAllText(original, "keep");
        Run(["ln", original, ChangeExtension(destination, ".partial")]);
        StageSource(destination, hash, source);
        File.WriteAllText(source, "changed");
        StageSource(destination, hash, source);
        Require(File.ReadAllText(original) == "keep" && File.ReadAllText(destination) == "abc", "Source archive aliasing");
        File.WriteAllText(destination, "corrupt");
        Reject(() => StageSource(destination, hash, source), "Retained download changed");
    }

    void CheckExtraction()
    {
        string source = Combine(Output, "file"), archive = Combine(Output, "rules.tar");
        File.WriteAllText(source, "complete");
        using (var writer = new TarWriter(File.Create(archive)))
        {
            writer.WriteEntry(source, "old");
            writer.WriteEntry(source, "../invalid");
        }
        Reject(() => FreezeRules(), "Invalid member");
        Require(!Directory.EnumerateDirectories(Output, "rules*").Any() && !Path.Exists(Combine(Output, "invalid")),
            "Published a partial snapshot or wrote outside staging");
        using (var writer = new TarWriter(File.Create(archive))) writer.WriteEntry(source, "new");
        string frozen = FreezeRules();
        Require(!Path.Exists(Combine(frozen, "old")) && File.ReadAllText(Combine(frozen, "new")) == "complete", "Stale rules after retry");
    }

    void CheckPins(string root)
    {
        var recipe = Recipe;
        var sdk = Read(Combine(Root, "scripts/toolchains.json"))["dotnet"]!;
        Require((string?)recipe["sdk"]!["version"] == (string?)sdk["version"] &&
            (string?)recipe["source"]!["revision"] == "e90aefe1c96f1632dd6892fb72fc179ef60d64a6", "Unexpected runtime recipe pins");

        var setup = new RuntimeSetup(root, Output);
        Directory.CreateDirectory(Combine(root, "z"));
        File.WriteAllText(Combine(root, "z/rules"), "xyz");
        File.WriteAllText(Combine(root, "a"), "abc");
        Directory.CreateDirectory(Combine(root, "obj"));
        File.WriteAllText(Combine(root, "obj/generated"), "ignored");
        // Saved identities hash sorted path, NUL, lowercase file SHA-256 and LF for each input.
        Require(setup.RulesIdentity() == "fb62aa833b786710a306b2401336c871790cfe17a9c2d822f1d829d48d2497db", "Rules identity changed");
        File.CreateSymbolicLink(Combine(root, "link"), "a");
        Reject(() => setup.RulesIdentity(), "link");

        Directory.CreateDirectory(Combine(root, "examples/source-runtime-app"));
        File.Copy(Combine(Root, "global.json"), Combine(root, "global.json"));
        recipe["sdk"]!["version"] = "0.0.0";
        Write(Combine(root, "examples/source-runtime-app/source.json"), recipe);
        Reject(() => _ = setup.Recipe, "bootstrap SDK differs");
    }
}
