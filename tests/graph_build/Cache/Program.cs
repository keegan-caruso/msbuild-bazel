global using static ExecutionLogs;
global using static SafePaths;
global using static Harness;
using System.Runtime.InteropServices;

internal static class Program
{
    static int Main(string[] args)
    {
        if (args is [Guard.ExecCommand, .. var command]) return Guard.Exec(command);
        try
        {
            return args switch
            {
                ["serve" or "relay", ..] => Service(args),
                ["guest", .. var tail] => Relay.Guest(tail),
                ["guard", .. var tail] => Guard.Run(tail),
                ["remote", .. var tail] => Qualification.Remote(tail),
                ["source-distribution", .. var tail] => SourceDistribution.Run(tail),
                ["linux" or "cross-host", .. var tail] => Quick.Run(args[0] == "cross-host", tail),
                ["self-test"] => SelfTest(),
                ["self-test", "source-distribution"] => SourceDistributionTest(),
                _ => throw new ArgumentException("Expected serve, relay, guest, guard, linux, cross-host, remote, source-distribution or self-test"),
            };
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
    }

    static int Service(string[] args)
    {
        string? root = null, socket = null;
        int port = 18726;
        bool sdk = false, serve = args[0] == "serve";
        for (int i = 1; i < args.Length; ++i)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out port): ++i; break;
                case "--socket" when i + 1 < args.Length: socket = args[++i]; break;
                case "--root" when serve && i + 1 < args.Length: root = args[++i]; break;
                case "--sdk" when serve: sdk = true; break;
                default: throw new ArgumentException("Invalid option " + args[i]);
            }
        }
        if (port is < 0 or > 65535 || (serve && root == null) || (!serve && (socket == null || port == 0)))
            throw new ArgumentException("Expected serve --root DIR or relay --socket PATH [--port PORT]");
        if (socket != null && Path.Exists(socket)) throw new ArgumentException("Use a new task-owned socket");
        if (root != null)
        {
            if (Path.Exists(root)) throw new ArgumentException("Use a fresh cache root");
            Directory.CreateDirectory(root);
            File.WriteAllText(Combine(root, "phase"), "seed\n");
        }
        using var cache = root == null ? null : CacheServer.Local(Combine(root, "blobs"),
            sdk ? 18L << 30 : 1L << 30, sdk ? 4L << 30 : 128L << 20, port);
        if (cache != null) port = new Uri(cache.Url).Port;
        using var relay = socket == null ? null : Relay.Listen(socket, port);
        using var done = new ManualResetEventSlim();
        void Stop(PosixSignalContext context) { context.Cancel = true; done.Set(); }
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        string? previous = null;
        void Publish()
        {
            if (cache == null) return;
            cache.Phase = File.ReadAllText(Combine(root!, "phase")).Trim();
            var json = cache.Metrics().ToJsonString();
            if (previous == json) return;
            var temp = Combine(root!, "metrics.tmp");
            File.WriteAllText(temp, json + "\n");
            File.Move(temp, Combine(root!, "metrics.json"), overwrite: true);
            previous = json;
        }
        Publish();
        Console.WriteLine($"Ready: {(socket == null ? "" : args[0] + " " + socket + " ")}HTTP port {port}");
        while (!done.Wait(cache == null ? Timeout.Infinite : 100)) Publish();
        Publish();
        return 0;
    }

    static int SelfTest()
    {
        using var folder = new TemporaryDirectory();
        CacheTests.Run(folder.FullName).GetAwaiter().GetResult();
        Quick.Test(folder.Subdirectory("quick"));
        Guard.Test(folder.Subdirectory("guard"));
        SourceDistribution.Test(folder.Subdirectory("source-distribution"));
        if (!OperatingSystem.IsWindows()) Relay.Test(folder.Subdirectory("relay"));
        Console.WriteLine("PASS cache recovery controls");
        return 0;
    }

    static int SourceDistributionTest()
    {
        using var folder = new TemporaryDirectory();
        SourceDistribution.Test(folder.FullName);
        Console.WriteLine("PASS source distribution lifecycle controls");
        return 0;
    }
}
