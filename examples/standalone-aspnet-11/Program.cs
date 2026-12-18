using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

if (args is ["--verify-product"])
{
    FrameworkChecks.Verify();
}

var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseUrls("http://127.0.0.1:0");
await using var app = builder.Build();
app.MapGet("/", () => "Hello from source-built ASP.NET Core");
await app.StartAsync();
try
{
    using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
    var body = await client.GetStringAsync(app.Urls.Single());
    if (body != "Hello from source-built ASP.NET Core")
    {
        throw new InvalidOperationException("Unexpected HTTP response " + body);
    }
    Console.WriteLine(body);
}
finally
{
    await app.StopAsync();
}
