using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mime;
using System.Text.Json;

namespace Polhem.JsonRpc.Client;

/// <summary>
/// Sends JSON-RPC requests as HTTP POST requests.
/// </summary>
/// <remarks>
/// A JSON-RPC answer is read whatever the HTTP status is, because some servers answer errors with 4xx or 5xx and an
/// error object in the body. A body that is not a JSON-RPC answer raises <see cref="HttpRequestException"/> when the
/// status is not a success, and <see cref="JsonException"/> otherwise.
/// <para>
/// A streamed call asks for <c>text/event-stream</c> and reads the event stream as it arrives, within
/// <see cref="MaxStreamEventSize"/>, <see cref="MaxStreamSize"/> and <see cref="StreamIdleTimeout"/>. A server that
/// answers a streamed call with JSON instead is held to the same limits, as a stream of one event, because
/// <see cref="HttpClient"/> buffers and times none of a body read as it arrives. A limit that is reached ends the HTTP
/// request, which cancels the call on the server too. The properties are read when the answer to a call starts to
/// arrive.
/// </para>
/// </remarks>
public sealed class HttpTransport : IJsonRpcStreamingTransport
{
    private const string EventStreamMediaType = "text/event-stream";
    private const int AnswerReadSize = 16 * 1024;

    private readonly HttpClient _httpClient;
    private readonly Uri? _endpoint;
    private int _maxStreamEventSize = 4 * 1024 * 1024;
    private long? _maxStreamSize = 64L * 1024 * 1024;
    private TimeSpan? _streamIdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Initializes a new instance of the <see cref="HttpTransport"/> class.
    /// </summary>
    /// <param name="httpClient">The client that sends the requests. Add headers with its handlers.</param>
    /// <param name="endpoint">The endpoint, absolute or relative to <see cref="HttpClient.BaseAddress"/>; <c>null</c> posts to the base address itself.</param>
    public HttpTransport(HttpClient httpClient, Uri? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _endpoint = endpoint;
    }

    /// <summary>
    /// Gets or sets the largest event of a stream, items and the final response alike, in bytes. The default is 4 MiB.
    /// It also bounds the body of a JSON answer to a streamed call.
    /// </summary>
    /// <remarks>
    /// A larger event raises <see cref="InvalidDataException"/>. The reader stops at the limit, before the end of the
    /// line that crosses it.
    /// </remarks>
    public int MaxStreamEventSize
    {
        get => _maxStreamEventSize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxStreamEventSize = value;
        }
    }

    /// <summary>
    /// Gets or sets the most bytes one stream may hold, or <c>null</c> for no limit. The default is 64 MiB. It also
    /// bounds the body of a JSON answer to a streamed call, when it is smaller than <see cref="MaxStreamEventSize"/>.
    /// </summary>
    /// <remarks>A longer stream raises <see cref="InvalidDataException"/>.</remarks>
    public long? MaxStreamSize
    {
        get => _maxStreamSize;
        set
        {
            if (value is { } size) { ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size); }
            _maxStreamSize = value;
        }
    }

    /// <summary>
    /// Gets or sets how long a stream, or a JSON answer to a streamed call, may go without any data, keep-alive comments
    /// included, before the connection counts as lost, or <c>null</c> to wait as long as the call may last. The default
    /// is 60 seconds.
    /// </summary>
    /// <remarks>
    /// A stream that stays silent longer raises <see cref="TimeoutException"/>. The time the caller's callback takes is
    /// not counted. <see cref="HttpClient.Timeout"/> stops applying once the headers of a stream have arrived, so the
    /// time for the whole call is <see cref="JsonRpcClientOptions.Timeout"/>.
    /// </remarks>
    public TimeSpan? StreamIdleTimeout
    {
        get => _streamIdleTimeout;
        set
        {
            if (value is { } timeout) { ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero); }
            _streamIdleTimeout = value;
        }
    }

    /// <inheritdoc/>
    public async Task<JsonRpcResponse?> SendAsync(JsonRpcRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var responses = await PostAsync(JsonRpcSerializer.SerializeRequest(request), cancellationToken).ConfigureAwait(false);
        if (request.IsNotification || responses.Count == 0) { return null; }
        return Single(responses);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<JsonRpcResponse>> SendBatchAsync(IReadOnlyList<JsonRpcRequest> requests, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        return PostAsync(JsonRpcSerializer.SerializeRequests(requests), cancellationToken);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="request"/> is a notification.</exception>
    /// <exception cref="InvalidDataException">An event, the stream, or a JSON answer is larger than its limit.</exception>
    /// <exception cref="TimeoutException">The stream, or a JSON answer, carried no data for <see cref="StreamIdleTimeout"/>.</exception>
    public async Task<JsonRpcResponse> SendStreamingAsync(
        JsonRpcRequest request,
        Func<JsonRpcRequest, CancellationToken, ValueTask> onNotification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onNotification);
        if (request.IsNotification)
        {
            throw new ArgumentException("A streamed call needs a request id: a notification has no answer to stream.", nameof(request));
        }

        using var content = CreateContent(JsonRpcSerializer.SerializeRequest(request));
        using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = content };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        // Disposing the response before its end aborts the request, which is how every failure below cancels the server.
        using var response = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
        {
            // A method that does not stream, or a call refused before it ran, is answered with JSON.
            var responses = ParseResponses(response, await ReadAnswerAsync(response, cancellationToken).ConfigureAwait(false));
            return responses.Count == 0
                ? throw new JsonException("The server did not answer the request.")
                : Single(responses);
        }

        response.EnsureSuccessStatusCode();
        return await ReadEventStreamAsync(response, onNotification, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonRpcResponse> ReadEventStreamAsync(
        HttpResponseMessage response,
        Func<JsonRpcRequest, CancellationToken, ValueTask> onNotification,
        CancellationToken cancellationToken)
    {
        var idleTimeout = _streamIdleTimeout;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            var reader = new ServerSentEventReader(body, _maxStreamEventSize, _maxStreamSize, ResetIdle);
            while (true)
            {
                ResetIdle();
                byte[]? data;
                try
                {
                    data = await reader.ReadEventAsync(idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (idle.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw StreamIdle(idleTimeout);
                }

                if (data is null) { throw new JsonException("The event stream ended before the final response."); }

                // The callback's time is not idle time: the reader is waiting for the caller, not for the server.
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (ReadMessage(data, out var notification) is { } final) { return final; }
                await onNotification(notification!, cancellationToken).ConfigureAwait(false);
            }
        }

        void ResetIdle()
        {
            if (idleTimeout is { } timeout) { idle.CancelAfter(timeout); }
        }
    }

    // A streamed call is sent with ResponseHeadersRead, so HttpClient neither buffers nor times a JSON answer to it.
    // The answer is held to the limits of a stream that holds one event instead.
    private async Task<byte[]> ReadAnswerAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var maxSize = _maxStreamSize is { } streamSize && streamSize < _maxStreamEventSize ? (int)streamSize : _maxStreamEventSize;
        var limitName = maxSize == _maxStreamEventSize ? nameof(MaxStreamEventSize) : nameof(MaxStreamSize);
        var idleTimeout = _streamIdleTimeout;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            var buffer = new ArrayBufferWriter<byte>();
            while (true)
            {
                if (idleTimeout is { } timeout) { idle.CancelAfter(timeout); }
                int read;
                try
                {
                    // Sliced, because GetMemory may hand out more than it was asked for, and a read past the limit should
                    // stay small.
                    read = await body.ReadAsync(buffer.GetMemory(AnswerReadSize)[..AnswerReadSize], idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (idle.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw StreamIdle(idleTimeout);
                }

                if (read == 0) { return buffer.WrittenSpan.ToArray(); }
                buffer.Advance(read);
                if (buffer.WrittenCount > maxSize)
                {
                    throw new InvalidDataException($"The JSON answer to a streamed call is larger than HttpTransport.{limitName} ({maxSize} bytes).");
                }
            }
        }
    }

    private static TimeoutException StreamIdle(TimeSpan? idleTimeout) =>
        new($"The answer to a streamed call carried no data for {idleTimeout}, longer than HttpTransport.StreamIdleTimeout.");

    // An event holds one JSON-RPC message: a notification, or the final response.
    private static JsonRpcResponse? ReadMessage(byte[] data, out JsonRpcRequest? notification)
    {
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("method", out _))
        {
            var parsed = JsonRpcSerializer.ReadRequest(root);
            if (parsed.Request is not { IsNotification: true } request)
            {
                throw new JsonException("The server sent a request in the event stream; only notifications and the final response may appear there.");
            }
            notification = request;
            return null;
        }

        notification = null;
        return JsonRpcSerializer.ReadResponse(root);
    }

    private static JsonRpcResponse Single(IReadOnlyList<JsonRpcResponse> responses) => responses.Count == 1
        ? responses[0]
        : throw new JsonException("The server answered a single request with more than one response.");

    private static ByteArrayContent CreateContent(byte[] body)
    {
        var content = new ByteArrayContent(body);
        // A new value for each request: a handler may change the header value in place, and a shared one would carry the
        // change into every later request of the process.
        content.Headers.ContentType = new MediaTypeHeaderValue(MediaTypeNames.Application.Json) { CharSet = "utf-8" };
        return content;
    }

    private async Task<IReadOnlyList<JsonRpcResponse>> PostAsync(byte[] body, CancellationToken cancellationToken)
    {
        using var content = CreateContent(body);
        using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = content };
        // Named on the request, so that an Accept in HttpClient.DefaultRequestHeaders is not added to it. A server takes
        // text/event-stream as a caller that reads a stream, and the payload filter then seals even an ordinary method's
        // result as the end of a stream, which an ordinary call cannot open (ADR-005, decision 7).
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));
        using var response = await _httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
        return await ReadResponsesAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<JsonRpcResponse>> ReadResponsesAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        => ParseResponses(response, await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));

    private static IReadOnlyList<JsonRpcResponse> ParseResponses(HttpResponseMessage response, byte[] bytes)
    {
        if (response.StatusCode == HttpStatusCode.NoContent || bytes.Length == 0)
        {
            response.EnsureSuccessStatusCode();
            return [];
        }

        try
        {
            return JsonRpcSerializer.ReadResponses(bytes);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            response.EnsureSuccessStatusCode();
            throw;
        }
    }
}
