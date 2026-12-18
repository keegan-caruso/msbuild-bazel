var host = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path");
var root = Path.GetDirectoryName(host)!;
var core = Path.Combine(root, "shared", "Microsoft.NETCore.App", "11.0.0");
var web = Path.Combine(root, "shared", "Microsoft.AspNetCore.App", "11.0.0");
if (Directory.Exists(Path.Combine(root, "sdk")) ||
    Path.GetDirectoryName(typeof(object).Assembly.Location) != core ||
    Path.GetDirectoryName(typeof(Microsoft.AspNetCore.Http.HttpContext).Assembly.Location) != web)
{
    throw new InvalidOperationException($"Expected the standalone .NET 11 runtime at {root}");
}

Console.WriteLine($"Hello from source-built .NET {Environment.Version}");
