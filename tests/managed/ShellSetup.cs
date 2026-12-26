using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

public sealed class ShellSetup : ToolFixture
{
    private readonly Dictionary<string, string?> environment = [];
    private readonly Dictionary<string, string> hashes = [];
    private string Log => Read("log");

    private static string? Locate(string name) => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator).Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists);

    private void Script(string name, string source)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        Write(name, "#!/bin/sh\nset -eu\n" + source + "\n");
        File.SetUnixFileMode(PathOf(name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public static bool Posix => !OperatingSystem.IsWindows();

    public ShellSetup()
    {
        Write(".bazelversion", "9.3.3\n");
        Directory.CreateDirectory(PathOf("scripts"));
        foreach (var script in new[] { "setup.sh", "env.sh", "tooling.sh", "dotnet.sh", "check.sh", "bazel-launcher.sh" })
            File.Copy(Path.Combine(Repository, "scripts", script), PathOf("scripts", script));

        void Link(string name) => File.CreateSymbolicLink(PathOf("commands", name),
            Locate(name) ?? throw new FileNotFoundException($"Missing prerequisite: {name}"));
        Directory.CreateDirectory(PathOf("commands"));
        foreach (var command in new[] { "bash", "dirname", "mkdir", "cat", "mv", "rm", "cp", "chmod", "mktemp", "tar", "gzip" })
            Link(command);
        Script("commands/uname", """case "$1" in -s) echo "${BOOTSTRAP_OS:-Linux}";; -m) echo "${BOOTSTRAP_ARCH:-x86_64}";; esac""");
        if (Locate("sha256sum") != null)
            Link("sha256sum");
        else
        {
            Link("shasum");
            Script("commands/sha256sum", "exec shasum -a 256 \"$@\"");
        }
        Script("commands/curl", """
            echo download >> "$BOOTSTRAP_LOG"
            while [ "$#" -gt 0 ]; do
                case "$1" in https://*) source="${1#https://fixture/}";; --output) shift; output="$1";; esac
                shift
            done
            cp "$BOOTSTRAP_FIXTURE/$source" "$output"
            """);
        foreach (var python in new[] { "python", "python3" })
            Script("commands/" + python, "echo forbidden >> \"$BOOTSTRAP_LOG\"; exit 97");

        using (var stream = new GZipStream(File.Create(PathOf("sdk.tar.gz")), CompressionMode.Compress))
        using (var tar = new TarWriter(stream))
        using (var binary = new MemoryStream("#!/bin/sh\necho dotnet >> \"$BOOTSTRAP_LOG\"\n"u8.ToArray()))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "dotnet")
            {
                Mode = (UnixFileMode)0x1ed, // 0755
                DataStream = binary
            });
        }
        Write("bazel", "#!/bin/sh\nexit 0\n");
        string Pin(string name, string file)
        {
            hashes[name] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PathOf(file))));
            return $"{name}_version=test\n{name}_url=https://fixture/{file}\n{name}_sha256={hashes[name]}\n";
        }
        Write("scripts/toolchain-pins.sh", Pin("dotnet", "sdk.tar.gz") + Pin("bazelisk", "bazel"));
        environment["PATH"] = PathOf("commands");
        environment["BOOTSTRAP_FIXTURE"] = Root;
        environment["BOOTSTRAP_LOG"] = PathOf("log");
        foreach (var name in new[] { "RULES_MSBUILD_DOTNET_ROOT", "RULES_MSBUILD_BAZEL", "RULES_MSBUILD_CONTAINER_PREBUILT", "RULES_MSBUILD_TAR", "RULES_MSBUILD_NATIVE_TOOLING" })
            environment[name] = null;
    }

    private void Setup(string? error = null)
    {
        var result = Run("/bin/bash", ["scripts/setup.sh", "--toolchain-only"], Root, environment);
        Assert.True((result.Code == 0) == (error == null), result.Stdout + result.Stderr);
        if (error != null)
            Assert.Contains(error, result.Stderr);
    }

    [Fact(SkipUnless = nameof(Posix), Skip = "POSIX fake tools. Windows setup has a separate native gate.")]
    public void NativeToolingReceivesRepositoryAndArgumentsWithoutSdk()
    {
        Script("native tooling", """
            test "$1" -ef "$BOOTSTRAP_FIXTURE"
            shift
            printf '%s\n' "$@" >> "$BOOTSTRAP_LOG"
            """);
        environment["RULES_MSBUILD_NATIVE_TOOLING"] = PathOf("native tooling");
        var result = Run("/bin/bash", ["scripts/tooling.sh", "check", "--toolchain-only"], Root, environment);
        Assert.Equal(0, result.Code);
        Assert.Equal("check\n--toolchain-only\n", Log);
    }

    [Fact(SkipUnless = nameof(Posix), Skip = "POSIX fake tools. Windows setup has a separate native gate.")]
    public void InterruptedDownloadAndExtractionRemovePartialFiles()
    {
        var curl = Read("commands/curl");
        Script("commands/curl", "kill -TERM \"$PPID\"");
        Assert.Equal(143, Run("/bin/bash", ["scripts/setup.sh"], Root, environment).Code);
        Assert.Empty(Directory.EnumerateFiles(PathOf(".cache/downloads")));

        Write("commands/curl", curl);
        Script("commands/extract", "kill -TERM \"$PPID\"");
        environment["RULES_MSBUILD_TAR"] = PathOf("commands/extract");
        Assert.Equal(143, Run("/bin/bash", ["scripts/setup.sh"], Root, environment).Code);
        Assert.Empty(Directory.EnumerateDirectories(PathOf(".tools"), "dotnet.*"));
    }

    [Fact(SkipUnless = nameof(Posix), Skip = "POSIX fake tools. Windows setup has a separate native gate.")]
    public void InstallsVerifiedToolsAndRepeatSkipsDownload()
    {
        Setup();
        foreach (var file in new[] { ".tools/dotnet/dotnet", ".tools/bin/bazelisk" })
            Assert.Equal(0, Run("/bin/bash", ["-c", "test -x \"$1\"", "check", PathOf(file)]).Code);
        foreach (var (name, hash) in hashes)
            Assert.Equal(hash, Read($".tools/{name}.sha256").Trim());
        Setup();
        Assert.Equal(2, Log.Split('\n').Count(line => line == "download"));
        Assert.DoesNotContain("forbidden", Log);
    }

    [Fact(SkipUnless = nameof(Posix), Skip = "POSIX fake tools. Windows setup has a separate native gate.")]
    public void BinaryChecksumMarkerIsAccepted()
    {
        File.Delete(PathOf("commands/shasum"));
        var command = Locate("sha256sum") is { } checksum ? $"\"{checksum}\"" : $"\"{Locate("shasum")}\" -a 256";
        Script("commands/shasum", $$"""
            shift 2
            digest=$({{command}} "$1")
            printf "%s *%s\n" "${digest%% *}" "$1"
            """);
        Setup();
        Assert.Equal(2, Log.Split('\n').Count(line => line == "download"));
    }

    [Fact(SkipUnless = nameof(Posix), Skip = "POSIX fake tools. Windows setup has a separate native gate.")]
    public void CorruptDownloadIsRejectedBeforeInstall()
    {
        Script("must-not-extract", "echo extractor >> \"$BOOTSTRAP_LOG\"; exit 99");
        environment["RULES_MSBUILD_TAR"] = PathOf("must-not-extract");
        Write("sdk.tar.gz", "corrupt");
        Setup("Checksum mismatch for dotnet");
        Assert.False(Path.Exists(PathOf(".tools/dotnet")));
        Assert.False(Path.Exists(PathOf(".cache/downloads", hashes["dotnet"])));
        Assert.DoesNotContain("dotnet", Log);
        Assert.DoesNotContain("extractor", Log);
    }

    [Fact(SkipUnless = nameof(Posix), Skip = "POSIX fake tools. Windows setup has a separate native gate.")]
    public void ExplicitArchiveExtractorReceivesVerifiedSdk()
    {
        Script("archive extractor", $"echo extractor >> \"$BOOTSTRAP_LOG\"; exec \"{Locate("tar")}\" \"$@\"");
        environment["RULES_MSBUILD_TAR"] = PathOf("archive extractor");
        Setup();
        Assert.Single(Log.Split('\n'), line => line == "extractor");
        Assert.True(File.Exists(PathOf(".tools/dotnet/dotnet")));
    }

    [Fact(SkipUnless = nameof(Posix), Skip = "POSIX fake tools. Windows setup has a separate native gate.")]
    public void MissingExplicitArchiveExtractorFailsClearly()
    {
        environment["RULES_MSBUILD_TAR"] = PathOf("missing-extractor");
        Setup("Missing prerequisite: " + PathOf("missing-extractor"));
    }

    [Fact(SkipUnless = nameof(Posix), Skip = "POSIX fake tools. Windows setup has a separate native gate.")]
    public void MacOsBootstrapUsesPortableExtractionAndChecksums()
    {
        environment["BOOTSTRAP_OS"] = "Darwin";
        environment["BOOTSTRAP_ARCH"] = "arm64";
        Setup();
        Assert.True(File.Exists(PathOf(".tools/dotnet/dotnet")));
        Assert.True(File.Exists(PathOf(".tools/bin/bazelisk")));
    }
}
