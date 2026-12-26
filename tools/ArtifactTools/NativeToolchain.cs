using System.Formats.Tar;
using System.IO.Compression;

namespace RulesMSBuild.ArtifactTools;

internal sealed record NativeToolchainRequest(string Archive, string ArchiveSha256, string Output);

internal static class NativeToolchain
{
    internal static void Extract(NativeToolchainRequest request)
    {
        Checksums.RequireSha256Hex(request.ArchiveSha256, "Invalid native toolchain archive SHA-256");
        Checksums.VerifyFileSha256(request.Archive, request.ArchiveSha256, "Native toolchain archive differs from locked SHA-256");

        Directory.CreateDirectory(request.Output);
        using var input = File.OpenRead(request.Archive);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        TarFile.ExtractToDirectory(gzip, request.Output, overwriteFiles: false);
        if (!Directory.Exists(Path.Combine(request.Output, "usr")) || !Directory.Exists(Path.Combine(request.Output, "etc")))
        {
            throw new InvalidDataException("Native toolchain archive must contain usr and etc directories");
        }
    }
}
