using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

// Loopback only. All clients use the same phase, request and payload accounting.
internal sealed class CacheServer : IDisposable
{
    private readonly WebApplication app;
    private readonly Lock gate = new();
    private readonly Dictionary<string, int> requests = [], reads = [];
    private readonly Dictionary<string, long> counts = [], getBytes = [];
    private readonly string? root;
    private readonly HttpClient? upstream;
    private readonly bool strict, readOnly;
    private long used, reserved;
    private string phase;

    public long Limit { get; }
    public long RequestLimit { get; }
    public string Url => app.Urls.Single();
    public Action<string, string, int>? Miss { get; set; }
    public string Phase
    {
        get { lock (gate) return phase; }
        set { lock (gate) phase = value; }
    }
    public long Used { get { lock (gate) return used; } }
    public Dictionary<string, int> Requests { get { lock (gate) return new(requests); } }
    public Dictionary<string, int> Reads { get { lock (gate) return new(reads); } }
    public Dictionary<string, long> Counts { get { lock (gate) return new(counts); } }
    public Dictionary<string, long> GetBytes { get { lock (gate) return new(getBytes); } }

    public System.Text.Json.Nodes.JsonNode Metrics()
    {
        lock (gate) return System.Text.Json.JsonSerializer.SerializeToNode(new
        {
            phase, bytes = used, limit = Limit, requestLimit = RequestLimit, reads, requests,
        })!;
    }

    public static CacheServer Local(string root, long limit, long requestLimit = 128L << 20, int port = 0)
    {
        Directory.CreateDirectory(root);
        return new(root, limit, requestLimit, port, null, false, false);
    }

    public static CacheServer Proxy(string upstream, bool readOnly, bool strict = false)
    {
        if (!Uri.TryCreate(upstream, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || (strict && !readOnly))
            throw new ArgumentException("Expected an HTTP(S) upstream without credentials, query or fragment");
        return new(null, 0, 4L << 30, 0, new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(upstream.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(120),
        }, readOnly, strict);
    }

    private CacheServer(string? root, long limit, long requestLimit, int port, HttpClient? upstream, bool readOnly, bool strict)
    {
        this.root = root;
        this.upstream = upstream;
        this.strict = strict;
        this.readOnly = readOnly;
        phase = readOnly ? "recover" : "seed";
        Limit = limit;
        RequestLimit = requestLimit;
        if (root != null)
            foreach (var kind in new[] { "ac", "cas" })
                used += Directory.CreateDirectory(Path.Combine(root, kind)).EnumerateFiles().Sum(f => f.Length);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = requestLimit;
        });
        app = builder.Build();
        app.Run(Handle);
        app.StartAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        app.StopAsync().GetAwaiter().GetResult();
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        upstream?.Dispose();
    }

    private async Task Handle(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var method = request.Method;
        var key = context.Features.Get<IHttpRequestFeature>()!.RawTarget;
        var current = Phase;
        var size = request.ContentLength;
        void Record(int status)
        {
            lock (gate)
            {
                var name = $"{current}|{method}|{status}";
                requests[name] = requests.GetValueOrDefault(name) + 1;
                Add(method + status, 1);
                if (status == 200 && method == "GET")
                {
                    var read = current + "|" + key.Split('/')[1];
                    reads[read] = reads.GetValueOrDefault(read) + 1;
                }
            }
        }
        void Fail(int status)
        {
            Record(status);
            if (method is "GET" or "HEAD") Miss?.Invoke(method, key, status);
            if (response.HasStarted) { context.Abort(); return; }
            response.Clear();
            response.StatusCode = status;
            response.ContentLength = 0;
            if (method == "PUT") response.Headers.Connection = "close";
        }

        Add(method, 1);
        Add(method + "RequestBytes", size ?? 0);
        if (method is not ("PUT" or "HEAD" or "GET")) { Fail(405); return; }
        if (method == "PUT" && (readOnly || current != "seed")) { Fail(403); return; }
        if (!Regex.IsMatch(key, @"^/(ac|cas)/[0-9a-f]{64}\z"))
        {
            Fail(strict || method == "PUT" ? 400 : 404);
            return;
        }
        try
        {
            if (upstream != null)
            {
                using var result = await Forward(request, key, context.RequestAborted);
                int status = (int)result.StatusCode;
                if (status != 200 && strict) { Fail(status); return; }
                var headers = result.Content.Headers;
                if (strict && (headers.ContentLength == null || headers.ContentEncoding.Count != 0))
                {
                    Fail(502);
                    return;
                }
                response.StatusCode = status;
                response.ContentLength = headers.ContentLength;
                response.ContentType = headers.ContentType?.ToString();
                if (headers.ContentEncoding.Count > 0) response.Headers.ContentEncoding = headers.ContentEncoding.ToArray();
                Record(status);
                if (method != "HEAD") await Send(await result.Content.ReadAsStreamAsync(), context, current);
                return;
            }
            var path = Path.Combine(root!, key[1..]);
            if (method == "PUT")
            {
                int status = size == null ? 411 : await Store(path, request, size.Value);
                if (status != 200) { Fail(status); return; }
                response.ContentLength = 0;
                Record(status);
                return;
            }
            if (!File.Exists(path)) { Fail(404); return; }
            using var file = File.OpenRead(path);
            response.ContentLength = file.Length;
            Record(200);
            if (method == "GET") await Send(file, context, current);
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) { Fail(ex.StatusCode); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException) { Fail(502); }
    }

    private void Add(string key, long value)
    {
        lock (gate) counts[key] = counts.GetValueOrDefault(key) + value;
    }

    private async Task Send(Stream source, HttpContext context, string current)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (true)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(120));
                int n = await source.ReadAsync(buffer, deadline.Token);
                if (n == 0) return;
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, n), deadline.Token);
                Add(context.Request.Method + "ResponseBytes", n);
                if (context.Request.Method == "GET")
                    lock (gate) getBytes[current] = getBytes.GetValueOrDefault(current) + n;
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task<HttpResponseMessage> Forward(HttpRequest request, string key, CancellationToken token)
    {
        using var message = new HttpRequestMessage(new HttpMethod(request.Method), key[1..]);
        message.Headers.TryAddWithoutValidation("Accept", request.Headers.Accept.ToArray());
        if (request.Method == "PUT")
        {
            // Bazel can send chunked uploads. Materialize only these, on disk, for
            // upstream caches requiring a known Content-Length before admission.
            if (request.ContentLength == null)
            {
                request.EnableBuffering();
                await request.Body.CopyToAsync(Stream.Null, token);
                request.Body.Position = 0;
                Add("PUTRequestBytes", request.Body.Length);
            }
            message.Content = new StreamContent(request.Body);
            message.Content.Headers.ContentLength = request.ContentLength ?? request.Body.Length;
            foreach (var header in new[] { "Content-Type", "Content-Encoding" })
                if (request.Headers.TryGetValue(header, out var value))
                    message.Content.Headers.TryAddWithoutValidation(header, value.ToArray());
        }
        return await upstream!.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
    }

    private async Task<int> Store(string path, HttpRequest request, long length)
    {
        if (length > RequestLimit) return 413;
        lock (gate)
        {
            if (length > Limit - used - reserved) return 507;
            reserved += length;
        }
        string temp = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            using (var output = File.Create(temp))
            {
                var token = request.HttpContext.RequestAborted;
                if (request.Path.StartsWithSegments("/cas"))
                {
                    using var hash = SHA256.Create();
                    using var stream = new CryptoStream(output, hash, CryptoStreamMode.Write, leaveOpen: true);
                    await request.Body.CopyToAsync(stream, token);
                    await stream.FlushFinalBlockAsync(token);
                    if (Convert.ToHexStringLower(hash.Hash!) != Path.GetFileName(path)) return 400;
                }
                else await request.Body.CopyToAsync(output, token);
                if (output.Length != length) return 400;
            }
            lock (gate)
            {
                if (phase != "seed") return 403;
                long old = File.Exists(path) ? new FileInfo(path).Length : 0;
                File.Move(temp, path, overwrite: true);
                used += length - old;
            }
            return 200;
        }
        finally
        {
            lock (gate) reserved -= length;
            File.Delete(temp);
        }
    }
}
