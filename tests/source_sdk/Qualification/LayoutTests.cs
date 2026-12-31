using System.Formats.Tar;
using System.IO.Compression;

internal sealed partial class Qualification
{
    // The Bazel analysis tests cover declaration and selection. Exercise the
    // matching positional sdk-layout command here against real tar streams.
    private static void Extract(string artifacts, string root, IEnumerable<string> entries, bool success = true,
        string? link = null, string? target = null, string? error = null, string mode = "full", string packs = "",
        string version = "", string files = "", string directories = "", string omitted = "", string lean = "")
    {
        Directory.CreateDirectory(root);
        using (var file = File.Create(Combine(root, "sdk.tar.gz")))
        using (var stream = new GZipStream(file, CompressionLevel.Fastest))
        using (var tar = new TarWriter(stream))
        {
            foreach (var name in entries)
            {
                using var data = new MemoryStream("payload"u8.ToArray());
                if (name.EndsWith('/'))
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name) { Mode = (UnixFileMode)493 });
                else if (name == link)
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target! });
                else
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
            }
        }
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, UseShellExecute = false
        };
        start.Environment.Clear();
        foreach (var arg in new[] { artifacts, "sdk-layout", "sdk.tar.gz", "layout", mode, packs, version, files, directories, omitted, lean })
            start.ArgumentList.Add(arg);
        var result = Execute(start, 60);
        Require((result.Status == 0) == success && (error == null || result.Errors.Contains(error)), root + "\n" + result.Log);
    }

    private static void TestLayouts(string root)
    {
        const string version = "11.0.100";
        const string sdk = "sdk/" + version + "/";
        string[] tools = ["DotnetTools", "FSharp", "Roslyn"];
        string[] framework = ["shared/Microsoft.NETCore.App", "shared/Microsoft.AspNetCore.App"];
        string Work() => Combine(root, GetRandomFileName());

        var artifacts = Env("RULES_MSBUILD_ARTIFACTTOOLS", "");
        if (artifacts.Length == 0)
        {
            // Standalone self-test uses the same SDK as the qualification driver.
            var output = Work();
            new Qualification().Run(Rules, ["build", "tools/ArtifactTools/ArtifactTools.csproj", "--artifacts-path",
                output, "-c", "Release", "-o", Combine(output, "app"), "-p:UseSharedCompilation=false", "-p:NuGetAudit=false"],
                executable: Environment.ProcessPath!);
            artifacts = Combine(output, "app/ArtifactTools.dll");
        }

        var directories = string.Join(" ", tools);
        string[] excluded = ["packs/AOT", sdk + "FSharp", sdk + "DotnetTools"];

        foreach (var mutation in new[] { "valid", "case", "missing", "extra", "hidden", "hidden-file" })
        {
            var work = Work();
            List<string> paths = ["packs/Ref/payload"];
            if (mutation != "missing") paths.Add(mutation == "case" ? "packs/ilcompiler/payload" : "packs/ILCompiler/payload");
            if (mutation == "extra") paths.Add("packs/NewPack/payload");
            if (mutation == "hidden") paths.Add("packs/.hidden/payload");
            if (mutation == "hidden-file") paths.Add("packs/.hidden");
            Extract(artifacts, work, paths, mutation == "valid", packs: "Ref ILCompiler");
            Require(File.ReadAllText(Combine(work, "layout/packs/Ref/payload")) == "payload", "Missing reference pack");
            if (mutation == "missing")
            {
                var full = Combine(work, "full");
                Extract(artifacts, full, paths);
            }
        }
        foreach (var extra in new[] { "", "shared/.hidden", "shared/.hidden/payload" })
        {
            var work = Work();
            var paths = framework.Select(x => x + "/payload").ToList();
            if (extra != "") paths.Add(extra);
            Extract(artifacts, work, paths, extra == "", mode: "split");
        }
        foreach (var (prefix, missing) in new[] { ("", false), ("./", false), ("./", true) })
        {
            var work = Work();
            string[] kept = ["packs/Ref", sdk + "Roslyn", .. framework];
            List<string> paths = [prefix + sdk + "MSBuild.dll"];
            foreach (var directory in kept.Concat(excluded))
                if (!missing || directory != "packs/AOT") paths.AddRange([prefix + directory + "/", prefix + directory + "/nested/payload"]);
            Extract(artifacts, work, paths, !missing, mode: "split", packs: "Ref AOT", version: version,
                files: "MSBuild.dll", directories: directories, omitted: string.Join(" ", excluded));
            if (missing) continue;
            foreach (var directory in kept) Require(File.Exists(Combine(work, "layout", directory, "nested/payload")), directory);
            foreach (var directory in excluded) Require(!Directory.EnumerateFileSystemEntries(Combine(work, "layout", directory)).Any(), directory);
        }
        foreach (var broken in new[] { false, true })
        {
            var work = Work();
            const string roslyn = sdk + "Roslyn/task.dll";
            List<string> paths = [sdk + "FSharp/", sdk + "FSharp/payload", sdk + "DotnetTools/", sdk + "DotnetTools/dotnet-format/task.dll", roslyn];
            if (broken) paths.AddRange([framework[0] + "/", framework[1] + "/", "packs/Ref/"]);
            Extract(artifacts, work, paths, !broken, roslyn, "../DotnetTools/dotnet-format/task.dll", broken ? "Broken SDK link" : null,
                broken ? "split" : "full", broken ? "Ref" : "", version, directories: directories, omitted: sdk + "FSharp", lean: broken ? "task.dll" : "");
            if (!broken)
                Require(File.Exists(Combine(work, "layout", roslyn)) &&
                    !File.Exists(Combine(work, "layout", sdk, "FSharp/payload")), "Roslyn links into dotnet-format");
        }
        foreach (var mutation in new[] { "valid", "missing", "extra", "version", "file-directory", "directory-file", "symlink" })
        {
            var work = Work();
            List<string> paths = [sdk + "MSBuild.dll", sdk + ".version", .. tools.Select(x => sdk + x + "/payload")];
            if (mutation == "missing") paths.RemoveAt(0);
            if (mutation == "extra") paths.Add(sdk + ".hidden");
            if (mutation == "version") paths.Add("sdk/12.0.100/payload");
            if (mutation == "file-directory") paths[0] += "/payload";
            if (mutation == "directory-file") paths[2] = sdk + "DotnetTools";
            Extract(artifacts, work, paths, mutation == "valid", mutation == "symlink" ? paths[0] : null, ".version",
                version: version, files: "MSBuild.dll .version", directories: directories);
            if (mutation == "valid")
                foreach (var tool in tools) Require(File.ReadAllText(Combine(work, "layout", sdk, tool, "payload")) == "payload", tool);
        }
    }
}
