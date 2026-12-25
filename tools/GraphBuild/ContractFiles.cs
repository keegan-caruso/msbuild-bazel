using System.Security.Cryptography;
using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// Retain the logical contract paths for output verification and publication.
// Only declared generated inputs may redirect to a file in bazel-out.
internal sealed class SandboxInputs(string[] pairs) : Dictionary<string, string>(StringComparer.Ordinal)
{
    internal string[] Pairs => pairs;
    internal Dictionary<string, string> References { get; } = new(StringComparer.Ordinal);
}

internal sealed class ContractFiles(string root, string sdk, IReadOnlyDictionary<string, string>? links = null)
{
    private static readonly JsonSerializerOptions SmallHashOptions = new() { DefaultBufferSize = 256 };

    internal string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    internal string Sdk { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sdk));

    internal string ResolveInput(string relative) => links is null ? Resolve(relative) : ResolveInputs([relative])[relative];

    internal bool IsExternalReference(string path) =>
        path.StartsWith(Path.Combine(Root, ".graph-refs") + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
        links is SandboxInputs sandbox && sandbox.References.ContainsValue(path);

    internal bool IsReadOnlyLink(string relative)
    {
        if (OperatingSystem.IsWindows() || links is null || !links.TryGetValue(relative, out var target))
        {
            return false;
        }
        return (File.GetUnixFileMode(target) & (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0;
    }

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

    internal static string InputDigest(string path) => InputDigest(path, Digest(path));

    internal static string InputDigest(string path, string contentDigest) => Hash([contentDigest, OperatingSystem.IsWindows() ? "" :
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
