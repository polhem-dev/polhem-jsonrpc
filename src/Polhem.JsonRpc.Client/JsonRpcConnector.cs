using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Polhem.JsonRpc.Client;

/// <summary>
/// Calls the methods of a JSON-RPC server.
/// </summary>
/// <remarks>
/// The connector is thread-safe and meant to be shared. It reads its <see cref="JsonRpcClientOptions"/> when it is
/// created, interceptors included, so later changes to them do not reach it. An error response is thrown as
/// <see cref="JsonRpcErrorException"/>, or as the exception <see cref="JsonRpcClientOptions.ErrorMapper"/> returns.
/// </remarks>
public sealed class JsonRpcConnector
{
    private readonly IJsonRpcTransport _transport;
    private readonly JsonSerializerOptions _serializerOptions;
    private readonly Func<JsonRpcId>? _idGenerator;
    private readonly TimeSpan? _timeout;
    private readonly Func<JsonRpcError, Exception?>? _errorMapper;
    private readonly IJsonRpcClientInterceptor[] _interceptors;
    private const string ItemMethod = "rpc.item";

    private long _lastId;

    /// <summary>
    /// Initializes a new instance of the <see cref="JsonRpcConnector"/> class.
    /// </summary>
    /// <param name="transport">The transport, such as <see cref="HttpTransport"/>.</param>
    /// <param name="options">The settings, or <c>null</c> for the defaults.</param>
    public JsonRpcConnector(IJsonRpcTransport transport, JsonRpcClientOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        options ??= new JsonRpcClientOptions();
        _serializerOptions = WithResolver(options.SerializerOptions);
        _idGenerator = options.IdGenerator;
        _timeout = options.Timeout;
        _errorMapper = options.ErrorMapper;
        _interceptors = [.. options.Interceptors];
    }

    /// <summary>
    /// Calls a method and returns its result.
    /// </summary>
    /// <typeparam name="TResult">The type of the result.</typeparam>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The parameters, serialized as the <c>params</c> object, or <c>null</c> for none.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The result, or the default value when the method returns nothing.</returns>
    /// <exception cref="JsonRpcErrorException">The server answered with an error.</exception>
    public async Task<TResult?> InvokeAsync<TResult>(string method, object? parameters = null, CancellationToken cancellationToken = default)
        => ReadResult<TResult>(await CallAsync(method, parameters, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Calls a method that returns nothing, and waits for the server to confirm it ran.
    /// </summary>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The parameters, or <c>null</c> for none.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>A task that completes when the server has answered.</returns>
    /// <exception cref="JsonRpcErrorException">The server answered with an error.</exception>
    public async Task InvokeAsync(string method, object? parameters, CancellationToken cancellationToken)
        => ThrowIfError(await CallAsync(method, parameters, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Calls a streaming method: its items reach <paramref name="onItem"/> as the server writes them, and its result is
    /// returned once it has ended.
    /// </summary>
    /// <typeparam name="TItem">The type of an item, <c>{Action}Item</c> on the server.</typeparam>
    /// <typeparam name="TResult">The type of the result.</typeparam>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The parameters, serialized as the <c>params</c> object, or <c>null</c> for none.</param>
    /// <param name="onItem">Called for each item, one at a time and in order; the next item is read after the task it
    /// returns has completed, so a slow callback slows the server down.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The result, or the default value when the method returns nothing.</returns>
    /// <exception cref="JsonRpcErrorException">The server answered with an error. Items written before it have already
    /// reached <paramref name="onItem"/>.</exception>
    /// <exception cref="NotSupportedException">The transport does not implement <see cref="IJsonRpcStreamingTransport"/>.</exception>
    /// <remarks>
    /// A method that does not stream is answered as <see cref="InvokeAsync{TResult}"/> answers it, with no items;
    /// over HTTP its answer is held to the limits of a stream, such as <see cref="HttpTransport.MaxStreamEventSize"/>.
    /// An exception <paramref name="onItem"/> throws aborts the call, which for HTTP cancels it on the server, and
    /// propagates. <see cref="JsonRpcClientOptions.Timeout"/> covers the whole call, items included.
    /// </remarks>
    public async Task<TResult?> InvokeStreamingAsync<TItem, TResult>(
        string method,
        object? parameters,
        Func<TItem, CancellationToken, ValueTask> onItem,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onItem);
        if (_transport is not IJsonRpcStreamingTransport streaming)
        {
            throw new NotSupportedException($"The transport {_transport.GetType().Name} cannot stream: it does not implement IJsonRpcStreamingTransport.");
        }

        var request = CreateRequest(method, parameters, isNotification: false);
        using var timeout = CreateTimeout(cancellationToken);
        var token = timeout?.Token ?? cancellationToken;

        await BeforeSendAsync(request, token).ConfigureAwait(false);
        var response = await streaming.SendStreamingAsync(
            request,
            (notification, itemToken) => OnNotificationAsync(request.Id, notification, onItem, itemToken),
            token).ConfigureAwait(false);
        await AfterReceiveAsync(request, response, token).ConfigureAwait(false);
        ThrowIfOtherId(request, response);
        return ReadResult<TResult>(response);
    }

    /// <summary>
    /// Sends a notification: a call the server does not answer, so its outcome is not known.
    /// </summary>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The parameters, or <c>null</c> for none.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>A task that completes when the notification is sent.</returns>
    public async Task NotifyAsync(string method, object? parameters = null, CancellationToken cancellationToken = default)
    {
        var request = CreateRequest(method, parameters, isNotification: true);
        await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a batch: several calls sent in one message.
    /// </summary>
    /// <returns>The batch. Add calls to it, then send it with <see cref="JsonRpcBatch.SendAsync"/>.</returns>
    public JsonRpcBatch CreateBatch() => new(this);

    private async Task<JsonRpcResponse> CallAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        var request = CreateRequest(method, parameters, isNotification: false);
        var response = await SendAsync(request, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException("The server did not answer the request.");

        ThrowIfOtherId(request, response);
        return response;
    }

    // A null id is accepted: a server answers a request it could not read under one, and a response without an id,
    // from a server that predates the specification, reads as one. Only the id of another request is refused.
    private static void ThrowIfOtherId(JsonRpcRequest request, JsonRpcResponse response)
    {
        if (response.Id != request.Id && response.Id != JsonRpcId.Null)
        {
            throw new JsonException("The server answered with the id of another request.");
        }
    }

    // NOTE: the name and the shape of an item notification are the server's `JsonRpcStreamState.ItemMethod` and its
    // params, fixed by ADR-005, decision 2. Other notifications are not for this call to read, and are skipped.
    private async ValueTask OnNotificationAsync<TItem>(JsonRpcId id, JsonRpcRequest notification,
        Func<TItem, CancellationToken, ValueTask> onItem, CancellationToken cancellationToken)
    {
        if (!string.Equals(notification.Method, ItemMethod, StringComparison.Ordinal)) { return; }
        if (notification.Params is not { ValueKind: JsonValueKind.Object } itemParams
            || !itemParams.TryGetProperty("id", out var itemId)
            || !IsId(itemId, id)
            || !itemParams.TryGetProperty("value", out var value))
        {
            throw new JsonException("The server sent an item that does not belong to this call.");
        }
        await onItem(ReadValue<TItem>(value)!, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsId(JsonElement element, JsonRpcId id) => element.ValueKind switch
    {
        JsonValueKind.String => id.Kind == JsonRpcIdKind.String && element.ValueEquals(id.StringValue),
        JsonValueKind.Number => id.Kind == JsonRpcIdKind.Number && element.TryGetInt64(out var number) && number == id.NumberValue,
        _ => false,
    };

    internal JsonRpcRequest CreateRequest(string method, object? parameters, bool isNotification)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        JsonElement? element = null;
        if (parameters is not null)
        {
            // A JsonElement is already JSON, as PayloadProcessor.Wrap returns it; serializing it would need the application's
            // serializer context to list JsonElement, which nothing tells an application under Native AOT to do.
            // Cloned, so the request does not depend on the caller's document staying alive until a batch is sent.
            var value = parameters is JsonElement json
                ? json.Clone()
                : JsonSerializer.SerializeToElement(parameters, _serializerOptions.GetTypeInfo(parameters.GetType()));
            if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                throw new ArgumentException("Parameters must serialize to a JSON object or array.", nameof(parameters));
            }
            element = value;
        }
        var id = isNotification ? JsonRpcId.None : NextId();
        return new JsonRpcRequest(method, element, id);
    }

    internal async Task<JsonRpcResponse?> SendAsync(JsonRpcRequest request, CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(cancellationToken);
        var token = timeout?.Token ?? cancellationToken;

        await BeforeSendAsync(request, token).ConfigureAwait(false);
        var response = await _transport.SendAsync(request, token).ConfigureAwait(false);
        if (response is not null)
        {
            await AfterReceiveAsync(request, response, token).ConfigureAwait(false);
        }
        return response;
    }

    internal async Task<IReadOnlyList<JsonRpcResponse>> SendBatchAsync(IReadOnlyList<JsonRpcRequest> requests, Func<JsonRpcResponse, JsonRpcRequest?> findRequest, CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(cancellationToken);
        var token = timeout?.Token ?? cancellationToken;

        foreach (var request in requests)
        {
            await BeforeSendAsync(request, token).ConfigureAwait(false);
        }
        var responses = await _transport.SendBatchAsync(requests, token).ConfigureAwait(false);
        foreach (var response in responses)
        {
            if (findRequest(response) is { } request)
            {
                await AfterReceiveAsync(request, response, token).ConfigureAwait(false);
            }
        }
        return responses;
    }

    internal TResult? ReadResult<TResult>(JsonRpcResponse response)
    {
        ThrowIfError(response);
        return response.Result is { } result ? ReadValue<TResult>(result) : default;
    }

    private T? ReadValue<T>(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) { return default; }

        // Handed over as it is: deserializing into a JsonElement would need the application's serializer context to
        // list JsonElement, which nothing tells an application under Native AOT to do.
        if (typeof(T) == typeof(JsonElement) || typeof(T) == typeof(JsonElement?))
        {
            return (T)(object)value;
        }
        return (T?)value.Deserialize(_serializerOptions.GetTypeInfo(typeof(T)));
    }

    private void ThrowIfError(JsonRpcResponse response)
    {
        if (response.Error is { } error)
        {
            throw _errorMapper?.Invoke(error) ?? new JsonRpcErrorException(error);
        }
    }

    // `GetTypeInfo` does not fall back to reflection the way `JsonSerializer.Serialize(value, options)` does, so
    // options without a resolver get the reflection-based one here, where reflection is allowed. Where it is not
    // (Native AOT, iOS), the options must carry a source-generated resolver; see `SerializerOptions`.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Reached only when JsonSerializer.IsReflectionEnabledByDefault is true. Trimmed and AOT builds set that feature switch to false, and the trimmer removes the branch.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Reached only when JsonSerializer.IsReflectionEnabledByDefault is true. AOT builds set that feature switch to false, and the branch is removed.")]
    private static JsonSerializerOptions WithResolver(JsonSerializerOptions options)
    {
        if (options.TypeInfoResolver is not null || !JsonSerializer.IsReflectionEnabledByDefault) { return options; }
        return new JsonSerializerOptions(options) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    }

    private JsonRpcId NextId()
    {
        if (_idGenerator is null) { return JsonRpcId.FromNumber(Interlocked.Increment(ref _lastId)); }
        var id = _idGenerator();
        return id.IsNone
            ? throw new InvalidOperationException("IdGenerator returned no id, which would make the call a notification.")
            : id;
    }

    private CancellationTokenSource? CreateTimeout(CancellationToken cancellationToken)
    {
        if (_timeout is not { } timeout) { return null; }
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(timeout);
        return source;
    }

    private async ValueTask BeforeSendAsync(JsonRpcRequest request, CancellationToken cancellationToken)
    {
        foreach (var interceptor in _interceptors)
        {
            await interceptor.OnRequestAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask AfterReceiveAsync(JsonRpcRequest request, JsonRpcResponse response, CancellationToken cancellationToken)
    {
        foreach (var interceptor in _interceptors)
        {
            await interceptor.OnResponseAsync(request, response, cancellationToken).ConfigureAwait(false);
        }
    }
}
