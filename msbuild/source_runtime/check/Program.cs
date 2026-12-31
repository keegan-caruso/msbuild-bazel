using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

if (args is not [var version, var rid, var commit, var count])
{
    throw new ArgumentException("Expected framework version, runtime identifier, commit and managed count");
}

const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
var shared = $"shared/Microsoft.NETCore.App/{version}/";
var modes = new Dictionary<string, UnixFileMode>();
var hashes = new Dictionary<string, string>();
foreach (var line in File.ReadLines("layout.inventory"))
{
    var split = line.IndexOf(' ');
    if (split == 64)
    {
        // Inventory digests are followed by two spaces and ./path.
        hashes.Add(line[68..], line[..64]);
    }
    else
    {
        modes.Add(line[(split + 1)..], (UnixFileMode)Convert.ToInt32(line[..split], 8) & execute);
    }
}

var members = new HashSet<string>();
var binaries = new HashSet<string>();
using var stream = File.OpenRead("runtime.tar.gz");
using var gzip = new GZipStream(stream, CompressionMode.Decompress);
using var archive = new TarReader(gzip);
JsonElement manifest = default;
while (archive.GetNextEntry() is { } entry)
{
    var directory = entry.EntryType == TarEntryType.Directory;
    var name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
    if (directory && name.EndsWith('/')) name = name[..^1];
    if (directory && entry.Name is "." or "./") name = ".";
    Require((name == "." && directory) || !name.Contains('\\') && name.Split('/').All(part => part is not ("" or "." or "..")), entry.Name);
    Require(members.Add(name), "Duplicate member " + name);
    Require(name != "sdk" && !name.StartsWith("sdk/", StringComparison.Ordinal), "Unexpected SDK payload");
    Require((entry.Mode & (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0,
        "Writable runtime entry " + name);
    if (directory) continue;
    Require(entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile, "Unexpected entry type " + name);
    Require(modes.Remove(name, out var mode) && (entry.Mode & execute) == mode, "Unexpected path or mode " + name);
    if (name == "dotnet") Require(mode != 0, "Runtime host is not executable");
    using var data = entry.DataStream ?? Stream.Null;
    byte[] actual;
    if (name == "source-runtime.json")
    {
        using var buffer = new MemoryStream();
        data.CopyTo(buffer);
        var json = buffer.ToArray();
        manifest = JsonSerializer.Deserialize<JsonElement>(json);
        actual = SHA256.HashData(json);
    }
    else if (name.StartsWith(shared, StringComparison.Ordinal) && name.EndsWith(".dll", StringComparison.Ordinal))
    {
        using var buffer = new MemoryStream();
        data.CopyTo(buffer);
        buffer.Position = 0;
        using var pe = new PEReader(buffer);
        var headers = pe.PEHeaders;
        Require(headers.CorHeader?.ManagedNativeHeaderDirectory.Size == 0, "Expected IL assembly " + name);
        Require(headers.PEHeader?.CertificateTableDirectory.Size == 0, "Unexpected Authenticode signature " + name);
        actual = SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
    }
    else
    {
        actual = SHA256.HashData(data);
    }
    Require(hashes.Remove(name, out var hash) && Convert.ToHexStringLower(actual) == hash, "Content mismatch " + name);
    if (name.EndsWith(".dll", StringComparison.Ordinal) || name.EndsWith(".so", StringComparison.Ordinal) || name == "dotnet" || name == shared + "createdump")
    {
        binaries.Add(name);
    }
}
Require(modes.Count == 0 && hashes.Count == 0, "Archive omits layout files");
Require(manifest.GetProperty("framework").GetString() == version &&
        manifest.GetProperty("platform").GetString() == rid &&
        manifest.GetProperty("sourceCommit").GetString() == commit &&
        !manifest.GetProperty("signed").GetBoolean() && !manifest.GetProperty("readyToRun").GetBoolean(), "Source identity mismatch");

var managed = manifest.GetProperty("managed").EnumerateObject().Select(item => shared + item.Name).ToArray();
var native = manifest.GetProperty("native").EnumerateObject().Select(item => item.Value.GetProperty("path").GetString()!).ToArray();
Require(managed.Length == int.Parse(count) && native.Length == 16 && binaries.Count == managed.Length + native.Length &&
        binaries.SetEquals(managed.Concat(native)), "Unexpected runtime binary membership");
Require(binaries.IsSupersetOf(["dotnet", $"host/fxr/{version}/libhostfxr.so", shared + "libhostpolicy.so",
    shared + "System.Private.CoreLib.dll", shared + "libcoreclr.so", shared + "libclrjit.so"]), "Missing runtime components");
Console.WriteLine($"Verified {rid} {version} package against layout: {managed.Length} managed and {native.Length} native binaries");

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}
