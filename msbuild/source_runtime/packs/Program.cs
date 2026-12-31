using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;

// Generate the developer packs from declared products only. Never inspect
// the running SDK for reference assemblies, native hosts or pack metadata.
const string version = "11.0.1";
const string tfm = "net11.0";
var framework = args[0] == "aspnet" ? "Microsoft.AspNetCore.App" : "Microsoft.NETCore.App";
var destination = Path.Combine(args[1], version);
Directory.CreateDirectory(destination);
var assets = new XElement("FileList",
    new XAttribute("TargetFrameworkIdentifier", ".NETCoreApp"),
    new XAttribute("TargetFrameworkVersion", "11.0"),
    new XAttribute("FrameworkName", framework),
    new XAttribute("Name", args[0] == "aspnet" ? "Microsoft ASP.NET Core" : ".NET Runtime"));
var platform = new List<string>();
switch (args[0])
{
    case "ref":
        var data = Directory.CreateDirectory(Path.Combine(destination, "data"));
        var overrides = File.ReadAllText(args[4]).Replace("${ProductVersion}", version, StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(data.FullName, "PackageOverrides.txt"), overrides);
        using (var selection = JsonDocument.Parse(File.ReadAllBytes(args[3])))
        {
            foreach (var project in selection.RootElement.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                var assembly = project.Value[1].GetString()!;
                if (assembly.StartsWith("System.Private.", StringComparison.Ordinal)) continue;
                var name = Path.GetFileNameWithoutExtension(assembly);
                // Most shims are type forwarders with no separate ref project.
                var shim = project.Name.StartsWith("src/libraries/shims/", StringComparison.Ordinal);
                var folder = shim && name is not ("System" or "System.Data" or "mscorlib")
                    ? project.Value[0].GetString()!
                    : $"artifacts/bin/{name}/ref/Release/" + (shim ? "net11.0-linux" : tfm);
                Copy(Path.Combine(args[2], folder, assembly), "ref/" + tfm, true);
            }
        }
        if (platform.Count != 176) throw new InvalidDataException("Unexpected reference pack membership");
        File.WriteAllLines(Path.Combine(data.FullName, "PlatformManifest.txt"), platform);
        const string analyzers = "analyzers/dotnet/cs";
        var bin = Path.Combine(args[2], "artifacts/bin");
        foreach (var analyzer in Directory.EnumerateFiles(Path.Combine(bin, "microsoft.netcore.app.ref", analyzers), "*.dll").Order(StringComparer.Ordinal))
            Copy(analyzer, analyzers, true);
        Copy(Path.Combine(bin, "Microsoft.Extensions.Logging.Generators.Roslyn4.4/Release/netstandard2.0/Microsoft.Extensions.Logging.Generators.dll"), analyzers, true);
        Copy(Path.Combine(bin, "Microsoft.Extensions.Options.SourceGeneration/Release/netstandard2.0/Microsoft.Extensions.Options.SourceGeneration.dll"), analyzers, true);
        if (assets.Elements().Count() != 184) throw new InvalidDataException("Unexpected analyzer membership");
        assets.Save(Path.Combine(data.FullName, "FrameworkList.xml"));
        break;

    case "aspnet":
        var web = Directory.CreateDirectory(Path.Combine(destination, "data"));
        var packages = new List<string>();
        using (var plan = JsonDocument.Parse(File.ReadAllBytes(args[4])))
        using (var selection = JsonDocument.Parse(File.ReadAllBytes(args[3])))
        {
            foreach (var project in selection.RootElement.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                var assembly = project.Value[1].GetString()!;
                var name = Path.GetFileNameWithoutExtension(assembly);
                var entry = Copy(Path.Combine(args[2], "framework", name, "obj/Release", tfm, "ref", assembly), "ref/" + tfm, true);
                var token = plan.RootElement.GetProperty("members").GetProperty(name).GetProperty("token").GetString();
                if ((string?)entry.Attribute("AssemblyName") != name ||
                    (string?)entry.Attribute("PublicKeyToken") != token ||
                    (string?)entry.Attribute("AssemblyVersion") != version + ".0")
                    throw new InvalidDataException("Unexpected ASP.NET Core assembly identity: " + name);
                // The package supplies MSBuild targets absent from the framework.
                if (name != "Microsoft.Extensions.FileProviders.Embedded") packages.Add($"{name}|{version}");
            }
        }
        if (platform.Count != 132) throw new InvalidDataException("Unexpected shared framework membership");
        packages.Add($"{framework}|{version}");
        File.WriteAllLines(Path.Combine(web.FullName, "PackageOverrides.txt"), packages);
        File.WriteAllLines(Path.Combine(web.FullName, "PlatformManifest.txt"), platform);
        assets.Save(Path.Combine(web.FullName, "FrameworkList.xml"));
        break;

    case "runtime":
        if (args is not [_, _, _, "linux-arm64" or "linux-x64"])
            throw new ArgumentException("Expected a Linux runtime identifier");
        var rid = args[3];
        var nativeDir = $"runtimes/{rid}/native";
        var shared = Path.Combine(args[2], "shared", framework, version);
        foreach (var path in Directory.EnumerateFiles(shared).Order(StringComparer.Ordinal))
        {
            if (path.EndsWith(".dll", StringComparison.Ordinal))
                Copy(path, $"runtimes/{rid}/lib/{tfm}", true);
            else if (path.EndsWith(".so", StringComparison.Ordinal) || Path.GetFileName(path) == "createdump")
                Copy(path, nativeDir, false);
        }
        Copy(Path.Combine(args[2], "host", "fxr", version, "libhostfxr.so"), nativeDir, false);
        if (platform.Count != 181 || assets.Elements().Count() != 196)
            throw new InvalidDataException("Unexpected runtime pack membership");
        Directory.CreateDirectory(Path.Combine(destination, "data"));
        assets.Save(Path.Combine(destination, "data", "RuntimeList.xml"));
        break;

    default:
        throw new ArgumentException("Expected ref, aspnet or runtime");
}

XElement Copy(string source, string directory, bool managed)
{
    var file = Path.GetFileName(source);
    var path = directory + "/" + file;
    Directory.CreateDirectory(Path.Combine(destination, directory));
    File.Copy(source, Path.Combine(destination, path));
    var entry = new XElement("File", new XAttribute("Path", path),
        new XAttribute("Type", managed ? "Managed" : "Native"));
    if (managed)
    {
        var identity = AssemblyName.GetAssemblyName(source);
        var fileVersion = FileVersionInfo.GetVersionInfo(source).FileVersion!;
        entry.Add(new XAttribute("AssemblyName", identity.Name!),
            new XAttribute("AssemblyVersion", identity.Version!),
            new XAttribute("FileVersion", fileVersion),
            new XAttribute("PublicKeyToken", Convert.ToHexStringLower(identity.GetPublicKeyToken()!)));
        if (directory.StartsWith("analyzers/", StringComparison.Ordinal))
        {
            entry.SetAttributeValue("Type", "Analyzer");
            entry.SetAttributeValue("Language", "cs");
        }
        else platform.Add($"{file}|{framework}.Ref|{identity.Version}|{fileVersion}");
    }
    assets.Add(entry);
    return entry;
}
