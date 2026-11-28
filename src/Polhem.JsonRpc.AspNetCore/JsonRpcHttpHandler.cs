using System.Net.Mime;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Polhem.JsonRpc.Server;

namespace Polhem.JsonRpc.AspNetCore;

/// <summary>
/// Answers JSON-RPC calls that arrive over HTTP POST. <see cref="JsonRpcEndpointRouteBuilderExtensions.MapJsonRpc"/> routes to it, and an MVC controller can
/// call it as well.
/// </summary>
public sealed class JsonRpcHttpHandler
{
    private const string JsonContentType = "application/json; charset=utf-8";

    private readonly JsonRpcDispatcher _dispatcher;
    private readonly JsonRpcHttpOptions _options;

    private const int InitialBufferBytes = 64 * 1024;

    /// <summary>
    /// Initializes a new instance of the <see cref="JsonRpcHttpHandler"/> class.
    /// </summary>
    /// <param name="dispatcher">The dispatcher that runs the calls.</param>
    /// <param name="options">The HTTP settings.</param>
    public JsonRpcHttpHandler(JsonRpcDispatcher dispatcher, JsonRpcHttpOptions options)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(options);
        _dispatcher = dispatcher;
        _options = options;
    }

    /// <summary>
    /// Answers one HTTP request.
    /// </summary>
    /// <param name="httpContext">The HTTP request.</param>
    /// <returns>A task that completes when the answer is written.</returns>
    /// <remarks>
    /// A body that is not <c>application/json</c> is answered with 415, one larger than
    /// <see cref="JsonRpcHttpOptions.MaxRequestBodySize"/> with 413, and a message that holds only notifications
    /// with 204 and no body. Every call this handler delivers is marked <see cref="JsonRpcTransportKind.Http"/>.
    /// <para>
    /// A single request whose <c>Accept</c> header names <c>text/event-stream</c> may call a streaming method: the
    /// answer is then an event stream that carries the method's items and, last, its response. Any other call is
    /// answered with JSON, as before. <see cref="JsonRpcHttpOptions.StatusCodeSelector"/> does not apply to an event
    /// stream, whose status is sent before the method ends.
    /// </para>
    /// </remarks>
    public async Task HandleAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var request = httpContext.Request;
        var aborted = httpContext.RequestAborted;

        if (!IsJson(request.ContentType))
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status415UnsupportedMediaType, "Unsupported media type").ConfigureAwait(false);
            return;
        }

        if (request.ContentLength > _options.MaxRequestBodySize)
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status413PayloadTooLarge, "Request too large").ConfigureAwait(false);
            return;
        }

        ReadOnlyMemory<byte>? body;
        try
        {
            body = await ReadBodyAsync(request.Body, request.ContentLength, _options.MaxRequestBodySize, aborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            // The caller went away; there is no one to answer.
            return;
        }

        if (body is not { } message)
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status413PayloadTooLarge, "Request too large").ConfigureAwait(false);
            return;
        }

        var transport = new JsonRpcTransportInfo(
            JsonRpcTransportKind.Http,
            httpContext.RequestServices,
            ReadHeaders(request.Headers),
            httpContext.Connection.RemoteIpAddress?.ToString());

        if (AcceptsEventStream(request.Headers) && ReadSingleRequest(message) is { } single)
        {
            await HandleStreamingAsync(httpContext, single, transport, aborted).ConfigureAwait(false);
            return;
        }

        JsonRpcDispatchResult result;
        try
        {
            result = await _dispatcher.DispatchMessageAsync(message, transport, aborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            return;
        }

        var content = result.Serialize();
        if (content is null)
        {
            httpContext.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var status = result.IsBatch ? StatusCodes.Status200OK : SelectStatus(result.Responses[0]);
        await WriteJsonAsync(httpContext, status, content, aborted).ConfigureAwait(false);
    }

    private async Task HandleStreamingAsync(HttpContext httpContext, JsonRpcRequest request, JsonRpcTransportInfo transport, CancellationToken aborted)
    {
        var sink = new EventStreamSink(httpContext, _options.StreamKeepAliveInterval);
        await using (sink.ConfigureAwait(false))
        {
            try
            {
                var response = await _dispatcher.DispatchStreamingAsync(request, transport, sink, aborted).ConfigureAwait(false);
                if (sink.Started)
                {
                    if (response is not null) { await sink.WriteResponseAsync(response, aborted).ConfigureAwait(false); }
                    return;
                }

                // The method does not stream, or the call failed before it ran: written as JSON, with the chosen status.
                // A filter may still have answered it as a stream of no items (JsonRpcRequestContext.AcceptsStream).
                if (response is null)
                {
                    httpContext.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }
                await WriteJsonAsync(httpContext, SelectStatus(response), JsonRpcSerializer.SerializeResponse(response), aborted).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (aborted.IsCancellationRequested)
            {
                // The caller went away; there is no one to answer.
            }
            catch (IOException) when (aborted.IsCancellationRequested)
            {
                // The caller went away while the stream was written.
            }
        }
    }

    private int SelectStatus(JsonRpcResponse response) =>
        _options.StatusCodeSelector is { } select ? select(response) : StatusCodes.Status200OK;

    private static async Task WriteJsonAsync(HttpContext httpContext, int statusCode, byte[] content, CancellationToken cancellationToken)
    {
        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.ContentType = JsonContentType;
        await httpContext.Response.Body.WriteAsync(content, cancellationToken).ConfigureAwait(false);
    }

    // Only an explicit text/event-stream counts, not */* (ADR-005, decision 2), and not one the client gave a quality
    // of 0, which means "not acceptable".
    private static bool AcceptsEventStream(IHeaderDictionary headers)
    {
        if (!MediaTypeHeaderValue.TryParseList(headers.Accept, out var accepted)) { return false; }
        foreach (var mediaType in accepted)
        {
            if (mediaType.MediaType.Equals(EventStreamSink.ContentType, StringComparison.OrdinalIgnoreCase)
                && mediaType.Quality is not 0)
            {
                return true;
            }
        }
        return false;
    }

    // A batch is always answered with a JSON array (ADR-005, decision 2), so only a body that holds one valid request
    // takes the streaming path. Anything else goes the usual way, which reads the body again and answers its errors.
    private static JsonRpcRequest? ReadSingleRequest(ReadOnlyMemory<byte> message)
    {
        var span = message.Span;
        if (span.StartsWith("\uFEFF"u8)) { span = span[3..]; }
        span = span.TrimStart(" \t\r\n"u8);
        if (span.IsEmpty || span[0] != (byte)'{') { return null; }

        var parsed = JsonRpcSerializer.ReadRequests(message);
        return !parsed.IsBatch && parsed.Entries.Count == 1 && parsed.Entries[0].IsValid ? parsed.Entries[0].Request : null;
    }

    private static bool IsJson(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
        && mediaType.MediaType.Equals(MediaTypeNames.Application.Json, StringComparison.OrdinalIgnoreCase);

    // The body is read once and handed on without the copy ToArray would make. Content-Length is what the caller claims,
    // before it has sent anything: it only sizes the first buffer up to InitialBufferBytes, so memory grows with the
    // bytes that actually arrive, and the count is checked against the limit as it reads.
    private static async Task<ReadOnlyMemory<byte>?> ReadBodyAsync(Stream body, long? length, long limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(length is > 0 ? (int)Math.Min(length.Value, InitialBufferBytes) : 0);
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit) { return null; }
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return new ReadOnlyMemory<byte>(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static Dictionary<string, string> ReadHeaders(IHeaderDictionary headers)
    {
        var result = new Dictionary<string, string>(headers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in headers)
        {
            result[name] = values.ToString();
        }
        return result;
    }

    private static async Task WriteErrorAsync(HttpContext httpContext, int statusCode, string message)
    {
        var response = JsonRpcResponse.Failure(JsonRpcId.Null, new JsonRpcError(JsonRpcErrorCodes.InvalidRequest, message));
        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.ContentType = JsonContentType;
        await httpContext.Response.Body.WriteAsync(JsonRpcSerializer.SerializeResponse(response), httpContext.RequestAborted).ConfigureAwait(false);
    }
}
