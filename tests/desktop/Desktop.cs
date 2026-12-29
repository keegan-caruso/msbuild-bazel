using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

// Keep the VS control independent of the graph and compare each test-local assembly.
string framework = args[0], graph = args[1];
bool control = graph == "control", forms = framework == "winforms";
string root = Path.GetFullPath("..", AppContext.BaseDirectory);
string evidence = Path.Combine(root, "evidence");
string upstream = Path.Combine(root, "src", "artifacts", "bin");
string bin = control ? upstream : args[2];
string output = control ? evidence : Path.Combine(evidence, graph);
string Hash(string file)
{
    using var stream = File.OpenRead(file);
    return Convert.ToHexString(SHA256.HashData(stream));
}

if (control)
{
    // Only pass build inputs to processes that write public binlogs.
    var build = new ProcessStartInfo("cmd.exe", $"/d /c build.cmd -configuration Release -platform x64 -bln \"{Path.Combine(evidence, "Build.binlog")}\"");
    build.Environment.Clear();
    foreach (var key in ("ALLUSERSPROFILE APPDATA CommonProgramFiles CommonProgramFiles(x86) CommonProgramW6432 COMPUTERNAME ComSpec HOMEDRIVE HOMEPATH " +
        "LOCALAPPDATA NUMBER_OF_PROCESSORS OS Path PATHEXT PROCESSOR_ARCHITECTURE PROCESSOR_IDENTIFIER PROCESSOR_LEVEL PROCESSOR_REVISION " +
        "ProgramData ProgramFiles ProgramFiles(x86) ProgramW6432 PSModulePath PUBLIC SystemDrive SystemRoot TEMP TMP USERDOMAIN USERNAME USERPROFILE windir " +
        "DOTNET_GLOBAL_INSTALL_DIR DOTNET_ROOT DOTNET_CLI_TELEMETRY_OPTOUT NUGET_PACKAGES").Split(' '))
        build.Environment[key] = Environment.GetEnvironmentVariable(key);
    var timer = Stopwatch.StartNew();
    using var child = Process.Start(build)!;
    child.WaitForExit();
    File.WriteAllText(Path.Combine(output, "result.txt"), $"Exit {child.ExitCode} after {timer.Elapsed}");
    if (child.ExitCode != 0 || !File.Exists(Path.Combine(output, "Build.binlog")))
        throw new Exception("Upstream build failed or omitted its binlog");
}

var files = Directory.EnumerateFiles(bin, "*", SearchOption.AllDirectories)
    .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || control && p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
var hashes = files.ToDictionary(p => Path.GetRelativePath(bin, p), Hash, StringComparer.OrdinalIgnoreCase);
string inventory = Path.Combine(root, "hashes.json");
if (control)
{
    File.WriteAllText(inventory, JsonSerializer.Serialize(hashes));
    File.WriteAllLines(Path.Combine(output, "products.csv"), hashes.Select(p => $"SHA256,{p.Value},\"{Path.Combine(bin, p.Key)}\"").Prepend("Algorithm,Hash,Path"));
}
else
{
    var original = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(inventory))!;
    string Expected(string path) => original.GetValueOrDefault(path) ?? original.GetValueOrDefault(path.Replace(@"\Release\", @"\x64\Release\"));
    using var csv = File.CreateText(Path.Combine(output, "products.csv"));
    csv.WriteLine("Path,Bazel,Upstream,Match");
    foreach (var (file, hash) in hashes)
    {
        var expected = Expected(file);
        csv.WriteLine($"\"{file}\",{hash},{expected},{expected == hash}");
    }
    string[] required = graph switch
    {
        "System.Windows.Forms" => [graph, graph + ".Primitives", "System.Drawing", "Microsoft.VisualBasic"],
        "WindowsBase" => [graph, "System.Xaml"],
        _ => [graph]
    };
    foreach (string name in required)
    {
        var directory = name is "System.Drawing" or "Microsoft.VisualBasic" ? name + ".Facade" : name;
        var path = Product(directory, name);
        if (Expected(path) is null)
            throw new Exception("Missing upstream control for " + path);
    }
}

string Product(string directory, string name) =>
    new[] { "Release", @"x64\Release" }.Select(c => Path.Combine(directory, c, "net11.0", name + ".dll")).First(hashes.ContainsKey);

if (Environment.GetEnvironmentVariable("DESKTOP_TESTS") != "true" || graph == "PresentationBuildTasks")
    return;
output = control ? evidence : Directory.CreateDirectory(Path.Combine(evidence, "bazel-tests")).FullName;
if (forms)
    Test("System.Windows.Forms.Primitives", "net11.0-windows7.0");
else
{
    Test("System.Xaml", "net11.0");
    Test("WindowsBase", "net11.0-windows");
}

void Test(string name, string tfm)
{
    string suite = name + ".Tests", file = name + ".dll";
    string dir = Path.Combine(upstream, suite, forms ? "Release" : @"x64\Release", tfm);
    string relative = Product(name, name);
    string product = Path.Combine(bin, relative);
    if (!control)
    {
        var copy = Directory.CreateDirectory(Path.Combine(root, suite)).FullName;
        foreach (var item in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            string dest = Path.Combine(copy, Path.GetRelativePath(dir, item));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(item, dest);
        }
        dir = copy;
        File.Copy(product, Path.Combine(dir, file), true);
    }
    string log = Path.Combine(output, suite);
    File.Copy(Path.Combine(dir, suite + ".runtimeconfig.json"), log + ".runtimeconfig.json");
    var start = new ProcessStartInfo(Path.Combine(root, @"sdk\dotnet.exe"), suite + ".dll")
    {
        WorkingDirectory = dir, RedirectStandardOutput = true,
        Environment = { ["DESKTOP_PRODUCT"] = name, ["DESKTOP_PROBE"] = log + ".loaded", ["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location }
    };
    using var test = Process.Start(start)!;
    var text = Regex.Replace(test.StandardOutput.ReadToEnd(), @"\x1b\[[0-9;]*m", "");
    test.WaitForExit();
    File.WriteAllText(log + ".log", text);
    string loaded = File.ReadLines(log + ".loaded").Distinct().Single();
    if (test.ExitCode != 0 || loaded != Path.Combine(dir, file) || Hash(loaded) != hashes[relative])
        throw new Exception("Test failed or loaded unexpected product: " + suite);
    File.WriteAllText(log + ".sha256", $"{hashes[relative]} {product} -> {loaded}");
    if (!control)
    {
        var before = File.ReadAllText(Path.Combine(evidence, suite + ".log"));
        foreach (var field in new[] { "succeeded", "failed", "skipped" })
        {
            string Count(string summary) => Regex.Match(summary, $@"(?m)^\s*{field}:\s*(\d+)\s*$").Groups[1].Value;
            if (Count(text) == "" || Count(text) != Count(before)) throw new Exception(suite + " changed " + field);
        }
    }
}
