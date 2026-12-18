using System;
using System.IO;

var path = typeof(object).Assembly.Location;
var expected = Path.Combine(args[0], "System.Private.CoreLib.dll");
if (!File.Exists(expected) || Path.GetFullPath(expected) != path)
{
    throw new InvalidOperationException($"Expected {expected}, got {path}");
}
Console.WriteLine($"Running on .NET {Environment.Version} with {path}");
