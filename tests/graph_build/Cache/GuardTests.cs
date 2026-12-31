using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

internal static partial class Guard
{
    internal static void Test(string tempDirectory)
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }

        string cache = Path.Combine(tempDirectory, "guard-cache");
        string marker = Path.Combine(tempDirectory, "local fallback");
        string log = Path.Combine(tempDirectory, "phase.log");
        string report = Path.Combine(tempDirectory, "receipt.json");
        string[] options = ["--cache=http://localhost", "--report=" + report, "--", "/bin/sh", "-c",
            "touch \"$0\"", marker, "--batch", "--output_base=base", "build"];
        if (OperatingSystem.IsWindows())
        {
            Check(Run(options) == 2 && !File.Exists(report) && !File.Exists(marker), "Unsupported guard started producer");
            return;
        }
        Check(Run([.. options, "--remote_cache=override"]) == 2 && !File.Exists(report) && !File.Exists(marker), "Accepted cache override");

        // The fake batch client records a local fallback if a failed request
        // ever returns control. Bash owns the socket even when TERM is ignored.
        const string client = """
            set -eu
            if [[ $4 == ignore ]]; then trap '' TERM; fi
            for arg; do
              case $arg in --remote_cache=*) url=${arg#*=};; esac
            done
            exec 3<>/dev/tcp/127.0.0.1/${url##*:}
            printf '%s %s HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\nContent-Length: 0\r\n\r\n' "$1" "$2" >&3
            if ! IFS= read -r status <&3 || [[ $status != *" 200 "* ]]; then
              echo fallback >"$3"
            fi
            while IFS= read -r line <&3; do :; done
            """;
        byte[] payload = "cross-host body"u8.ToArray();
        string hit = "/cas/" + Convert.ToHexStringLower(SHA256.HashData(payload));
        string miss = "/ac/" + new string('0', 64);
        Directory.CreateDirectory(Path.Combine(cache, "cas"));
        string file = Path.Combine(cache, hit[1..]);
        File.WriteAllBytes(file, payload);
        using var upstream = CacheServer.Local(cache, 1 << 20);
        JsonNode Receipt(string method, string key, bool pass, string? url = null, bool ignore = false, string script = client,
            string timeout = "10")
        {
            string target = Path.Combine(tempDirectory, Path.GetRandomFileName());
            int result = Run(["--cache", url ?? upstream.Url, "--report=" + target, "--abort-grace=0.1", "--timeout=" + timeout,
                "--", "/bin/bash", "-c", script, "bazel", method, key, marker, ignore ? "ignore" : "normal",
                "--batch", "--output_base=base", "build"]);
            var receipt = JsonNode.Parse(File.ReadAllBytes(target))!;
            Check(result == (pass ? 0 : 1) && (bool)receipt["passed"]! == pass, receipt.ToString());
            return receipt;
        }
        JsonObject Local(string method, string key, string phase = "recover") =>
            Phase(cache, phase, 10, log, new ProcessStartInfo("/bin/bash",
                ["-c", client, "bazel", method, key, marker, "normal", "--remote_cache="]));

        var read = Receipt("GET", hit, true);
        Check((long)read["getPayloadBytes"]!["recover"]! == payload.Length && read["misses"]!.AsArray().Count == 0, "Proxy GET count");
        var local = Local("GET", hit);
        Check((long)local["getPayloadBytes"]!["recover"]! == payload.Length && (int)local["exitCode"]! == 0, "Local GET count");
        foreach (string method in new[] { "GET", "HEAD" })
        {
            var proxyMiss = Receipt(method, miss, false);
            Check((int)proxyMiss["returnCode"]! == -15 && (int)proxyMiss["misses"]![0]!["status"]! == 404, "Proxy " + method);
            var localMiss = Local(method, miss);
            Check((int)localMiss["exitCode"]! == -15 && (string)localMiss["recoverMisses"]![0]! == miss, "Local " + method);
        }
        Check((int)Receipt("GET", miss, false, ignore: true)["returnCode"]! == -9, "TERM-ignoring client survived");
        var descendant = Receipt("GET", miss, false, ignore: true, script: "(\n" + client + "\n) & wait");
        Check((int)descendant["returnCode"]! == -15, "Did not signal the group leader");
        var timedOut = Receipt("GET", miss, false, script: "exec /bin/sleep 30", timeout: "0.5");
        Check(timedOut["error"]!.ToString().Contains("Timeout") && (int)timedOut["returnCode"]! < 0, "Timeout control");
        Check((int)Receipt("GET", "/invalid", false)["misses"]![0]!["status"]! == 400, "Invalid cache path");
        using (var broken = new TcpListener(IPAddress.Loopback, 0))
        {
            broken.Start();
            string endpoint = "http://" + broken.LocalEndpoint;
            var serve = Task.Run(() =>
            {
                using var peer = broken.AcceptTcpClient();
                using var stream = peer.GetStream();
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { Length: > 0 }) { }
                stream.Write("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nshort"u8);
            });
            var truncated = Receipt("GET", hit, false, endpoint);
            Check(serve.Wait(TimeSpan.FromSeconds(5)) && (int)truncated["misses"]![0]!["status"]! == 502 &&
                (int)truncated["returnCode"]! == -15, "Truncated response");
            broken.Stop();
            var unavailable = Receipt("GET", hit, false, endpoint);
            Check((int)unavailable["returnCode"]! == -15 && (int)unavailable["misses"]![0]!["status"]! == 502, "Transport failure");
        }
        Check(!File.Exists(marker), "Cache guard allowed fallback");
        var denied = Receipt("PUT", hit, false);
        Check((int)denied["requests"]!["recover|PUT|403"]! == 1 && denied["misses"]!.AsArray().Count == 0 &&
            Uploads(upstream) == 0, "Proxy forwarded a write");
        var write = Local("PUT", hit);
        Check((int)write["http"]!["('recover', 'PUT', 403)"]! == 1 && (int)write["uploads"]! == 1 &&
            File.ReadAllBytes(file).SequenceEqual(payload), "Consumer modified the cache");
        Check((int)Local("PUT", miss, "seed")["uploads"]! == 1 && File.Exists(Path.Combine(cache, miss[1..])), "Seed upload");
        Check(Local("GET", "/missing", "forced-tests")["recoverMisses"]!.AsArray().Count == 0, "Unexpected forced-test guard");
    }
}
