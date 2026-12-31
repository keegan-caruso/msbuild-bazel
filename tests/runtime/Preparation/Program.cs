global using static RuntimePins;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal static partial class Preparation
{
    static readonly string Root = Environment.GetEnvironmentVariable("RULES_MSBUILD_TEST_ROOT") ?? Directory.GetCurrentDirectory();
    static readonly string Upstream = Combine(Root, "tests/graph_build/upstream");
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static void Require(bool valid, string message)
    {
        if (!valid)
            throw new InvalidDataException(message);
    }

    static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    static void Write(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value, Pretty) + "\n");

    static string? Option(List<string> args, string name)
    {
        int index = args.FindIndex(arg => arg == name || arg.StartsWith(name + "=", StringComparison.Ordinal));
        if (index < 0)
            return null;
        bool separate = args[index] == name;
        string value = separate ? args[index + 1] : args[index][(name.Length + 1)..];
        args.RemoveRange(index, separate ? 2 : 1);
        return value;
    }

    static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["application", var root, var native, .. var flags] when flags is [] or ["--include-private-frameworks"]:
                    Require(OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.Arm64, "Expected Linux ARM64");
                    Application(GetFullPath(root), GetFullPath(native), flags.Length == 1, SdkRoot);
                    Console.WriteLine(GetFullPath(root));
                    break;
                case ["linux-setup", var output, var archive, var arch, .. var resume] when resume is [] or ["--resume"]:
                    LinuxSetup(output, archive, arch, resume.Length == 1);
                    break;
                case ["linux-exec", var folder, var action, .. var app]:
                    var command = LinuxCommand(folder, Read(Combine(folder, "setup.json")), action, app);
                    using (var process = System.Diagnostics.Process.Start(command)!)
                    {
                        process.WaitForExit();
                        return process.ExitCode;
                    }
                case ["self-test"]:
                    TestLinuxSetup();
                    SelfTest();
                    break;
                case ["self-test-native"]:
                    TestNativeEnvironment();
                    break;
                case ["native-synthetic", var workspace, var report]:
                    NativeSynthetic(GetFullPath(workspace), GetFullPath(report));
                    break;
                case ["native-inputs", var source, var destination, var architecture]:
                    PrepareNativeInputs(source, destination, architecture, Read(Combine(Example, "source.json")));
                    break;
                case ["native", .. var nativeOptions]:
                    Native([.. nativeOptions]);
                    break;
                case ["demo", .. var demo]:
                    Demo([.. demo]);
                    break;
                case ["downloaded", .. var settings]:
                    Downloaded([.. settings]);
                    break;
                case ["contract", .. var options]:
                    Contract([.. options]);
                    break;
                case ["bind-outer-outputs", var path]:
                    var mapping = Read(path);
                    BindOuterOutputs(mapping);
                    Write(path, mapping);
                    break;
                default:
                    throw new ArgumentException("Expected a runtime preparation command");
            }
            return 0;
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
