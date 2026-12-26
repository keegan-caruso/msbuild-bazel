using System.Security.Cryptography;
using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// Retain the logical contract paths for output verification and publication.
// Only declared generated inputs may redirect to a file in bazel-out.
internal sealed class InputLinks
{
    private readonly Dictionary<string, string> targets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> references = new(StringComparer.Ordinal);
    private readonly HashSet<string> paths = new(StringComparer.Ordinal);

    internal int Count => targets.Count;
    internal IReadOnlyDictionary<string, string> References => references;
    internal bool IsReference(string path) => paths.Contains(path);
    internal bool TryGetValue(string relative, out string target) => targets.TryGetValue(relative, out target!);
    internal void Add(string relative, string target) => targets.Add(relative, target);
    internal void AddReference(string relative, string path)
    {
        references.Add(relative, path);
        paths.Add(path);
    }
}

internal sealed record SandboxInputs(string[] Pairs)
{
    internal InputLinks Links { get; } = new();
}

internal sealed class ContractFiles(string root, string sdk, InputLinks? links = null)
{
    private static readonly JsonSerializerOptions SmallHashOptions = new() { DefaultBufferSize = 256 };

    internal string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    internal string Sdk { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sdk));

    internal static bool IsLink(string path) =>
        new FileInfo(path).LinkTarget is not null ||
        (OperatingSystem.IsWindows() && new DirectoryInfo(path).LinkTarget is not null);

    internal static void RequireRealParents(string root, string fullPath, string diagnosticPath, HashSet<string> checkedPaths)
    {
        for (var current = Path.GetDirectoryName(fullPath); !RelativePathComponents.NativeComparer.Equals(current, root); current = Path.GetDirectoryName(current))
        {
            if (current is null)
            {
                throw new InvalidDataException("Path outside graph root: " + diagnosticPath);
            }
            if (!checkedPaths.Add(current))
            {
                break;
            }
            if (IsLink(current))
            {
                throw new InvalidDataException("Symlinks are not supported in graph contracts: " + diagnosticPath);
            }
        }
    }

    internal static int UnixMode(string path) => OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(path);

    internal static bool IsReadOnlyMode(string path) =>
        !OperatingSystem.IsWindows() &&
        (File.GetUnixFileMode(path) & (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0;

    internal string ResolveInput(string relative) => links is null ? Resolve(relative) : ResolveInputs([relative])[relative];

    internal bool IsExternalReference(string path) =>
        path.StartsWith(Path.Combine(Root, ".graph-refs") + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
        links?.IsReference(path) == true;

    internal bool IsReadOnlyLink(string relative) =>
        links is not null && links.TryGetValue(relative, out var target) && IsReadOnlyMode(target);

    internal string Resolve(string relative)
    {
        if (links?.References.ContainsKey(relative) == true)
        {
            return ResolveInput(relative);
        }
        if (!RelativePathComponents.IsSafeRelative(relative))
        {
            throw new InvalidDataException("Expected a workspace-relative path: " + relative);
        }
        var path = Path.GetFullPath(relative, Root);
        for (string? current = path; !RelativePathComponents.NativeComparer.Equals(current, Root); current = Path.GetDirectoryName(current))
        {
            if (current is null)
            {
                throw new InvalidDataException("Path outside graph root: " + relative);
            }
            if (IsLink(current))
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
        var checkedPaths = new HashSet<string>(RelativePathComponents.NativeComparer) { Root };
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var relative in relatives.Distinct(StringComparer.Ordinal))
        {
            if (!RelativePathComponents.IsSafeRelative(relative))
            {
                throw new InvalidDataException("Expected a workspace-relative path: " + relative);
            }
            var path = Path.GetFullPath(relative, Root);
            if (allowInputLinks && links is not null && links.TryGetValue(relative, out var target))
            {
                if (links.References.TryGetValue(relative, out var generated))
                {
                    path = generated;
                }
                // Only exact Bazel input leaves may be links. Check again after
                // MSBuild, including the target, and never exempt the parent.
                if (new FileInfo(path).LinkTarget != target)
                {
                    throw new InvalidDataException("Sandbox input link changed: " + relative);
                }
                RequireRealParents(Root, path, relative, checkedPaths);
            }
            else
            {
                for (string? current = path; !RelativePathComponents.NativeComparer.Equals(current, Root); current = Path.GetDirectoryName(current))
                {
                    if (current is null)
                    {
                        throw new InvalidDataException("Path outside graph root: " + relative);
                    }
                    if (!checkedPaths.Add(current))
                    {
                        break;
                    }
                    if (IsLink(current))
                    {
                        throw new InvalidDataException("Symlinks are not supported in graph contracts: " + relative);
                    }
                }
            }
            paths.Add(relative, path);
        }
        return paths;
    }

    internal static string Digest(string path)
    {
        using var timing = GraphProfile.Measure("fileHash");
        if (GraphProfile.Enabled)
        {
            // FileInfo.Length on a symbolic link counts the link text.
            var digest = FileDigests.Sha256Lower(path, out var bytes);
            GraphProfile.RecordBytes("fileHash", bytes);
            return digest;
        }
        return FileDigests.Sha256Lower(path);
    }

    internal static string InputDigest(string path) => InputDigest(Digest(path), UnixMode(path));

    internal static string InputDigest(string path, string contentDigest) => InputDigest(contentDigest, UnixMode(path));

    internal static string InputDigest(string contentDigest, int mode) => Hash([contentDigest, OperatingSystem.IsWindows() ? "" :
        (mode & 0x49).ToString(System.Globalization.CultureInfo.InvariantCulture)]);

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
