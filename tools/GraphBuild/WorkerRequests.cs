using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

internal sealed record WorkerInput(string Path, string Digest = "");
internal sealed record WorkerRequest(string[] Arguments, WorkerInput[] Inputs, int RequestId = 0, bool Cancel = false);
internal sealed record WorkerReply(int ExitCode, string Output, int RequestId = 0, bool WasCancelled = false);

// The input pump must remain live while the serial executor awaits a child, so
// Bazel cancellation can terminate that child rather than wait for its reply.
internal static class WorkerRequests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task Run(TextReader reader, TextWriter writer,
        Func<WorkerRequest, CancellationToken, Task<WorkerReply>> execute)
    {
        // Bazel queues work for singleplex workers. Read ahead only to handle
        // cancellation while the current request owns the workspace and engine.
        using var receiving = new CancellationTokenSource();
        Task<string?> Read() => Task.Run(async () => await reader.ReadLineAsync(receiving.Token));
        static WorkerRequest Parse(string line) => JsonSerializer.Deserialize<WorkerRequest>(line, Json)
            ?? throw new InvalidDataException("Missing worker request");

        var input = Read();
        try
        {
            while (await input is { } line)
            {
                var work = Parse(line);
                input = Read();
                if (work.Cancel)
                {
                    continue; // Late cancellation for a completed request.
                }
                using var stop = new CancellationTokenSource();
                var running = Task.Run(() => Execute(work, stop.Token));
                try
                {
                    while (await Task.WhenAny(running, input) == input && await input is { } message)
                    {
                        var signal = Parse(message);
                        if (!signal.Cancel)
                        {
                            throw new InvalidDataException("Bazel must send only one active graph request per worker");
                        }
                        input = Read();
                        if (signal.RequestId == work.RequestId)
                        {
                            stop.Cancel();
                            break;
                        }
                    }
                }
                catch
                {
                    stop.Cancel();
                    await running;
                    throw;
                }
                var reply = await running;
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply, Json));
                await writer.FlushAsync();
            }
        }
        finally
        {
            receiving.Cancel();
            WorkerProcess.Observe(input);
        }

        async Task<WorkerReply> Execute(WorkerRequest work, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                return (await execute(work, token)) with
                {
                    RequestId = work.RequestId
                };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new(0, "Graph request cancelled", work.RequestId, WasCancelled: true);
            }
            catch (Exception error)
            {
                return new(1, error.ToString(), work.RequestId);
            }
        }
    }
}
