using System.Net.Sockets;

// Binding a short UNIX socket path briefly changes the process working directory.
[CollectionDefinition(DisableParallelization = true)]
public sealed class ContainerCollection;

[Collection<ContainerCollection>]
public sealed class AppleContainer : ToolFixture
{
    [Theory]
    [InlineData(null, null, null, "apple_container_dev_tar", "rules_msbuild-debian13-dev")]
    [InlineData(null, "full", "local/runtime:arm64", "apple_container_dev_tar", "rules_msbuild-debian13-dev")]
    [InlineData(null, "managed", null, "apple_container_managed_dev_tar", "rules_msbuild-debian13-managed-dev")]
    [InlineData(null, "native", "local/native:arm64", "apple_container_native_dev_tar", "rules_msbuild-debian13-native-dev")]
    [InlineData("amd64", "native", null, "apple_container_native_dev_tar", "rules_msbuild-debian13-native-dev")]
    public void ImportPinsTheBazelArchiveDigest(string? arch, string? variant, string? tag, string target, string repository)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Apple Container uses POSIX scripts");
        const string script = "scripts/build-apple-container-image.sh";
        Write("repo/" + script, File.ReadAllText(Path.Combine(Repository, script)));
        Write("tools/bazelisk", """
            #!/bin/bash
            set -eu
            test "$2" = "//containers:$TARGET"
            test "$3" = "--platforms=//containers:linux_${RULES_MSBUILD_CONTAINER_ARCH:-arm64}"
            case "$1" in
                build) touch "worker image.tar" ;;
                cquery) echo "worker image.tar" ;;
                *) exit 1 ;;
            esac
            """);
        Write("tools/container", """
            #!/bin/bash
            set -eu
            case "$1 $2" in
                "image load") test "$3" = --input && test "$4" = "worker image.tar" && test -f "$4" ;;
                "image inspect") printf '[{"configuration":{"name":"%s","descriptor":{"digest":"%s"}}}]' "$3" "$DIGEST" ;;
                "image tag")
                    if [[ "$4" == *@* ]]; then
                        test "$3" = "${RULES_MSBUILD_CONTAINER_TAG:-$BUILT}"
                        echo "$4" > tagged
                    else
                        test "$3" = "$BUILT"
                        test "$4" = "$RULES_MSBUILD_CONTAINER_TAG"
                        touch retagged
                    fi ;;
                *) exit 1 ;;
            esac
            """);
        if (!OperatingSystem.IsWindows())
            foreach (var tool in Directory.GetFiles(PathOf("tools")))
                File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var digest = "sha256:" + new string('a', 64);
        var env = new Dictionary<string, string?>
        {
            ["PATH"] = PathOf("tools") + ":" + Environment.GetEnvironmentVariable("PATH"),
            ["RULES_MSBUILD_BAZELISK"] = PathOf("tools/bazelisk"), ["DIGEST"] = digest,
            ["RULES_MSBUILD_CONTAINER_ARCH"] = arch, ["RULES_MSBUILD_CONTAINER_TAG"] = tag,
            ["RULES_MSBUILD_CONTAINER_VARIANT"] = variant, ["TARGET"] = target, ["BUILT"] = repository + ":" + (arch ?? "arm64")
        };
        Run("bash", [PathOf("repo", script)], Root, env).Check();
        var directory = (arch ?? "arm64") + (variant is null or "full" ? "" : "/" + variant);
        var reference = $"repo/.cache/apple-container/{directory}/image.ref";
        if (tag != null) repository = tag.Split(':')[0];
        Assert.Equal(repository + "@" + digest, Read(reference).Trim());
        Assert.Equal(tag != null, File.Exists(PathOf("repo/retagged")));
        Assert.Equal(Read(reference), Read("repo/tagged"));
        env["DIGEST"] = "sha256:bad";
        Assert.NotEqual(0, Run("bash", [PathOf("repo", script)], Root, env).Code);
        Assert.Equal(repository + "@" + digest, Read(reference).Trim());
    }

    [Fact]
    public void ForwardingAndGuestCache()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Apple Container forwarding uses POSIX paths");
        const string script = "scripts/run-apple-container.sh";
        const string pin = "rules_msbuild-debian13-dev@sha256:a8417def3fc37c2d8cf513fe69ef871d415a45a27847779fae461c5047710edd";
        const string cacheUrl = "RULES_MSBUILD_SHARED_CACHE_URL";
        const string socket = "RULES_MSBUILD_SHARED_CACHE_SOCKET";
        const string allowHttp = "RULES_MSBUILD_SHARED_CACHE_ALLOW_HTTP";
        const string acquisition = "RULES_MSBUILD_CONTAINER_ACQUISITION";
        const string arch = "RULES_MSBUILD_CONTAINER_ARCH";
        const string variant = "RULES_MSBUILD_CONTAINER_VARIANT";
        Write("repo/" + script, File.ReadAllText(Path.Combine(Repository, script)));
        Write("tools/uname", "#!/bin/bash\ncase \"$1\" in -s) echo Darwin;; -m) echo arm64;; esac\n");
        Write("tools/container", "#!/bin/bash\nprintf \"%s\\n\" \"$@\" > \"$CAPTURE/args\"\ncat > \"$CAPTURE/guest\"\n");
        if (!OperatingSystem.IsWindows())
            foreach (var tool in Directory.GetFiles(PathOf("tools")))
                File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var env = new Dictionary<string, string?>
        {
            ["PATH"] = PathOf("tools") + ":" + Environment.GetEnvironmentVariable("PATH"), ["CAPTURE"] = Root,
            [cacheUrl] = "http://cache.invalid:8080",
            ["RULES_MSBUILD_PROJECT_CACHE_READ_ONLY"] = "1", ["USE_BAZEL_VERSION"] = null,
            ["RULES_MSBUILD_CONTAINER_IMAGE"] = null, [variant] = null, [arch] = null, [acquisition] = null, [socket] = null, [allowHttp] = null
        };
        string[] Capture(params string[] command)
        {
            var result = Run("bash", [PathOf("repo", script), .. command], Root, env);
            result.Check();
            return File.ReadAllLines(PathOf("args"));
        }
        string Reject()
        {
            var result = Run("bash", [PathOf("repo", script), "true"], Root, env);
            Assert.Equal(2, result.Code);
            return result.Stderr;
        }

        Assert.Contains("build-apple-container-image.sh", Reject());
        Write("repo/.cache/apple-container/arm64/image.ref", pin + "\n");
        var args = Capture("printf", "done");
        Assert.Contains("--rm", args);
        Assert.Contains(cacheUrl + "=http://cache.invalid:8080", args);
        Assert.Contains("USE_BAZEL_VERSION=", args);
        Assert.Contains(pin, args);
        Assert.DoesNotContain("--rosetta", args);
        var guest = Read("guest");
        Assert.Contains("export RULES_MSBUILD_TAR=/usr/bin/bsdtar", guest);
        Assert.DoesNotContain("apt-get", guest);
        foreach (var option in new[] { "--masked-path", "--read-only-path" })
        {
            var offset = Array.IndexOf(args, option);
            Assert.True(offset > 0);
            Assert.Equal("NONE", args[offset + 1]);
        }
        Assert.Contains(args, arg => arg.EndsWith(":/src:ro", StringComparison.Ordinal));

        env[variant] = "unknown";
        Assert.Contains(variant, Reject());
        foreach (string tier in new[] { "managed", "native" })
        {
            env[variant] = tier;
            Assert.Contains("build-apple-container-image.sh", Reject());
            string tierPin = pin.Replace("-dev@", $"-{tier}-dev@", StringComparison.Ordinal);
            Write($"repo/.cache/apple-container/arm64/{tier}/image.ref", tierPin + "\n");
            Assert.Contains(tierPin, Capture("true"));
        }
        env[variant] = "full";
        Assert.Contains(pin, Capture("true"));
        env["RULES_MSBUILD_CONTAINER_IMAGE"] = "custom:amd64";
        env[arch] = "amd64";
        Assert.Contains("--rosetta", Capture("true"));
        env[arch] = null;
        env["RULES_MSBUILD_CONTAINER_IMAGE"] = null;
        env[acquisition] = PathOf("downloads");
        var acquired = Capture("true");
        Assert.Contains(PathOf("downloads") + ":/acquisition", acquired);
        Assert.Contains(acquisition + "=1", acquired);
        Assert.Contains("export BAZELISK_HOME=/acquisition/bazelisk", Read("guest"));
        Assert.Contains("ln -s /acquisition/downloads .cache/downloads", Read("guest"));
        env[acquisition] = null;
        env["USE_BAZEL_VERSION"] = "9.4.0";
        var version = Capture("true");
        var index = Array.IndexOf(version, "USE_BAZEL_VERSION=9.4.0");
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
            Run("bash", ["-eu", "-c", configuration], Root, env).Check();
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
