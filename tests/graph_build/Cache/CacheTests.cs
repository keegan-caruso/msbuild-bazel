using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class CacheTests
{
    static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    internal static async Task Run(string root)
    {
        byte[] data = "fixture content"u8.ToArray();
        string cas = "/cas/" + Convert.ToHexStringLower(SHA256.HashData(data));
        string ac = "/ac/" + new string('1', 64);
        using var cache = CacheServer.Local(root, 512, 512);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        async Task Put(string path, byte[] bytes, int status)
        {
            using var result = await client.PutAsync(path, new ByteArrayContent(bytes));
            Check((int)result.StatusCode == status, $"PUT {path} expected {status}, got {result.StatusCode}");
        }
        await Put(cache.Url + ac, new byte[512], 200);
        await Put(cache.Url + ac, new byte[513], 413);
        await Put(cache.Url + cas, data, 507);
        await Put(cache.Url + ac, [], 200);
        await Put(cache.Url + "/cas/" + new string('0', 64), data, 400);
        Check(cache.Used == 0 && !Directory.EnumerateFiles(Combine(root, "cas")).Any(), "Rejected CAS entry persisted");
        await Put(cache.Url + "/ac/short", data, 400);
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, new Uri(cache.Url).Port);
            using var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"PUT {ac} HTTP/1.1\r\nHost: localhost\r\nContent-Length: 513\r\n\r\n"));
            using var reader = new StreamReader(stream);
            Check((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!.Contains(" 413 "), "Waited for oversized body");
        }

        foreach (string invalid in new[] { "ftp://invalid", "http://user@cache", "http://cache?q", "http://cache/#fragment" })
        {
            try { using var rejected = CacheServer.Proxy(invalid, true); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("Accepted invalid cache URL");
        }
        using var proxy = CacheServer.Proxy(cache.Url, false);
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, new Uri(proxy.Url).Port);
            using var stream = tcp.GetStream();
            // Wait until the proxy reads the body before truncating it. Otherwise
            // Kestrel can close the connection before the PUT reaches the handler.
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"PUT {ac} HTTP/1.1\r\nHost: localhost\r\nExpect: 100-continue\r\nTransfer-Encoding: chunked\r\n\r\n"));
            using var reader = new StreamReader(stream);
            Task<string?> Line() => reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(await Line() == "HTTP/1.1 100 Continue" && await Line() == "", "Expected chunked upload handshake");
            await stream.WriteAsync("0\r\nX-Trailer: "u8.ToArray());
            tcp.Client.Shutdown(SocketShutdown.Send);
            try
            {
                string? line = await Line();
                Check(line == null || !line.Contains(" 200 "), "Accepted truncated chunk trailers");
            }
            catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
            {
                // Linux may reset the connection instead of returning EOF.
            }
        }
        using var chunked = new HttpRequestMessage(HttpMethod.Put, proxy.Url + cas) { Content = new ByteArrayContent(data) };
        chunked.Headers.TransferEncodingChunked = true;
        using var put = await client.SendAsync(chunked);
        Check(put.StatusCode == HttpStatusCode.OK && cache.Used == data.Length, "Chunked CAS upload");
        using var head = await client.SendAsync(new(HttpMethod.Head, proxy.Url + cas));
        Check(head.Content.Headers.ContentLength == data.Length && (await head.Content.ReadAsByteArrayAsync()).Length == 0, "HEAD");
        cache.Phase = "consumer";
        Check((await client.GetByteArrayAsync(proxy.Url + cas)).SequenceEqual(data), "GET");
        await Put(cache.Url + cas, data, 403);
        proxy.Phase = "consumer";
        await Put(proxy.Url + cas, data, 403);
        Check(cache.Requests["consumer|PUT|403"] == 1 && cache.Requests["consumer|GET|200"] == 1 &&
            cache.Reads["consumer|cas"] == 1 && proxy.Counts["PUT"] == 3 && proxy.Counts["PUT200"] == 1 &&
            proxy.Counts["PUTRequestBytes"] == data.Length * 2 &&
            proxy.Counts["GETResponseBytes"] == data.Length && cache.GetBytes["consumer"] == data.Length, "Phase accounting");
        await ProxyResponses(ac, cas, client);
    }

    static async Task ProxyResponses(string ac, string cas, HttpClient client)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        const string json = """{"outputFiles":[]}""";
        app.Run(async context =>
        {
            if (context.Request.Path == cas)
            {
                await context.Response.WriteAsync("unknown length");
                return;
            }
            if (context.Request.Method == "PUT")
            {
                using var reader = new StreamReader(context.Request.Body);
                Check(context.Request.ContentType == "application/json" && await reader.ReadToEndAsync() == json, "JSON upload");
                return;
            }
            Check(context.Request.Headers.Accept == "application/json", "JSON request");
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(json);
        });
        await app.StartAsync();
        using var proxy = CacheServer.Proxy(app.Urls.Single(), false);
        using var put = await client.PutAsync(proxy.Url + ac, new StringContent(json, new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")));
        Check(put.IsSuccessStatusCode, "Proxy rejected JSON");
        using var get = new HttpRequestMessage(HttpMethod.Get, proxy.Url + ac);
        get.Headers.Accept.ParseAdd("application/json");
        using var result = await client.SendAsync(get);
        Check(result.Content.Headers.ContentType?.MediaType == "application/json" && await result.Content.ReadAsStringAsync() == json, "JSON response");
        Check(await client.GetStringAsync(proxy.Url + cas) == "unknown length", "Unbounded response lost");
        using var strict = CacheServer.Proxy(app.Urls.Single(), true, strict: true);
        using var bad = await client.GetAsync(strict.Url + cas);
        Check(bad.StatusCode == HttpStatusCode.BadGateway, "Unbounded response accepted by guard");
        await app.StopAsync();
    }
}
