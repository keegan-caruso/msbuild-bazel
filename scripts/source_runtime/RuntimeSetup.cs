using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static System.IO.Path;

internal sealed partial class RuntimeSetup
{
    const string PreparationProject = "tests/runtime/Preparation/Preparation.csproj";
    readonly string Root = GetFullPath(Env("RULES_MSBUILD_TEST_ROOT") ?? Environment.CurrentDirectory);
    readonly string Output;
    readonly bool demo, apple;
    readonly bool Resume, RunApp, Test, ArchiveProducer, BodyEdit;
    readonly string[] Application;
    readonly string? CacheUrl, Image, Registry, RepositoryCache, HostSpacePath, SourceArchive;
    readonly string? DemoRun, PreparedInputs, PreparedSha256, TestCache;
    readonly int? WorkerMemory;
    readonly bool? ReadOnlyCache;
    JsonObject? Saved;
    string Version => Env("USE_BAZEL_VERSION") ?? File.ReadAllText(Combine(Root, ".bazelversion")).Trim();
    string ManifestPath { get; init; } = "/etc/rules-msbuild-toolchain.json";
    string WorkerPin => File.ReadAllText(Combine(Root, "msbuild/source_native/debian-trixie.sha256")).Trim();
    string MemoryPath { get; init; } = "/proc/meminfo";
    Func<string, long> FreeSpace { get; init; } = path => new DriveInfo(path).AvailableFreeSpace;
    long MemoryKiB => File.ReadLines(MemoryPath)
        .Where(line => line.StartsWith("MemTotal:") || line.StartsWith("SwapTotal:"))
        .Sum(line => long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]));

    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
    static void Require([DoesNotReturnIf(false)] bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    static int Main(string[] args)
    {
        try
        {
            if (args is ["source" or "demo", "--help" or "-h"])
            {
                Console.WriteLine(args[0] == "demo"
                    ? "setup-runtime-demo.sh OUTPUT [--resume] [--image REF] [--cache-url URL] [--prepared-inputs FILE --prepared-sha256 HASH] [--test-cache yes|no] [--run FRESH_GUEST_DIRECTORY [--body-edit] | --archive-producer]"
                    : "setup-source-runtime.sh OUTPUT [--resume] [--source-archive FILE] [--image REF] [--worker-memory-gib N] [--cache-url URL] [--bazel-cache-read-only] [--registry URL] [--repository-cache DIR] [--host-space-path DIR] [--test | --run -- APP_ARGS...]");
                return 0;
            }
            Require(RuntimeInformation.OSArchitecture == Architecture.Arm64 && (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()),
                "Requires Apple silicon or Linux ARM64");
            return new RuntimeSetup(args, OperatingSystem.IsMacOS()).Execute();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    RuntimeSetup(string[] args, bool mac)
    {
        Require(args.Length >= 2 && args[0] is "demo" or "source", "Expected an output directory. Use --help for options.");
        apple = mac;
        demo = args[0] == "demo";
        Require(!demo || apple, "The runtime demo requires Apple silicon");
        string? output = null;
        List<string> extra = [];
        for (int i = 1; i < args.Length; i++)
        {
            string argument = args[i];
            var parts = argument.Split('=', 2);
            string Value()
            {
                string value = parts.Length == 2 ? parts[1] : ++i < args.Length ? args[i] : "";
                Require(value.Length > 0 && !value.StartsWith("--"), "Expected value for " + parts[0]);
                return value;
            }
            if (argument == "--") { extra.AddRange(args[(i + 1)..]); break; }
            switch (parts[0])
            {
                case "--resume" when parts.Length == 1: Resume = true; break;
                case "--image": Image = Value(); break;
                case "--cache-url": CacheUrl = Value(); break;
                case "--run" when demo: DemoRun = Value(); break;
                case "--prepared-inputs" when demo: PreparedInputs = GetFullPath(Value()); break;
                case "--prepared-sha256" when demo: PreparedSha256 = Value(); break;
                case "--test-cache" when demo: TestCache = Value(); break;
                case "--body-edit" when demo && parts.Length == 1: BodyEdit = true; break;
                case "--archive-producer" when demo && parts.Length == 1: ArchiveProducer = true; break;
                case "--worker-memory-gib" when !demo:
                    Require(int.TryParse(Value(), out int memory) && memory > 0, "Expected positive worker memory in GiB");
                    WorkerMemory = memory;
                    break;
                case "--test" when !demo && parts.Length == 1: Test = true; break;
                case "--run" when !demo && parts.Length == 1: RunApp = true; break;
                case "--bazel-cache-read-only" when !demo && parts.Length == 1: ReadOnlyCache = true; break;
                case "--registry" when !demo: Registry = Value(); break;
                case "--repository-cache" when !demo: RepositoryCache = GetFullPath(Value()); break;
                case "--host-space-path" when !demo: HostSpacePath = GetFullPath(Value()); break;
                case "--source-archive" when !demo: SourceArchive = GetFullPath(Value()); break;
                default:
                    if (output == null && !argument.StartsWith('-')) output = argument;
                    else extra.Add(argument);
                    break;
            }
        }
        Require(!string.IsNullOrEmpty(output), "Expected output directory");
        Output = TrimEndingDirectorySeparator(GetFullPath(output));
        Application = extra.ToArray();
        Require(RunApp ? !Test : Application.Length == 0, "Choose --test or --run. App arguments require --run");
        Require(apple || (Image == null && WorkerMemory == null), "Image and memory options require Apple Container");
        Require(!apple || (Registry == null && RepositoryCache == null && HostSpacePath == null), "Native cache paths are Linux options");
        if (Image != null) ValidateImage(Image);
        if (CacheUrl != null)
            Require(Uri.TryCreate(CacheUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
                uri.Host.Length > 0 && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "",
                "Expected an HTTP(S) cache endpoint without credentials, query or fragment");
    }

    static void ValidateImage(string image) =>
        Require(Regex.IsMatch(image, @"\A\S+@sha256:[a-f0-9]{64}\z"), "Use an immutable image reference");

    JsonObject Recipe
    {
        get
        {
            var recipe = Read(Combine(Root, "examples/source-runtime-app/source.json"));
            Require((int?)recipe["schemaVersion"] == 1 && (string?)recipe["platform"] == "linux-arm64" &&
                (string?)recipe["sdk"]?["platform"] == "linux-arm64" &&
                (string?)recipe["sdk"]?["version"] == (string)Read(Combine(Root, "global.json"))["sdk"]!["version"]!,
                "Source-runtime recipe or bootstrap SDK differs from the repository pin");
            return recipe;
        }
    }

    bool CachePolicy(JsonObject? prior)
    {
        if (prior == null) return ReadOnlyCache ?? false;
        bool policy = (bool?)prior["bazelCacheReadOnly"] ?? false;
        Require(ReadOnlyCache == null || ReadOnlyCache == policy, "Bazel cache policy changed");
        return policy;
    }

    int Execute()
    {
        bool operate = ArchiveProducer || RunApp || Test || DemoRun != null;
        if (demo) ValidateDemo();
        if (apple)
        {
            Require(Executable("container") != null, "Install Apple Container first");
            if (!operate && !Resume && !Path.Exists(Output))
            {
                Require(Executable("git") != null, "Install Git first");
                if (!demo) ValidateApple();
                long reserve = demo && (PreparedInputs == null || CacheUrl == null) ? 60 : 32;
                var parent = new DirectoryInfo(Output);
                while (!parent.Exists) parent = parent.Parent!;
                Require(FreeSpace(parent.FullName) >= reserve << 30, $"Setup needs {reserve} GiB free");
            }
        }
        else if (!operate) ValidateLinux();
        string kind = demo ? "runtime-demo" : apple ? "apple-source-runtime" : "linux-source-runtime";
        using var held = LockOutput(kind, !operate && !Resume);
        if (apple && Saved != null && !operate)
        {
            Require(Version == (string?)Saved["bazelVersion"], "Bazel version changed. Use a fresh output.");
            if (!Resume) Require((string?)Saved["sourceIdentity"] == RulesIdentity(), "Automatic resume requires matching owned setup inputs");
        }
        return demo ? Demo() : apple ? Apple() : Linux();
    }
}
