using System.Net.Sockets;

// Binding a short UNIX socket path briefly changes the process working directory.
[CollectionDefinition(DisableParallelization = true)]
public sealed class ContainerCollection;

[Collection<ContainerCollection>]
public sealed class AppleContainer : ToolFixture
{
    private static string Dockerfile => File.ReadAllText(Path.Combine(Repository, "containers/toolchain.Dockerfile"));

    [Fact]
    public void PrebuiltImageDeclaresPinnedTools()
    {
        var dockerfile = Dockerfile.Replace("\\\n", " ");
        Assert.Contains(" g++ ", dockerfile);
        Assert.Contains("COPY --chmod=755 bazelisk /usr/local/bin/bazelisk", dockerfile);
        Assert.Contains("ADD dotnet.tar.gz /opt/dotnet/", dockerfile);
        var tools = new Dictionary<string, string?>();
        foreach (var line in dockerfile.Split('\n').Where(line => line.StartsWith("ENV ", StringComparison.Ordinal)))
        {
            foreach (var assignment in line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = assignment.Split('=', 2);
                if (pair.Length == 2)
                    tools[pair[0]] = pair[1].Trim('"', '\'');
            }
        }
        Assert.Equal("/usr/local/bin/bazelisk", tools["RULES_MSBUILD_BAZELISK"]);
        Assert.Contains("COPY .bazelversion ./", dockerfile);
        Assert.Contains("USE_BAZEL_VERSION=\"$(cat .bazelversion)\" bazelisk --version", dockerfile);
        Assert.Equal("/opt/dotnet", tools["RULES_MSBUILD_DOTNET_ROOT"]);
    }

    [Fact]
    public void ForwardingAndGuestCache()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Apple Container forwarding uses POSIX paths");
        const string script = "scripts/run-apple-container.sh";
        const string pin = "ubuntu@sha256:065aa8626841f16057b78b027b464cd59c4fac36c204c72dcbf48d66f5fa8a96";
        const string cacheUrl = "RULES_MSBUILD_SHARED_CACHE_URL";
        const string socket = "RULES_MSBUILD_SHARED_CACHE_SOCKET";
        const string allowHttp = "RULES_MSBUILD_SHARED_CACHE_ALLOW_HTTP";
        const string acquisition = "RULES_MSBUILD_CONTAINER_ACQUISITION";
        const string arch = "RULES_MSBUILD_CONTAINER_ARCH";
        Write("repo/" + script, File.ReadAllText(Path.Combine(Repository, script)));
        Write("tools/uname", "#!/bin/bash\ncase \"$1\" in -s) echo Darwin;; -m) echo arm64;; esac\n");
        Write("tools/container", "#!/bin/bash\nprintf \"%s\\n\" \"$@\" > \"$CAPTURE/args\"\ncat > \"$CAPTURE/guest\"\n");
        if (!OperatingSystem.IsWindows())
            foreach (var tool in Directory.GetFiles(PathOf("tools")))
                File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var env = new Dictionary<string, string?>
        {
            ["PATH"] = PathOf("tools") + ":" + Environment.GetEnvironmentVariable("PATH"), ["CAPTURE"] = Root,
            [cacheUrl] = "http://cache.invalid:8080", ["RULES_MSBUILD_CONTAINER_PREBUILT"] = "1",
            ["RULES_MSBUILD_PROJECT_CACHE_READ_ONLY"] = "1", ["USE_BAZEL_VERSION"] = null,
            ["RULES_MSBUILD_CONTAINER_IMAGE"] = null, [arch] = null, [acquisition] = null, [socket] = null, [allowHttp] = null
        };
        string[] Capture(params string[] command)
        {
            var result = Run("bash", [PathOf("repo", script), .. command], Root, env);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            return File.ReadAllLines(PathOf("args"));
        }
        string Reject()
        {
            var result = Run("bash", [PathOf("repo", script), "true"], Root, env);
            Assert.Equal(2, result.Code);
            return result.Stderr;
        }

        var args = Capture("printf", "done");
        Assert.Contains("--rm", args);
        Assert.Contains("RULES_MSBUILD_CONTAINER_PREBUILT=1", args);
        Assert.Contains(cacheUrl + "=http://cache.invalid:8080", args);
        Assert.Contains("USE_BAZEL_VERSION=", args);
        Assert.Contains(pin, args);
        Assert.DoesNotContain("--rosetta", args);
        var guest = Read("guest");
        Assert.Contains("libicu78 libssl3t64", guest);
        Assert.Contains("export RULES_MSBUILD_TAR=/usr/bin/bsdtar", guest);
        Assert.Contains(" g++ ", guest);
        foreach (var package in new[] { "libarchive-tools=3.8.5-1ubuntu2.4", "bubblewrap=0.11.1-1ubuntu0.3" })
        {
            Assert.Contains(package, guest);
            Assert.Contains(package, Dockerfile);
        }
        Assert.Contains("FROM " + pin, Dockerfile);

        env[arch] = "amd64";
        Assert.Contains("--rosetta", Capture("true"));
        env[arch] = null;
        env[acquisition] = PathOf("downloads");
        var acquired = Capture("true");
        Assert.Contains(PathOf("downloads") + ":/acquisition", acquired);
        Assert.Contains(acquisition + "=1", acquired);
        Assert.Contains("export BAZELISK_HOME=/acquisition/bazelisk", Read("guest"));
        Assert.Contains("ln -s /acquisition/downloads .cache/downloads", Read("guest"));
        env[acquisition] = null;
        env["USE_BAZEL_VERSION"] = "9.3.3";
        var version = Capture("true");
        var index = Array.IndexOf(version, "USE_BAZEL_VERSION=9.3.3");
        Assert.True(index > 0);
        Assert.Equal("-e", version[index - 1]);

        using (var relay = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            var old = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = Root;
                relay.Bind(new UnixDomainSocketEndPoint("host.sock"));
            }
            finally
            {
                Environment.CurrentDirectory = old;
            }
            env[socket] = PathOf("host.sock");
            env[cacheUrl] = "https://cache.invalid:8443";
            var relayArgs = Capture("true");
            Assert.Contains(env[socket] + ":/var/host-services/shared-cache.sock", relayArgs);
            Assert.Contains("RULES_MSBUILD_SHARED_CACHE_RELAY=1", relayArgs);
            env[cacheUrl] = "http://cache.invalid:18726";
            Assert.Contains(allowHttp, Reject());
            env[allowHttp] = "1";
            Assert.Contains(allowHttp + "=1", Capture("true"));
            env[allowHttp] = null;
        }
        env[socket] = null;
        env[cacheUrl] = "http://cache.invalid:8080";
        guest = Read("guest");
        var start = guest.IndexOf("if [[ -n \"${RULES_MSBUILD_SHARED_CACHE_URL", StringComparison.Ordinal);
        var end = guest.IndexOf("bazelisk --version", start, StringComparison.Ordinal);
        var configuration = guest[start..end];
        env["HOME"] = Root;
        void Configure()
        {
            var configured = Run("bash", ["-eu", "-c", configuration], Root, env);
            Assert.True(configured.Code == 0, configured.Stderr);
        }
        Configure();
        var rc = Read(".bazelrc");
        Assert.Contains("build --remote_cache=http://cache.invalid:8080\n", rc);
        Assert.DoesNotContain("RULES_MSBUILD_PROJECT_CACHE", rc);
        foreach (var option in new[] { "--jobs=2", "--local_test_jobs=1", "--disk_cache=", "--remote_download_outputs=all" })
            Assert.Contains(option + "\n", rc);
        File.Delete(PathOf(".bazelrc"));
        env[cacheUrl] = "";
        Configure();
        Assert.False(Path.Exists(PathOf(".bazelrc")));
        foreach (var invalid in new[] { "http://cache.invalid/ with space", @"http://cache.invalid/single\slash" })
        {
            env[cacheUrl] = invalid;
            Reject();
        }
    }
}
