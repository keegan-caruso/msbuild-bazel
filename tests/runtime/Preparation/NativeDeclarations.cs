using System.Text.Json;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal static partial class Preparation
{
    static JsonObject NativeRecipe => Read(Combine(Root, "tests/runtime/native_recipe.json"));
    // Match the existing Python-generated declarations so switching preparation does
    // not introduce unrelated action keys. Recipes and product order are shared.
    static string NativeJson(object value)
    {
        string Render(JsonNode? node) => node switch
        {
            JsonObject obj => "{" + string.Join(", ", obj.Select(pair => Render(JsonValue.Create(pair.Key)) + ": " + Render(pair.Value))) + "}",
            JsonArray array => "[" + string.Join(", ", array.Select(Render)) + "]",
            _ => node?.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null",
        };
        return Render(JsonSerializer.SerializeToNode(value));
    }

    static (JsonObject Products, string Script) BuildNativeRecipe(string component, string commit,
        int jobs = 4, bool ninja = true, bool product = true)
    {
        var recipe = NativeRecipe;
        string? single = component switch { "support" => "system_native", "crypto" => "openssl", "compression" => "compression", _ => null };
        var products = single == null ? recipe[component]!.DeepClone().AsObject()
            : new JsonObject { [single] = recipe["libraries"]![single]!.DeepClone() };
        if (component == "coreclr" && !product)
            products = new JsonObject(products.Take(3).Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value!.DeepClone())));
        const string flags = "-clang22 -arm64 -release";
        string parallel = "-numproc " + jobs + (ninja ? " -ninja" : "");
        string prefix = recipe["prefix"]!.ToString(), directory;
        List<string> lines;
        static string Target(string name) => name.StartsWith("lib", StringComparison.Ordinal) ? name[3..^3] : name;
        if (component == "coreclr")
        {
            prefix += "export ASMFLAGS=\"-gdwarf-4 $EXTRA_CFLAGS\"\n";
            lines = [$"./src/coreclr/build-runtime.sh {flags} -component runtime -component jit -component hosts {parallel}"];
            directory = "artifacts/bin/coreclr/linux.arm64.Release/";
        }
        else if (component == "host")
        {
            lines = [$"./src/native/corehost/build.sh {flags} -commithash {commit} {parallel}"];
            directory = "artifacts/bin/linux-arm64.Release/corehost/";
        }
        else
        {
            lines = [$"./src/native/libs/build-native.sh {flags} -outconfig qualification -configureonly {parallel}",
                "cmake --build artifacts/obj/native/qualification --target " + string.Join(" ", products.Select(pair => Target(pair.Value!.ToString()))) + " --parallel " + jobs];
            directory = "artifacts/obj/native/qualification/";
        }
        lines.Add("mkdir result");
        foreach (var (_, value) in products)
        {
            string name = value!.ToString(), subdirectory = "";
            if (component is not ("coreclr" or "host"))
            {
                subdirectory = Target(name);
                if (subdirectory.EndsWith(".OpenSsl", StringComparison.Ordinal)) subdirectory = subdirectory[..^8];
                subdirectory += "/";
            }
            lines.Add("cp " + directory + subdirectory + name + " result/");
        }
        lines.Add("tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -cf result.tar -C result .");
        return (products, prefix + string.Join("\n", lines) + "\n");
    }

    static void WriteNativeDriver(string folder, bool preparation = false, string? project = null)
    {
        string[] sources = preparation ? ["NativePreparation.cs"] : [];
        foreach (var name in new[] { "NativeBuild.cs" }.Concat(sources))
            File.Copy(Combine(Root, "msbuild/source_native", name + ".txt"), Combine(folder, name));
        File.Copy(Combine(Root, "msbuild/source_native/native_action.bzl"), Combine(folder, "native_action.bzl"));
        if (project != null) File.Copy(project, Combine(folder, "Task.csproj"));
        else File.WriteAllText(Combine(folder, "Task.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType>" +
            (preparation ? "<StartupObject>NativePreparation</StartupObject>" : "") + "</PropertyGroup></Project>");
        Write(Combine(folder, "driver-contract.json"), new
        {
            Version = 1,
            Entry = "Task.csproj",
            SdkVersion,
            Properties = new { Configuration = "Release" },
            SharedInputs = Array.Empty<string>(),
            Projects = new Dictionary<string, object>
            {
                ["Task.csproj"] = new { Inputs = new[] { "Task.csproj", "NativeBuild.cs" }.Concat(sources), OutputDirectories = new[] { "bin/Release/net11.0", "obj/Release/net11.0" } }
            },
        });
    }

    static JsonNode DeclareNativeInputs(string root, string preparation)
    {
        var value = Read(Combine(preparation, "inputs.json"));
        Require(((string?)value["architecture"] ?? "arm64") == "arm64", "Unsupported source-runtime architecture");
        var source = value["source"]!;
        var pin = Read(Combine(Example, "source.json"))["source"]!;
        Require((string?)source["commit"] == (string?)pin["revision"] && (string?)source["sha256"] == (string?)pin["sha256"], "Prepared source differs from the pinned runtime");
        string folder = Combine(root, "native");
        Require(!Directory.Exists(folder), "Native declaration already exists");
        Directory.CreateDirectory(folder);
        WriteNativeDriver(folder, preparation: true);
        File.Copy(Combine(Root, "tests/runtime/native_inputs.bzl"), Combine(folder, "native_inputs.bzl"));
        File.Copy(Combine(Root, "tests/runtime/source_repository.bzl"), Combine(root, "source_repository.bzl"));
        File.AppendAllText(Combine(root, "MODULE.bazel"), "\nruntime_source=use_repo_rule(\"//:source_repository.bzl\",\"runtime_source\")\n" +
            "runtime_source(name=\"runtime_source\",urls=" + NativeJson(source["urls"]!) + ",sha256=" + NativeJson(source["sha256"]!) + ",commit=" + NativeJson(source["commit"]!) + ")\n");
        List<string> lines = ["load(\":native_action.bzl\",\"native_graph_driver\",\"native_runtime\")", "load(\":native_inputs.bzl\",\"native_inputs\")",
            "native_graph_driver(name=\"driver\",sources=[\"NativePreparation.cs\"])", "native_inputs(name=\"sources\",commit=" + NativeJson(source["commit"]!) + ")"];
        foreach (string component in new[] { "coreclr", "libraries", "host" })
        {
            var (products, script) = BuildNativeRecipe(component, source["commit"]!.ToString());
            File.WriteAllText(Combine(folder, component + ".sh"), script);
            lines.Add("native_runtime(name=" + NativeJson("runtime_" + component) + ",driver=\":driver\",source_archive=\":sources\",script=" + NativeJson(component + ".sh") + ",products=" + NativeJson(products) + ")");
            foreach (var (group, _) in products)
            {
                string label = component == "coreclr" ? group : component + "_" + group;
                lines.Add("filegroup(name=" + NativeJson(label) + ",srcs=[" + NativeJson(":runtime_" + component) + "],output_group=" + NativeJson(group) + ",visibility=[\"//visibility:public\"])");
            }
            if (component == "coreclr") continue;
            Directory.CreateDirectory(Combine(root, component));
            File.WriteAllText(Combine(root, component, "BUILD.bazel"), string.Concat(products.Select(pair => "alias(name=" + NativeJson(pair.Key) + ",actual=" + NativeJson("//native:" + component + "_" + pair.Key) + ",visibility=[\"//visibility:public\"])\n")));
        }
        File.WriteAllText(Combine(folder, "BUILD.bazel"), string.Join("\n", lines) + "\n");
        return new JsonObject
        {
            ["identity"] = new JsonObject { ["kind"] = "worker", ["architecture"] = "arm64", ["distribution"] = "debian-13", ["manifestSha256"] = WorkerPin },
            ["coreclr"] = NativeRecipe["coreclr"]!.DeepClone(),
            ["libraries"] = NativeRecipe["libraries"]!.DeepClone(),
        };
    }
}
