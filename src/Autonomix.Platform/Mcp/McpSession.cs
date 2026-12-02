using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autonomix.Platform.Evidence;

namespace Autonomix.Platform.Mcp;

public sealed record McpCallResult(bool IsError, string Text);

/// <summary>A running connection to one MCP server.</summary>
public interface IMcpSession : IAsyncDisposable
{
    bool IsAlive { get; }
    Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken ct);
    Task<McpCallResult> CallToolAsync(string remoteName, JsonElement args, CancellationToken ct);
}

/// <summary>Starts a server. The result carries the image id that was actually started, so it can be compared with the pinned one.</summary>
public interface IMcpSessionFactory
{
    Task<(IMcpSession Session, string ImageId)> StartAsync(McpServer server, CancellationToken ct);
}

/// <summary>
/// MCP over stdio: newline-delimited JSON-RPC 2.0. This client only sends initialize, tools/list and tools/call.
/// Requests from the server (sampling, roots, elicitation) are answered "method not found": a server cannot make the platform
/// call a model, read files or ask the Owner anything. Messages over <see cref="MaxMessageBytes"/> end the session.
/// </summary>
public sealed class McpStdioSession : IMcpSession
{
    public const string ProtocolVersion = "2025-06-18";
    public const int MaxMessageBytes = 4 * 1024 * 1024;
    private const int MaxListPages = 10;

    private readonly Stream _toServer;
    private readonly Stream _fromServer;
    private readonly Func<ValueTask> _onDispose;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _reader;
    private long _nextId;
    private volatile bool _alive = true;
    private int _disposed;

    public McpStdioSession(Stream toServer, Stream fromServer, Func<ValueTask>? onDispose = null)
    {
        _toServer = toServer;
        _fromServer = fromServer;
        _onDispose = onDispose ?? (() => ValueTask.CompletedTask);
    }

    public bool IsAlive => _alive;

    /// <summary>Runs the initialize handshake. Must be called once before anything else.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        _reader = Task.Run(ReadLoopAsync);
        await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject(),     // no roots, no sampling, no elicitation
            ["clientInfo"] = new JsonObject { ["name"] = "autonomix", ["version"] = "1" },
        }, ct);
        await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, ct);
    }

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken ct)
    {
        var tools = new List<McpToolInfo>();
        string? cursor = null;
        for (var page = 0; page < MaxListPages; page++)
        {
            var p = new JsonObject();
            if (cursor != null) p["cursor"] = cursor;
            var r = await RequestAsync("tools/list", p, ct) as JsonObject;
            if (r?["tools"] is not JsonArray arr) throw new McpException("tools/list returned no tool array");
            foreach (var t in arr)
            {
                if (t is not JsonObject o || Str(o["name"]) is not { Length: > 0 } name) throw new McpException("tools/list returned a tool without a name");
                tools.Add(new McpToolInfo(name, Str(o["description"]) ?? "", o["inputSchema"] as JsonObject ?? new JsonObject()));
            }
            cursor = Str(r["nextCursor"]);
            if (string.IsNullOrEmpty(cursor)) return tools;
        }
        throw new McpException($"tools/list did not finish within {MaxListPages} pages");
    }

    public async Task<McpCallResult> CallToolAsync(string remoteName, JsonElement args, CancellationToken ct)
    {
        var r = await RequestAsync("tools/call", new JsonObject { ["name"] = remoteName, ["arguments"] = JsonNode.Parse(args.GetRawText()) }, ct) as JsonObject
            ?? throw new McpException("tools/call returned no result");
        return ParseCallResult(r);
    }

    /// <summary>
    /// Reads a tools/call result defensively: every node is type-checked, so a malformed result (a resource that is a string, content
    /// that is not an array) becomes text or an omission marker, never an exception the tool executor does not expect.
    /// </summary>
    public static McpCallResult ParseCallResult(JsonObject r)
    {
        var isError = r["isError"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        var sb = new StringBuilder();
        if (r["content"] is JsonArray content)
            foreach (var node in content)
            {
                if (sb.Length > 0) sb.Append('\n');
                var c = node as JsonObject;
                var kind = Str(c?["type"]);
                sb.Append(kind switch
                {
                    "text" => Str(c!["text"]) ?? "",
                    "resource" when c!["resource"] is JsonObject res && Str(res["text"]) is { } text => text,
                    _ => $"[{kind ?? "unknown"} content omitted]",   // images, audio, binary resources and malformed items are not passed on
                });
            }
        if (sb.Length == 0 && r["structuredContent"] is JsonNode structured) sb.Append(structured.ToJsonString());
        return new McpCallResult(isError, sb.ToString());
    }

    private async Task<JsonNode?> RequestAsync(string method, JsonObject @params, CancellationToken ct)
    {
        if (!_alive) throw new McpException("the server connection is closed");
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params }, ct);
            return await tcs.Task.WaitAsync(ct);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task WriteAsync(JsonObject msg, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString() + "\n");
        await _writeLock.WaitAsync(ct);
        try
        {
            await _toServer.WriteAsync(bytes, ct);
            await _toServer.FlushAsync(ct);
        }
        catch (IOException) { Fail("the server stopped reading"); throw new McpException("the server connection is closed"); }
        finally { _writeLock.Release(); }
    }

    private async Task ReadLoopAsync()
    {
        var buf = new byte[64 * 1024];
        var line = new MemoryStream();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var n = await _fromServer.ReadAsync(buf, _stop.Token);
                if (n == 0) { Fail("the server exited"); return; }
                var start = 0;
                for (var i = 0; i < n; i++)
                {
                    if (buf[i] != (byte)'\n') continue;
                    line.Write(buf, start, i - start);
                    start = i + 1;
                    Handle(line.ToArray());
                    line.SetLength(0);
                }
                line.Write(buf, start, n - start);
                if (line.Length > MaxMessageBytes) { Fail("the server sent a message over the size limit"); return; }
            }
        }
        catch (OperationCanceledException) { Fail("the server connection was closed"); }
        catch (Exception) { Fail("the server connection broke"); }   // whatever stopped the reader, nobody is reading replies any more
    }

    private void Handle(byte[] raw)
    {
        if (raw.Length == 0) return;
        JsonObject? msg;
        try { msg = JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { return; }                       // servers may log junk to stdout; ignore lines that are not JSON
        if (msg == null) return;

        var hasMethod = msg["method"] != null;
        var idNode = msg["id"];
        if (!hasMethod && idNode is JsonValue idv && idv.TryGetValue<long>(out var id))
        {
            if (!_pending.TryGetValue(id, out var tcs)) return;
            if (msg["error"] is JsonObject err)
                tcs.TrySetException(new McpException("server error: " + Short(Redactor.Redact(Str(err["message"]) ?? "unknown"))));
            else tcs.TrySetResult(msg["result"]);
            return;
        }
        if (hasMethod && idNode != null)
        {
            // A request from the server. None is supported. The refusal is sent from its own task: the reader must never wait for the
            // write lock, or a large outgoing call (blocked until the server reads) and a server blocked writing to us would wait on
            // each other for ever.
            var refusal = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = idNode.DeepClone(),
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "not supported by this client" },
            };
            _ = Task.Run(async () =>
            {
                try { await WriteAsync(refusal, _stop.Token); }
                catch (Exception) { /* the session is closing or broken; Fail() already ran or will */ }
            });
        }
        // Notifications (progress, logging, list_changed) are ignored. A changed tool list is caught on the next start.
    }

    private void Fail(string why)
    {
        _alive = false;
        foreach (var (_, tcs) in _pending) tcs.TrySetException(new McpException(why));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _alive = false;
        _stop.Cancel();
        Fail("the server connection was closed");
        try { await _onDispose(); } catch { /* best effort */ }
        try { _toServer.Dispose(); } catch { }
        try { _fromServer.Dispose(); } catch { }
        if (_reader != null) try { await _reader.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        _stop.Dispose();
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static string Short(string s) => s.Length <= 300 ? s : s[..300] + "…";
}
