System.Console.WriteLine("SOURCE_SDK_PUBLISH");
System.Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
{
    runtimeVersion = System.Environment.Version.ToString(),
    processPath = System.Environment.ProcessPath,
    coreLibraryPath = typeof(object).Assembly.Location
}));
