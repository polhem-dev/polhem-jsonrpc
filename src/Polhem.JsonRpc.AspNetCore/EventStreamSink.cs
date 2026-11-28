using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Polhem.JsonRpc.Server;

namespace Polhem.JsonRpc.AspNetCore;

/// <summary>
/// Writes a streamed call to the HTTP response as server-sent events: one JSON-RPC message per event, and an SSE
/// comment when nothing has been written for the keep-alive interval (ADR-005, decision 2).
/// </summary>
internal sealed class EventStreamSink : IJsonRpcStreamSink, IAsyncDisposable
{
    internal const string ContentType = "text/event-stream";

    private static readonly byte[] s_dataPrefix = "data: "u8.ToArray();
    private static readonly byte[] s_ping = ": ping\n\n"u8.ToArray();

    private readonly HttpContext _httpContext;
    private readonly TimeSpan? _keepAliveInterval;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _stopPing;
    private Task? _pinger;
    private long _lastWrite;

    public EventStreamSink(HttpContext httpContext, TimeSpan? keepAliveInterval)
    {
        _httpContext = httpContext;
        _keepAliveInterval = keepAliveInterval;
    }

    /// <summary>
    /// Gets whether the event stream has started, so that the call can no longer be answered with a JSON body.
    /// </summary>
    public bool Started { get; private set; }

    public async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        var response = _httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = ContentType;
        response.Headers.CacheControl = "no-cache";
        // Asks nginx not to buffer the response; other proxies are configured by the host (ADR-005, Consequences).
        response.Headers["X-Accel-Buffering"] = "no";
        _httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        await response.StartAsync(cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        Started = true;
        Volatile.Write(ref _lastWrite, Stopwatch.GetTimestamp());

        if (_keepAliveInterval is { } interval)
        {
            _stopPing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _pinger = PingAsync(interval, _stopPing.Token);
        }
    }

    public ValueTask WriteAsync(JsonRpcRequest notification, CancellationToken cancellationToken)
        => WriteRawAsync(Event(JsonRpcSerializer.SerializeRequest(notification)), cancellationToken);

    /// <summary>
    /// Writes the final response as the last event. The keep-alive stops first, so nothing follows it.
    /// </summary>
    public async ValueTask WriteResponseAsync(JsonRpcResponse response, CancellationToken cancellationToken)
    {
        await StopPingAsync().ConfigureAwait(false);
        await WriteRawAsync(Event(JsonRpcSerializer.SerializeResponse(response)), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopPingAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    // The serializer writes JSON without indentation and escapes line breaks inside strings, so a message is always
    // one line and fits in one `data` field.
    private static byte[] Event(byte[] json)
    {
        var bytes = new byte[s_dataPrefix.Length + json.Length + 2];
        s_dataPrefix.CopyTo(bytes, 0);
        json.CopyTo(bytes, s_dataPrefix.Length);
        bytes[^2] = (byte)'\n';
        bytes[^1] = (byte)'\n';
        return bytes;
    }

    // Every event is flushed on its own, so that it reaches the caller now and not with the next one.
    private async ValueTask WriteRawAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var body = _httpContext.Response.Body;
            await body.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await body.FlushAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _lastWrite, Stopwatch.GetTimestamp());
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PingAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var idle = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastWrite));
                if (idle < interval)
                {
                    await Task.Delay(interval - idle, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                await WriteRawAsync(s_ping, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped: the call has ended or the caller went away.
        }
    }

    // A write that failed in the keep-alive faults its task, and awaiting it here passes the failure on to the write
    // of the final response, where the handler sees it.
    private async ValueTask StopPingAsync()
    {
        if (_stopPing is null) { return; }
        await _stopPing.CancelAsync().ConfigureAwait(false);
        try
        {
            await _pinger!.ConfigureAwait(false);
        }
        finally
        {
            _stopPing.Dispose();
            _stopPing = null;
            _pinger = null;
        }
    }
}
