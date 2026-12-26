using System.Security.Cryptography;

public sealed class GraphSigning : SyncFixture
{
    [Fact]
    public void ExternalSigningKeysAreDeclaredAndInvalidateProducts()
    {
        Write("Library/Library.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><SignAssembly>true</SignAssembly><AssemblyOriginatorKeyFile>../keys/test.snk</AssemblyOriginatorKeyFile></PropertyGroup></Project>""");
        Write("Library/Code.cs", "public class Library {}");
        void Key()
        {
            using var rsa = new RSACryptoServiceProvider(2048);
            var bytes = rsa.ExportCspBlob(true);
            BitConverter.GetBytes(0x2400).CopyTo(bytes, 4);
            Directory.CreateDirectory(PathOf("keys"));
            File.WriteAllBytes(PathOf("keys/test.snk"), bytes);
        }
        byte[] Build()
        {
            foreach (string folder in new[] { "bin", "obj" })
                if (Directory.Exists(PathOf("Library/" + folder))) Directory.Delete(PathOf("Library/" + folder), true);
            var result = Run(Dotnet, [GraphRunner, "action", Root, PathOf("graph.generated.json"), PathOf("report.json")]);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            return File.ReadAllBytes(PathOf("Library/bin/Release/net11.0/Library.dll"));
        }
        Key();
        Sync(entry: "Library/Library.csproj");
        Assert.Contains("keys/test.snk", Read("graph.generated.json"));
        var before = Build();
        Assert.Equal(before, Build());
        Key();
        Sync(entry: "Library/Library.csproj", flags: ["--check"]);
        var after = Build();
        Assert.NotEqual(before, after);
        Assert.Equal(after, Build());
        File.Delete(PathOf("keys/test.snk"));
        Assert.Contains("Missing signing key input", Sync(entry: "Library/Library.csproj", success: false));
    }
}
