namespace Polhem.JsonRpc.AspNetCore;

/// <summary>
/// Settings for <see cref="JsonRpcHttpHandler"/>.
/// </summary>
/// <remarks>
/// The handler reads these settings on each request, so a change applies from the next request on.
/// </remarks>
public sealed class JsonRpcHttpOptions
{
    /// <summary>
    /// Gets or sets the largest request body accepted, in bytes. A larger body is answered with HTTP 413. The
    /// default is 4 MiB.
    /// </summary>
    public long MaxRequestBodySize { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// Gets or sets a function that chooses the HTTP status code of the answer to a single request, or <c>null</c>
    /// to answer every call with 200.
    /// </summary>
    /// <remarks>
    /// The JSON-RPC error is in the body whatever the status is. A host uses this to answer some errors with a 4xx or
    /// 5xx status, for proxies and logs that read the status. A batch is always answered with 200, because its responses
    /// may disagree, and so is an event stream, whose status is sent before its response is known.
    /// </remarks>
    public Func<JsonRpcResponse, int>? StatusCodeSelector { get; set; }

    /// <summary>
    /// Gets or sets how long an event stream may go without a write before the handler writes an SSE comment, or
    /// <c>null</c> to write none. The default is 15 seconds.
    /// </summary>
    /// <remarks>
    /// Proxies close connections that carry nothing for a while: nginx and AWS ALB after 60 seconds and Cloudflare
    /// after 100 by default. A client ignores the comment, and it is outside every payload.
    /// </remarks>
    public TimeSpan? StreamKeepAliveInterval
    {
        get => _streamKeepAliveInterval;
        set
        {
            if (value is { } interval) { ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero); }
            _streamKeepAliveInterval = value;
        }
    }

    private TimeSpan? _streamKeepAliveInterval = TimeSpan.FromSeconds(15);
}
