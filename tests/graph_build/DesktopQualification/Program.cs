global using System.Security.Cryptography;
global using System.Text;
global using System.Text.RegularExpressions;
global using System.Xml.Linq;
global using static WinFormsProducts;
global using Map = System.Collections.Generic.Dictionary<string, string>;

internal static partial class Desktop
{
    static string Root => Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_ROOT") ?? FindRoot();
    static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Combine(dir.FullName, ".bazelversion"))) return dir.FullName;
        return Directory.GetCurrentDirectory();
    }

    static string Graph => Combine(Root, "tests/graph_build");
    static string Packs => Combine(Root, "tests/desktop/packs");
    static string Fixture => Combine(Root, "tests/fixtures/windows-desktop");
    static string RecipePath => Combine(Graph, "upstream/winforms-live-products.json");
    static string Sdk(string root) => File.Exists(Combine(root, "global.json"))
        ? (string)Read<JsonObject>(Combine(root, "global.json"))["sdk"]!["version"]! : "11.0.101";
    static string Encode(object value) => JsonSerializer.Serialize(value);
    static string Slash(string path) => path.Replace('\\', '/');
    static string Parent(string path) => GetDirectoryName(path)!;
    static bool Same(string a, string b) => string.Equals(TrimEndingDirectorySeparator(GetFullPath(a)),
        TrimEndingDirectorySeparator(GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    static void Separate(string producer, string work)
    {
        string relative = GetRelativePath(producer, work);
        Require(IsPathRooted(relative) || relative.StartsWith(".." + DirectorySeparatorChar, StringComparison.Ordinal),
            "Keep the consumer outside the producer workspace");
    }
    static void Windows() => Require(OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
        System.Runtime.InteropServices.Architecture.X64, "Native Windows x64 execution is required");
    static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Json));
    static void Copy(string source, string dest)
    {
        File.Copy(source, Target(dest));
        File.SetAttributes(dest, FileAttributes.Normal);
    }
    static void CopyTree(string source, string dest)
    {
        Fresh(dest);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            Copy(file, Combine(dest, GetRelativePath(source, file)));
    }

    static int Main(string[] args)
    {
        var options = new Map();
        var positional = new List<string>();
        for (int i = 0; i < args.Length; ++i)
        {
            string arg = args[i];
            if (arg.StartsWith("--", StringComparison.Ordinal))
                options.Add(arg, arg is "--trace" or "--build-only" or "--run" or "--portable-macos" ? "" : args[++i]);
            else positional.Add(arg);
        }
        string[] allowed = positional.FirstOrDefault() switch
        {
            "winforms-direct" => ["--run"],
            "winforms-compare" => ["--inventory-root"],
            "winforms-source" when positional.ElementAtOrDefault(1) == "verify-references" => ["--asset-prefix"],
            "winforms-live-products" => ["--portable-macos", "--consumer", "--recipe"],
            "winforms-layouts" when positional.ElementAtOrDefault(1) == "prepare" => ["--portable-macos"],
            "wpf-consumer" => ["--build-only", "--forms", "--disk-cache", "--trace"],
            "wpf-inventory" => ["--workspace", "--runtime", "--references", "--check-contract", "--packs"],
            _ => []
        };
        foreach (string key in options.Keys) Require(allowed.Contains(key), "Unexpected option: " + key);
        bool Flag(string name) => options.ContainsKey(name);
        string? Option(string name) => options.GetValueOrDefault(name);
        bool portable = Flag("--portable-macos");
        switch (positional.ToArray())
        {
            case ["self-test-environment"]:
                Console.WriteLine(Environment.CurrentDirectory);
                Console.WriteLine(Environment.GetEnvironmentVariable("USE_BAZEL_VERSION"));
                break;
            case ["self-test", "fixture-host"]:
                using (var temporary = new TemporaryDirectory("fixture-host-")) TestFixtureHost(temporary.FullName);
                Console.WriteLine("PASS fixture host startup, environment and execution logs");
                break;
            case ["self-test"]: SelfTest(); break;
            case ["windows-desktop", var root]:
                Windows();
                Smoke(GetFullPath(root));
                break;
            case ["winforms-source", "verify", var file, var source]:
                Print(Validate(Read<Manifest>(file), source));
                break;
            case ["winforms-source", "verify-references", var file, var inventory]:
                string? prefix = Option("--asset-prefix");
                Require(prefix is null or "source" or "assets", "Unexpected asset prefix");
                VerifyFormsReferences(inventory, Read<Manifest>(file), prefix);
                Console.WriteLine("Compiler references match declared paths and digests");
                break;
            case ["winforms-source", "run" or "prepare", var file, var source, var dest]:
                bool run = positional[1] == "run";
                if (run) Windows();
                var manifest = Read<Manifest>(file);
                PrepareSnapshot(manifest, source, dest, false, false);
                if (run) RunConsumer(GetFullPath(dest), null, manifest);
                break;
            case ["winforms-layouts", "prepare", var file, var source, var dest]:
                PrepareSnapshot(Read<Manifest>(file), source, dest, true, portable);
                break;
            case ["winforms-layouts", "verify", var file, var refs, var runtime]:
                Print(CheckLayouts(Read<Contract>(file), refs, runtime));
                break;
            case ["winforms-live-products", var graph, var lockFile, var archives, var output]:
                string? consumer = Option("--consumer");
                Require(!portable || consumer != null, "--portable-macos requires --consumer");
                string[] packages = Directory.GetDirectories(archives).Select(d => Combine(d, "file")).Where(Directory.Exists)
                    .SelectMany(d => Directory.GetFiles(d, "*.nupkg")).ToArray();
                var live = Materialize(graph, lockFile, packages, output, Read<Recipe>(Option("--recipe") ?? RecipePath), false);
                if (consumer != null) PrepareSnapshot(live, output, consumer, false, portable);
                Console.WriteLine($"Verified {live.Assemblies.Count} assemblies and {live.Resources.Count} satellites");
                break;
            case ["winforms-direct", var producer, var consumerDir]:
                if (Flag("--run")) Windows();
                PrepareDirect(GetFullPath(producer), GetFullPath(consumerDir));
                if (Flag("--run")) RunConsumer(GetFullPath(consumerDir), null);
                break;
            case ["winforms-compare", var csv, var output]:
                Print(CompareForms(Csv(File.ReadAllText(csv), Option("--inventory-root") ?? "D:/d11/src"), output));
                break;
            case ["wpf-inventory", var csv, var source]:
                return CheckInventory(csv, source, options);
            case ["wpf-consumer", var producer, var work]:
                if (!Flag("--build-only")) Windows();
                string? forms = Option("--forms") is string dir ? GetFullPath(dir) : null;
                Separate(producer, work);
                if (forms != null) Separate(forms, work);
                string app = Combine(Fresh(work), "app");
                PrepareWpf(GetFullPath(producer), app, Fixture, forms);
                RunConsumer(app, Parent(GetFullPath(producer)), combined: forms != null, buildOnly: Flag("--build-only"),
                    trace: Flag("--trace"), cache: Option("--disk-cache") is string cache ? GetFullPath(cache) : null);
                break;
            case ["winforms-edits" or "wpf-edits", var producer, var work]:
                Windows();
                Separate(producer, work);
                Require(!Exists(Combine(producer, ".git")) && !Exists(Combine(work, "measurements.json")),
                    "Use a disposable producer archive and a new work directory");
                Measure(GetFullPath(producer), GetFullPath(work), positional[0] == "wpf-edits");
                break;
            case ["winforms-suites" or "wpf-suites", var upstream, var bin, var dotnet, var hook, var output]:
                Windows();
                RunSuites(Suites(GetFullPath(upstream), GetFullPath(bin), positional[0] == "wpf-suites"),
                    GetFullPath(dotnet), GetFullPath(hook), GetFullPath(output));
                break;
            default:
                throw new ArgumentException("Expected self-test, windows-desktop, winforms-{source,layouts,live-products,direct,compare,edits,suites} or wpf-{inventory,consumer,edits,suites}. See tests/graph_build/upstream.");
        }
        return 0;
    }
}
