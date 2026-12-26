using System.Security.Cryptography;

namespace RulesMSBuild;

// Streaming SHA-256/SHA-512 helpers shared across GraphBuild and ProjectSync.
// Callers choose lowercase (graph contracts, archives) or uppercase (nuget.lock.json).
internal static class FileDigests
{
    private const int CopyBufferSize = 81920;

    internal static string Sha256Lower(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static string Sha256Lower(string path, out long bytes)
    {
        using var stream = File.OpenRead(path);
        bytes = stream.Length;
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static string Sha256Upper(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static (string Sha256Lower, string Sha512Base64) Sha256And512Lower(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        var buffer = new byte[CopyBufferSize];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            sha256.AppendData(buffer, 0, read);
            sha512.AppendData(buffer, 0, read);
        }
        return (Convert.ToHexStringLower(sha256.GetHashAndReset()), Convert.ToBase64String(sha512.GetHashAndReset()));
    }

    internal static string CopyAndSha256Lower(string source, string destination) =>
        CopyAndSha256Lower(source, destination, out _);

    internal static string CopyAndSha256Lower(string source, string destination, out int unixMode) =>
        Convert.ToHexStringLower(CopyAndSha256Bytes(source, destination, out unixMode));

    internal static string CopyAndSha256Upper(string source, string destination) =>
        Convert.ToHexString(CopyAndSha256Bytes(source, destination, out _));

    internal static (string Sha256Lower, string Sha512Base64) CopyAndSha256And512Lower(string source, string destination)
    {
        var sourceMode = OperatingSystem.IsWindows() ? (UnixFileMode)0 : File.GetUnixFileMode(source);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        using (var input = File.OpenRead(source))
        using (var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write))
        {
            var buffer = new byte[CopyBufferSize];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                sha256.AppendData(buffer, 0, read);
                sha512.AppendData(buffer, 0, read);
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, sourceMode);
        }
        return (Convert.ToHexStringLower(sha256.GetHashAndReset()), Convert.ToBase64String(sha512.GetHashAndReset()));
    }

    private static byte[] CopyAndSha256Bytes(string source, string destination, out int unixMode)
    {
        var sourceMode = OperatingSystem.IsWindows() ? (UnixFileMode)0 : File.GetUnixFileMode(source);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var input = File.OpenRead(source))
        using (var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write))
        {
            var buffer = new byte[CopyBufferSize];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                sha256.AppendData(buffer, 0, read);
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, sourceMode);
        }
        unixMode = (int)sourceMode;
        return sha256.GetHashAndReset();
    }
}
