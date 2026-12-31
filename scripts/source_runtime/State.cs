using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal sealed partial class RuntimeSetup
{
    static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    static void Write(string path, object data)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        File.Move(temp, path, true);
    }

    void Save(JsonObject state) => Write(Combine(Output, "setup.json"), state);

    FileStream LockOutput(string kind, bool create)
    {
        string state = Combine(Output, "setup.json");
        bool fresh = false;
        if (!Path.Exists(Output))
        {
            Require(create, "Output directory does not exist: " + Output);
            var parent = Directory.CreateDirectory(GetDirectoryName(Output)!);
            var staging = parent.CreateSubdirectory(".runtime-" + Guid.NewGuid().ToString("N"));
            try
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staging.FullName, (UnixFileMode)448);
                Directory.Move(staging.FullName, Output);
                fresh = true;
            }
            catch (IOException) when (Directory.Exists(Output)) { staging.Delete(); }
        }
        Require(fresh || File.Exists(state), "Refusing to resume an unowned output directory");
        var file = File.Open(Combine(Output, "setup.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (!fresh)
            {
                Saved = Read(state);
                Require((string?)Saved["kind"] == kind && (int?)Saved["version"] == 1, "Output belongs to another workflow");
            }
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    static void StageSource(string destination, string sha256, string source)
    {
        if (File.Exists(destination))
        {
            Require(Digest(destination) == sha256, "Retained download changed");
            return;
        }
        var temp = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            using var input = File.OpenRead(source);
            using var hash = SHA256.Create();
            using (var output = new CryptoStream(File.Open(temp, FileMode.CreateNew), hash, CryptoStreamMode.Write))
                input.CopyTo(output);
            Require(Convert.ToHexStringLower(hash.Hash!) == sha256, "Supplied source archive differs from the pinned source");
            File.Move(temp, destination);
        }
        finally { File.Delete(temp); }
    }

    IEnumerable<string> RulesFiles()
    {
        IEnumerable<string> Walk(string folder)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                string name = GetFileName(path);
                if (Directory.Exists(path) && name.StartsWith("bazel-", StringComparison.Ordinal)) continue;
                Require(new FileInfo(path).LinkTarget == null, "Unexpected link in rules: " + path);
                if (Directory.Exists(path))
                {
                    if (name is ".git" or ".tools" or ".cache" or "artifacts" or "bin" or "obj" or "__pycache__") continue;
                    foreach (var file in Walk(path)) yield return file;
                }
                else if (!name.EndsWith(".pyc", StringComparison.Ordinal)) yield return GetRelativePath(Root, path);
            }
        }
        var paths = Path.Exists(Combine(Root, ".git"))
            ? Run(["git", "ls-files", "-z"], Root).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : Walk(Root);
        foreach (var name in paths.Order(StringComparer.Ordinal))
        {
            var path = Combine(Root, name);
            Require(File.Exists(path) && new FileInfo(path).LinkTarget == null, "Expected an independent rules file: " + name);
            yield return name;
        }
    }

    string RulesIdentity()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var name in RulesFiles())
            hash.AppendData(Encoding.UTF8.GetBytes(name + "\0" + Digest(Combine(Root, name)) + "\n"));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    string Snapshot()
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        string archive = Combine(Output, "rules.tar"), partial = archive + "." + Guid.NewGuid().ToString("N");
        Require(Path.Exists(Combine(Root, ".git")), "Use a Git checkout for setup");
        try
        {
            using (var writer = new TarWriter(File.Open(partial, FileMode.CreateNew), TarEntryFormat.Gnu))
            {
                foreach (var name in RulesFiles())
                {
                    var path = Combine(Root, name);
                    using var stream = File.OpenRead(path);
                    writer.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, name)
                    {
                        Mode = File.GetUnixFileMode(path), DataStream = stream, ModificationTime = DateTimeOffset.UnixEpoch,
                        AccessTime = DateTimeOffset.UnixEpoch, ChangeTime = DateTimeOffset.UnixEpoch,
                    });
                }
            }
            File.Move(partial, archive, true);
            return Digest(archive);
        }
        finally { File.Delete(partial); }
    }

    string FreezeRules()
    {
        string folder = Combine(Output, "rules");
        if (Directory.Exists(folder)) return folder;
        var staging = Directory.CreateDirectory(folder + "." + Guid.NewGuid().ToString("N"));
        try
        {
            using var reader = new TarReader(File.OpenRead(Combine(Output, "rules.tar")));
            while (reader.GetNextEntry() is { } entry)
            {
                Require(entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile &&
                    !IsPathRooted(entry.Name) && !entry.Name.Split('/').Contains(".."), "Invalid member in frozen rules");
                var path = Combine(staging.FullName, entry.Name);
                Directory.CreateDirectory(GetDirectoryName(path)!);
                entry.ExtractToFile(path, false);
            }
            Directory.Move(staging.FullName, folder);
            return folder;
        }
        catch { staging.Delete(true); throw; }
    }
}
