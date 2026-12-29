internal sealed partial class Scenario
{
    private void SdkDoctor()
    {
        const string sdk = "11.0.101";
        var original = Read(ModuleFile);
        Write(ModuleFile, original[..original.IndexOf("dotnet.sdk(", StringComparison.Ordinal)] + $$"""
            dotnet.sdk(version = "{{sdk}}", platforms = ["{{Rid}}"])
            use_repo(dotnet, "dotnet")
            """);
        var old = Environment.GetEnvironmentVariable("RULES_MSBUILD_BAZEL");
        try
        {
            Environment.SetEnvironmentVariable("RULES_MSBUILD_BAZEL", IntegrationDir + "/sdk_doctor_fixture.sh");
            var doctor = BazelStdout("run", "@dotnet//:doctor");
            Contains(doctor, $"SDK {sdk} (downloaded)");
            Contains(doctor, "remote_cache option found");
            Directory.CreateDirectory(Temp + "/execroot");
            var storage = BazelStdout("run", "@dotnet//:doctor", "--", "--storage");
            Contains(storage, Temp + "/execroot");
            Check(!Regex.IsMatch(doctor + storage, "secret.invalid|private/path"), "Doctor leaked private settings");
        }
        finally
        {
            Environment.SetEnvironmentVariable("RULES_MSBUILD_BAZEL", old);
        }
    }
}
