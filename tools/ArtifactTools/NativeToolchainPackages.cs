using System.Diagnostics;
using System.Formats.Tar;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace RulesMSBuild.ArtifactTools;

internal sealed record NativeToolchainPackage(string Name, string Archive, string Sha256, string LicensePath);
internal sealed record NativeToolchainPackagesRequest(
    NativeToolchainPackage[] Packages,
    string? Manifest,
    string Output,
    Dictionary<string, string>? Symlinks = null,
    string[]? ExcludePrefixes = null,
    string? Archive = null,
    Dictionary<string, string>? ArchiveSymlinks = null,
    string[]? ArchiveEmptyDirs = null,
    Dictionary<string, string>? ArchiveFiles = null,
    string? CaCertificatesBundle = null,
    Dictionary<string, string>? ExportFiles = null);

internal static class NativeToolchainPackages
{
    internal static void Assemble(NativeToolchainPackagesRequest request)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("Native AOT package assembly currently requires Linux");
        }

        AssembleLinux(request);
    }

    [SupportedOSPlatform("linux")]
    private static void AssembleLinux(NativeToolchainPackagesRequest request)
    {
        var complete = request.Manifest is null;
        var excluded = (request.ExcludePrefixes ?? []).Select(Staging.Safe).ToArray();
        if (!complete && excluded.Length != 0)
        {
            throw new InvalidDataException("Native toolchain manifest and excluded directories are mutually exclusive");
        }
        var retained = complete ? [] : File.ReadAllLines(request.Manifest!).Where(line => line.Length > 0).ToArray();
        if (!complete && (retained.Length == 0 || !retained.SequenceEqual(retained.Order(StringComparer.Ordinal), StringComparer.Ordinal) || retained.Distinct(StringComparer.Ordinal).Count() != retained.Length))
        {
            throw new InvalidDataException("Native toolchain file manifest must be nonempty, sorted and unique");
        }

        foreach (var path in retained)
        {
            Staging.Safe(path);
            if (!path.StartsWith("usr/", StringComparison.Ordinal) && !path.StartsWith("etc/", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Native toolchain files must be under usr or etc: " + path);
            }
        }

        if (request.Packages.Length == 0 || request.Packages.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != request.Packages.Length)
        {
            throw new InvalidDataException("Native toolchain packages must be nonempty and uniquely named");
        }

        var selected = retained.ToHashSet(StringComparer.Ordinal);
        var copied = new HashSet<string>(StringComparer.Ordinal);
        var notices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in request.Packages)
        {
            var path = Staging.Safe(package.LicensePath);
            while (path.Length != 0)
            {
                notices.Add(path);
                path = Path.GetDirectoryName(path) ?? "";
            }
        }
        var output = Path.GetFullPath(request.Output);
        Directory.CreateDirectory(output);
        foreach (var package in request.Packages)
        {
            Staging.Safe(package.Name);
            Staging.Safe(package.LicensePath);
            Checksums.RequireSha256Hex(package.Sha256, "Invalid SHA-256 for native package " + package.Name);
            Checksums.VerifyFileSha256(package.Archive, package.Sha256, "Native package differs from locked SHA-256: " + package.Name);

            ReadPackage(package, entry => CopySelected(entry, output, selected, copied, complete, excluded, notices));
        }

        if (!copied.SetEquals(selected))
        {
            throw new InvalidDataException("Native toolchain packages omit manifest files: " + string.Join(", ", selected.Except(copied).Take(8)));
        }

        foreach (var (relative, target) in request.Symlinks ?? [])
        {
            Staging.Safe(relative);
            Staging.Safe(target);
            if (!relative.StartsWith("usr/", StringComparison.Ordinal) && !relative.StartsWith("etc/", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Native toolchain aliases must be under usr or etc: " + relative);
            }
            var destination = Path.Combine(output, relative);
            var parent = Path.GetDirectoryName(destination)!;
            EnsureDirectory(output, parent);
            if (File.Exists(destination) || Directory.Exists(destination) || new FileInfo(destination).LinkTarget is not null)
            {
                throw new InvalidDataException("Duplicate native toolchain alias: " + relative);
            }
            File.CreateSymbolicLink(destination, Path.GetRelativePath(parent, Path.Combine(output, target)));
            copied.Add(relative);
        }

        foreach (var package in request.Packages)
        {
            if (!File.Exists(Path.Combine(output, package.LicensePath)))
            {
                throw new InvalidDataException("Native package copyright notice is missing: " + package.Name);
            }
        }

        var physicalRoot = PathResolution.RealPath(output);
        foreach (var relative in copied)
        {
            var path = Path.Combine(output, relative);
            if (new FileInfo(path).LinkTarget is not null)
            {
                NativeToolchainArchive.ResolveContainedLink(physicalRoot, path);
            }
            else if (relative.EndsWith(".so", StringComparison.Ordinal))
            {
                RewriteLinkerScript(path);
            }
        }

        if (!Directory.Exists(Path.Combine(output, "usr")) || !Directory.Exists(Path.Combine(output, "etc")))
        {
            throw new InvalidDataException("Native toolchain packages must produce usr and etc directories");
        }
        foreach (var (relativeSource, destination) in request.ExportFiles ?? [])
        {
            var safeSource = Staging.Safe(relativeSource);
            var sourcePath = Path.Combine(output, safeSource);
            if (!File.Exists(sourcePath))
            {
                throw new InvalidDataException("Missing exported native toolchain file: " + safeSource);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
            File.Copy(sourcePath, destination, overwrite: true);
            File.SetUnixFileMode(destination, File.GetUnixFileMode(sourcePath));
        }
        var extras = new NativeToolchainArchiveExtras(
            request.ArchiveSymlinks,
            request.ArchiveEmptyDirs,
            request.ArchiveFiles,
            request.CaCertificatesBundle);
        if (request.Archive is not null)
        {
            NativeToolchainArchive.Write(output, request.Archive, extras);
        }
        else if (extras.HasAny)
        {
            throw new InvalidDataException("Native toolchain archive extras require archive output");
        }
    }

    private static void ReadPackage(NativeToolchainPackage package, Action<TarEntry> copy)
    {
        var decoder = Environment.GetEnvironmentVariable("RULES_MSBUILD_DEB_DECODER");
        if (string.IsNullOrEmpty(decoder))
        {
            throw new InvalidDataException("Native package assembly requires a declared Debian package decoder");
        }

        // Require the outer ar container and decode its data member (xz, gzip or
        // zstd) to stdout. Only TarReader and CopySelected see filesystem paths.
        var extract = new ProcessStartInfo(Path.GetFullPath(decoder)) { RedirectStandardOutput = true, RedirectStandardError = true };
        extract.ArgumentList.Add("x");
        extract.ArgumentList.Add("-so");
        extract.ArgumentList.Add("-t*.Ar");
        extract.ArgumentList.Add(Path.GetFullPath(package.Archive));
        extract.ArgumentList.Add("data.tar");
        using var process = Process.Start(extract) ?? throw new InvalidDataException("Could not start native package decoder");
        var errorTask = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.BaseStream;
        string error;
        var found = false;
        try
        {
            using var tar = new TarReader(output, leaveOpen: true);
            while (tar.GetNextEntry() is { } entry)
            {
                found = true;
                copy(entry);
            }
            // TarReader stops at the end marker. Drain padding before checking decoder integrity.
            output.CopyTo(Stream.Null);
            process.WaitForExit();
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Could not read native package " + package.Name + ": " + ex.Message, ex);
        }
        finally
        {
            if (!process.HasExited)
            {
                ProcessRunner.TryKillTree(process);
                output.Dispose();
                process.WaitForExit();
            }
            error = errorTask.GetAwaiter().GetResult();
        }
        if (process.ExitCode != 0 || !found)
        {
            throw new InvalidDataException("Could not read native package " + package.Name + ": " + error);
        }
    }

    private static void RewriteLinkerScript(string path)
    {
        // Packages merge /lib into usr/lib. Keep absolute references in the declared sysroot.
        ReadOnlySpan<byte> header = "/* GNU ld script"u8;
        Span<byte> prefix = stackalloc byte[header.Length];
        using (var stream = File.OpenRead(path))
        {
            if (stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false) != prefix.Length || !prefix.SequenceEqual(header))
            {
                return;
            }
        }
        var script = File.ReadAllText(path);
        var rewritten = Regex.Replace(script, @"(?<=^|[\s(,])/lib/", "/usr/lib/");
        if (rewritten != script)
        {
            File.WriteAllText(path, rewritten);
        }
    }

    [SupportedOSPlatform("linux")]
    private static void CopySelected(TarEntry entry, string output, HashSet<string> selected, HashSet<string> copied, bool complete, string[] excluded, HashSet<string> notices)
    {
        var source = (entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name).TrimEnd('/');
        if (source.Length == 0 || source == ".")
        {
            return;
        }

        Staging.Safe(source);
        var relative = Map(source);
        // Ubuntu's merged-/usr root aliases refer to the directory into which
        // those paths are already mapped; do not create a self-referential link.
        if (source is "bin" or "lib" or "sbin" && entry.EntryType == TarEntryType.SymbolicLink)
        {
            if (entry.LinkName != "usr/" + source)
            {
                throw new InvalidDataException("Invalid native package root alias: " + source);
            }
            if (complete)
            {
                EnsureDirectory(output, Path.Combine(output, relative));
            }
            return;
        }
        if (!notices.Contains(relative) && excluded.Any(prefix => relative == prefix || relative.StartsWith(prefix + "/", StringComparison.Ordinal)))
        {
            return;
        }
        if (entry.EntryType == TarEntryType.Directory)
        {
            if (complete && (relative is "usr" or "etc" || relative.StartsWith("usr/", StringComparison.Ordinal) || relative.StartsWith("etc/", StringComparison.Ordinal)))
            {
                EnsureDirectory(output, Path.Combine(output, relative));
            }
            return;
        }
        if (complete && (relative.StartsWith("usr/", StringComparison.Ordinal) || relative.StartsWith("etc/", StringComparison.Ordinal)))
        {
            selected.Add(relative);
        }
        if (!selected.Contains(relative))
        {
            return;
        }

        var destination = Path.Combine(output, relative);
        var parent = Path.GetDirectoryName(destination)!;
        EnsureDirectory(output, parent);
        if (File.Exists(destination) || Directory.Exists(destination) || new FileInfo(destination).LinkTarget is not null)
        {
            throw new InvalidDataException("Duplicate native toolchain package file: " + relative);
        }

        if (entry.EntryType == TarEntryType.SymbolicLink)
        {
            var link = entry.LinkName ?? throw new InvalidDataException("Native package link lacks a target: " + relative);
            var rawTarget = link.StartsWith("/", StringComparison.Ordinal)
                ? link.TrimStart('/')
                : Path.GetRelativePath("/__pkgroot__", Path.GetFullPath(Path.Combine("/__pkgroot__", Path.GetDirectoryName(source)!, link))).Replace(Path.DirectorySeparatorChar, '/');
            if (rawTarget is ".." || rawTarget.StartsWith("../", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Native package link escapes its root: " + relative);
            }

            var target = Path.Combine(output, Map(rawTarget));
            File.CreateSymbolicLink(destination, Path.GetRelativePath(parent, target));
        }
        else if (entry.EntryType == TarEntryType.HardLink)
        {
            var link = entry.LinkName ?? throw new InvalidDataException("Native package hardlink lacks a target: " + relative);
            var target = Map(Staging.Safe(link.StartsWith("./", StringComparison.Ordinal) ? link[2..] : link));
            File.Copy(Path.Combine(output, target), destination);
        }
        else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
        {
            using var file = File.Create(destination);
            if (entry.DataStream is { } data)
            {
                data.CopyTo(file);
            }
            else if (entry.Length != 0)
            {
                throw new InvalidDataException("Native package file lacks data: " + relative);
            }
            file.Close();
            File.SetUnixFileMode(destination, entry.Mode);
        }
        else
        {
            throw new InvalidDataException("Unsupported native package entry type: " + entry.EntryType);
        }

        copied.Add(relative);
    }

    private static void EnsureDirectory(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var current = root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (new DirectoryInfo(current).LinkTarget is not null)
            {
                throw new InvalidDataException("Native package would write through a directory link: " + current);
            }

            Directory.CreateDirectory(current);
        }
    }

    private static string Map(string path)
    {
        var pieces = path.Split('/', 2);
        return pieces[0] is "bin" or "lib" or "sbin" ? "usr/" + path : path;
    }
}
