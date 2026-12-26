using System.Globalization;

namespace RulesMSBuild.ProjectSync;

// An observation belongs to one verification boundary. Do not retain it across
// a Build: unchanged timestamps do not prove unchanged input contents.
internal sealed record FileObservation(string ContentDigest, int Mode)
{
    internal static FileObservation Read(string path) =>
        new(FileDigests.Sha256Lower(path), OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(path));

    internal string Digest => ContentDigest + ":" + (Mode & 511).ToString(CultureInfo.InvariantCulture);
}
