internal static partial class Desktop
{
    static void CheckGuards(string root)
    {
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType>
                <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
                <UseAppHost>false</UseAppHost><TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <Features>FileBasedProgram</Features>
              </PropertyGroup>
            </Project>
            """;
        string wpf = Combine(Graph, "upstream/wpf");
        Require(Harness.JsonDigest(Harness.ReadMapping(Combine(wpf, "native.json"))) ==
            "8934bd1e6e4a3d733a506369d9ac691c8b2e1035d5179b0ec1a6b890472bfe5e", "WPF native mapping changed");
        foreach (string name in new[] { "Build", "Runtime", "Verify" })
        {
            // Compile in the disposable project, away from the per-user dotnet runfile cache.
            string dir = Fresh(Combine(root, "check-" + name));
            var driver = Combine(wpf, name + ".cs");
            Copy(driver, Combine(dir, name + ".cs"));
            Require(File.ReadLines(driver).Contains("#:include ../../../support/Harness.cs"), "Missing WPF harness include");
            Copy(Combine(Root, "tests/support/Harness.cs"), Combine(dir, "Harness.cs"));
            Put(Combine(dir, "Check.csproj"), project);
            Compile(dir, "Check");
        }
        foreach (string name in new[] { "WinForms", "Wpf" })
        {
            string dir = Fresh(Combine(root, "check-" + name));
            Copy(Combine(Graph, name + "Consumer.cs.txt"), Combine(dir, "Program.cs"));
            // Stubs make the real pre-load guards executable on POSIX. No UI is instantiated.
            Copy(Combine(Graph, name + "Stubs.cs.txt"), Combine(dir, "Stubs.cs"));
            Put(Combine(dir, "Consumer.csproj"), project);
            string executable = Compile(dir, "Consumer");
            string bin = Parent(executable);
            void Guard(object receipt, string error)
            {
                Write(Combine(bin, name == "WinForms" ? "source.assets.json" : "wpf.selection.json"), receipt);
                string text = InvokeHost(bin, error, executable);
                Require(!text.Contains("WINFORMS-SOURCE:STA:") && !text.Contains("WPF-RECEIPT:"), "Guard emitted success receipt");
            }
            string zero = new('0', 64);
            if (name == "WinForms")
            {
                const string assembly = "System.Windows.Forms";
                string file = Combine(bin, assembly + ".dll");
                object Manifest(string sha256) => new { sourceCommit = Commit, assemblies = new[] { new { name = assembly, sha256 } } };
                Guard(Manifest(zero), "Missing source runtime product: " + assembly);
                Put(file, "different");
                Guard(Manifest(zero), "Source runtime product mismatch: " + assembly);
                File.Copy(executable, file, true);
                Guard(Manifest(Hash(file)), "Source runtime product mismatch: " + assembly);
                const string destination = "de/System.Windows.Forms.resources.dll";
                var receipt = new { sourceCommit = Commit, assemblies = Array.Empty<object>(), resources = new[] { new { destination, sha256 = zero } } };
                Guard(receipt, "Missing source runtime resource: " + destination);
                Put(Combine(bin, destination), "changed");
                Guard(receipt, "Source runtime resource mismatch: " + destination);
            }
            else
            {
                const string file = "PresentationFramework.dll";
                var receipt = new Dictionary<string, object> { [Lib + file] = new { sha256 = zero } };
                Guard(receipt, "Missing WPF product: " + file);
                Put(Combine(bin, file), "tampered");
                Guard(receipt, "Unexpected WPF product: " + file);
                Guard(new Dictionary<string, object> { [Rid + "other/" + file] = new { sha256 = zero } }, "Unexpected WPF pack entry");
            }
        }
    }

    static void CheckWpfPack(string root)
    {
        string executable = CompilePackTool(Fresh(Combine(root, "tool")), "WpfPacks", "PackMetadata.cs.txt");
        string app = Fresh(Combine(root, "probe"));
        Put(Combine(app, "Probe.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        Put(Combine(app, "Program.cs"), "public class Probe { public int Value => 1; }");
        Put(Combine(app, "Caption.de.resx"), """<root><data name="Text"><value>Test</value></data></root>""");
        Compile(app, "Probe");
        const string control = "Probe-ref/Release/net11.0/Probe.dll", reference = "Probe-ref/x64/Release/net11.0/Probe.dll",
            impl = "Probe/x64/Release/net11.0/Probe.dll", satellite = "Probe/x64/Release/net11.0/de/Probe.resources.dll";
        string bin = Combine(root, "artifacts/bin");
        var selected = new Dictionary<string, Product>();
        void Add(string name, string path, string role)
        {
            string source = role == "reference" ? "obj/Release/net11.0/ref/Probe.dll" : name.Replace("lib/", "bin/Release/");
            Copy(Combine(app, source), Combine(bin, path));
            selected.Add(name, new(role, "source", [role == "reference" ? control : path], Hash(Combine(bin, path))));
        }
        Add("Probe.dll", reference, "reference");
        Add("lib/net11.0/Probe.dll", impl, "managed");
        Add("lib/net11.0/de/Probe.resources.dll", satellite, "satellite");
        var contract = PackContract(selected, new Map { [new string('f', 64)] = "Probe-cycle" }) with { Cultures = ["de"] };
        string Compose(string name, string? error = null)
        {
            string work = Fresh(Combine(root, "check-" + name));
            Write(Combine(work, "contract.json"), contract);
            InvokeHost(work, error, executable, root, root, "wpf_packs.ref", "wpf_packs.runtime", "contract.json", "wpf_packs.manifest.json");
            return work;
        }
        string good = Compose("positive");
        void Verify() => VerifyPacks(selected, [], root, good);
        Verify();
        string receipt = Combine(good, "wpf_packs.manifest.json");
        Require(Read<Dictionary<string, Owner>>(receipt)[Ref + "Probe.dll"].Paths is [reference], "Expected x64 reference path");
        File.Move(Combine(bin, reference), Target(Combine(bin, control)));
        Compose("wrong-platform", "Probe.dll");
        File.Move(Combine(bin, control), Combine(bin, reference));
        string extra = Put(Combine(good, "wpf_packs.runtime/unexpected.txt"), "extra");
        Reject(Verify, "inventory");
        File.Delete(extra);
        Put(receipt, "{}");
        Reject(Verify, "receipt");
        string xml = Combine(good, "wpf_packs.runtime/data/RuntimeList.xml");
        Put(xml, File.ReadAllText(xml).Replace("Culture=\"de\"", "Culture=\"fr\""));
        Reject(Verify, "file role");
        contract.Native["wrong.dll"] = [impl, reference];
        Compose("conflicting-native", "Conflicting copies");
        contract.Native["wrong.dll"] = [impl];
        Compose("wrong-native", "Expected a Windows x64 native DLL");
        contract.Native.Clear();
        File.Copy(Combine(bin, impl), Combine(bin, reference), true);
        Compose("implementation", "Unexpected WPF assembly role");
        Copy(Combine(bin, impl), Combine(bin, "Probe-cycle/Probe.dll"));
        Compose("cycle", "Cycle breaker");
    }
}
