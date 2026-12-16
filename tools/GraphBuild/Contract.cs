using System.Security.Cryptography;
using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

internal sealed record GraphContract(
    int Version,
    string Entry,
    string SdkVersion,
    Dictionary<string, string> Properties,
    string[] SharedInputs,
    Dictionary<string, ProjectContract> Projects,
    Dictionary<string, string>? DefinitionDigests = null, string[]? Entries = null, string[]? PackageDigests = null, Dictionary<string, string>? ToolProperties = null, RestoreContract? Restore = null, string[]? InputDirectories = null, string[]? TemporaryDirectories = null, Dictionary<string, Dictionary<string, string>>? EntryProperties = null, Dictionary<string, InputTreeContract>? InputTrees = null,
    Dictionary<string, ExternalProject>? ExternalProjects = null, bool StaticGraphRestoreEligible = false, Dictionary<string, string[]>? PartitionReferences = null, bool BatchRestoreEligible = false)
{
    internal bool OwnedOnly
    {
        get; init;
    }

    // Select before validating ownership, computing fingerprints or staging
    // outputs. A Build action must never promise the products of a later Pack.
    internal GraphContract ForTarget(string target)
    {
        if (target is not ("Pack" or "Publish"))
        {
            return this;
        }
        return this with
        {
            Projects = Projects.ToDictionary(pair => pair.Key, pair => pair.Value with
            {
                Configurations = pair.Value.Configurations?.Select(configuration => configuration.ForTarget(target)).ToArray()
            }, StringComparer.Ordinal)
        };
    }
}

internal sealed record InputTreeContract(string[] Files, string[] Directories);

internal sealed record RestoreContract(string[] Inputs, string[] Outputs, string[]? BuildInputs = null);

// Inputs include task reads that evaluation cannot discover. Outputs are owned
// directories or required files relative to the workspace; dependency copies are handled separately.
internal sealed record ProjectContract(string[] Inputs, string[] OutputDirectories,
    bool ReferenceBoundary = false, Dictionary<string, string>? DependencyCopies = null,
    ProjectConfiguration[]? Configurations = null, string[]? OutputFiles = null, string[]? ImplementationDependencies = null, string? CompilerReference = null, Dictionary<string, string>? CompilerReferences = null, bool CompilerReferencesComplete = false, string[]? CompileGlobs = null);

// Selectors match global properties, including an empty value for an absent
// property (for example the outer node of a multi-targeted project).
internal sealed record ProjectConfiguration(Dictionary<string, string> Properties,
    string[] Inputs, string[] OutputDirectories, bool ReferenceBoundary = false,
    Dictionary<string, string>? DependencyCopies = null, string[]? OutputFiles = null, string[]? ImplementationDependencies = null, string? CompilerReference = null, Dictionary<string, string>? CompilerReferences = null, bool CompilerReferencesComplete = false, string[]? CompileGlobs = null,
    string[]? PackOutputFiles = null, string? PublishDirectory = null)
{
    internal ProjectConfiguration ForTarget(string target) => target switch
    {
        "Pack" when PackOutputFiles is { Length: > 0 } => this with
        {
            OutputFiles = (OutputFiles ?? []).Concat(PackOutputFiles).Distinct(StringComparer.Ordinal).ToArray()
        },
        "Publish" when PublishDirectory is not null => this with
        {
            OutputDirectories = [.. OutputDirectories, PublishDirectory]
        },
        _ => this
    };
}

internal sealed class ContractFiles(string root, string sdk, IReadOnlyDictionary<string, string>? links = null)
{
    private static readonly JsonSerializerOptions SmallHashOptions = new() { DefaultBufferSize = 256 };

    internal string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    internal string Sdk { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sdk));
    internal string Normalize(string value) => value.Replace(Root, "/_/workspace", StringComparison.Ordinal)
        .Replace(Sdk, "/_/sdk", StringComparison.Ordinal);

    internal string ResolveInput(string relative) => links is null ? Resolve(relative) : ResolveInputs([relative])[relative];

    internal bool IsExternalReference(string path) =>
        path.StartsWith(Path.Combine(Root, ".graph-refs") + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
        links is SandboxInputs sandbox && sandbox.References.ContainsValue(path);

    internal string Resolve(string relative)
    {
        if (links is SandboxInputs sandbox && sandbox.References.ContainsKey(relative))
        {
            return ResolveInput(relative);
        }
        if (!RelativePathComponents.IsSafeRelative(relative))
        {
            throw new InvalidDataException("Expected a workspace-relative path: " + relative);
        }
        var path = Path.GetFullPath(relative, Root);
        for (var current = path; current != Root; current = Path.GetDirectoryName(current)!)
        {
            if (new FileInfo(current).LinkTarget is not null || new DirectoryInfo(current).LinkTarget is not null)
            {
                throw new InvalidDataException("Symlinks are not supported in graph contracts: " + relative);
            }
        }
        return path;
    }

    // One validation pass checks shared ancestors once. Do not retain this set
    // across execution: final verification must discover newly introduced links.
    internal Dictionary<string, string> ResolveInputs(IEnumerable<string> relatives, bool allowInputLinks = true)
    {
        var checkedPaths = new HashSet<string>(StringComparer.Ordinal) { Root };
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var relative in relatives.Distinct(StringComparer.Ordinal))
        {
            if (!RelativePathComponents.IsSafeRelative(relative))
            {
                throw new InvalidDataException("Expected a workspace-relative path: " + relative);
            }
            var path = Path.GetFullPath(relative, Root);
            var first = path;
            if (allowInputLinks && links is not null && links.TryGetValue(relative, out var target))
            {
                if (links is SandboxInputs sandbox && sandbox.References.TryGetValue(relative, out var generated))
                {
                    path = generated;
                }
                // Only exact Bazel input leaves may be links. Check again after
                // MSBuild, including the target, and never exempt the parent.
                if (new FileInfo(path).LinkTarget != target)
                {
                    throw new InvalidDataException("Sandbox input link changed: " + relative);
                }
                first = Path.GetDirectoryName(path)!;
            }
            for (var current = first; checkedPaths.Add(current); current = Path.GetDirectoryName(current)!)
            {
                if (new FileInfo(current).LinkTarget is not null || new DirectoryInfo(current).LinkTarget is not null)
                {
                    throw new InvalidDataException("Symlinks are not supported in graph contracts: " + relative);
                }
            }
            paths.Add(relative, path);
        }
        return paths;
    }

    internal static string Digest(string path)
    {
        using var timing = GraphProfile.Measure("fileHash");
        using var stream = File.OpenRead(path);
        if (GraphProfile.Enabled)
        {
            // FileInfo.Length on a symbolic link counts the link text.
            GraphProfile.RecordBytes("fileHash", stream.Length);
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static string InputDigest(string path) => Hash([Digest(path), OperatingSystem.IsWindows() ? "" :
        ((int)(File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute))).ToString(System.Globalization.CultureInfo.InvariantCulture)]);

    internal static string Hash(IEnumerable<string> records)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = new HashStream(hash);
        // Preserve the JSON fingerprint format without materializing its string
        // and UTF-8 byte array. Small buffers also serve two-record input digests.
        JsonSerializer.Serialize(stream, records,
            records.TryGetNonEnumeratedCount(out var count) && count <= 2 ? SmallHashOptions : null);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static string TreeDigest(string directory, int parallelism = 1)
    {
        var paths = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal);
        string Record(string path) => RelativePathComponents.LogicalRelative(directory, path) + ":" + InputDigest(path);
        return Hash(parallelism == 1 ? paths.Select(Record) : paths.AsParallel().AsOrdered()
            .WithDegreeOfParallelism(Math.Min(Environment.ProcessorCount, parallelism)).Select(Record));
    }

    private sealed class HashStream(IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => hash.AppendData(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);
        public override void Flush()
        {
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
