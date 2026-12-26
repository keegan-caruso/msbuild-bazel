using System.Buffers;
using System.Security.Cryptography;

namespace RulesMSBuild;

// Streaming SHA-256/SHA-512 helpers shared by the repository tools.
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
        return Sha256And512Lower(stream);
    }

    internal static (string Sha256Lower, string Sha512Base64) Sha256And512Lower(Stream stream, Stream? copyTo = null)
    {
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        var sha256 = Hash(stream, sha512, copyTo);
        return (Convert.ToHexStringLower(sha256), Convert.ToBase64String(sha512.GetHashAndReset()));
    }

    internal static string CopyAndSha256Lower(string source, string destination, out int unixMode)
    {
        unixMode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(source);
        return CopyAndSha256Lower(source, destination, unixMode);
    }

    internal static string CopyAndSha256Lower(string source, string destination, int unixMode) =>
        Convert.ToHexStringLower(CopyAndSha256Bytes(source, destination, unixMode));

    internal static string CopyAndSha256Upper(string source, string destination) =>
        Convert.ToHexString(CopyAndSha256Bytes(source, destination));

    internal static (string Sha256Lower, string Sha512Base64) CopyAndSha256And512Lower(string source, string destination)
    {
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        var sha256 = CopyAndSha256Bytes(source, destination, sha512: sha512);
        return (Convert.ToHexStringLower(sha256), Convert.ToBase64String(sha512.GetHashAndReset()));
    }

    private static byte[] CopyAndSha256Bytes(string source, string destination, int? unixMode = null, IncrementalHash? sha512 = null)
    {
        using var input = File.OpenRead(source);
        // Only remove a destination this call successfully created.
        var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write);
        try
        {
            byte[] digest;
            using (output)
            {
                digest = Hash(input, sha512, output);
            }
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(destination, unixMode is int mode ? (UnixFileMode)mode : File.GetUnixFileMode(source));
            }
            return digest;
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }

    private static byte[] Hash(Stream input, IncrementalHash? sha512, Stream? output = null)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output?.Write(buffer, 0, read);
                sha256.AppendData(buffer, 0, read);
                sha512?.AppendData(buffer, 0, read);
            }
            return sha256.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
