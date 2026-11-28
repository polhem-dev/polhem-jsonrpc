namespace Polhem.JsonRpc.Server;

/// <summary>
/// Delivers requests straight to a dispatcher in the same process, without HTTP and without JSON text.
/// </summary>
/// <remarks>
/// Every call it delivers is marked <see cref="JsonRpcTransportKind.InProcess"/>.
/// <para>
/// The request is not serialized, so the server's filters see the same <see cref="JsonRpcRequest"/> object the
/// client's interceptors produced; a filter that changes it changes the caller's object.
/// </para>
/// <para>
/// A streamed call hands each notification to the caller's callback as the method writes it, and the method waits
/// for the callback. No limit on the size or number of items applies: there is no wire to protect.
/// </para>
/// </remarks>
public sealed class InProcessTransport : IJsonRpcStreamingTransport
{
    private readonly JsonRpcDispatcher _dispatcher;
    private readonly IServiceProvider? _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="InProcessTransport"/> class.
    /// </summary>
    /// <param name="dispatcher">The dispatcher that runs the calls.</param>
    /// <param name="services">The services the calls see, or <c>null</c>.</param>
    public InProcessTransport(JsonRpcDispatcher dispatcher, IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
        _services = services;
    }

    /// <summary>
    /// Gets values passed to every call as <see cref="JsonRpcTransportInfo.Items"/>, such as a credential the
    /// caller holds.
    /// </summary>
    public IDictionary<string, object?> Items { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <inheritdoc/>
    public Task<JsonRpcResponse?> SendAsync(JsonRpcRequest request, CancellationToken cancellationToken = default)
        => _dispatcher.DispatchAsync(request, CreateTransportInfo(), cancellationToken);

    /// <inheritdoc/>
    public Task<IReadOnlyList<JsonRpcResponse>> SendBatchAsync(IReadOnlyList<JsonRpcRequest> requests, CancellationToken cancellationToken = default)
        => _dispatcher.DispatchBatchAsync(requests, CreateTransportInfo(), cancellationToken);

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="request"/> is a notification.</exception>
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

        var response = await _dispatcher.DispatchStreamingAsync(request, CreateTransportInfo(), new CallbackSink(onNotification), cancellationToken)
            .ConfigureAwait(false);
        return response ?? throw new InvalidOperationException("The dispatcher did not answer a request that has an id.");
    }

    private JsonRpcTransportInfo CreateTransportInfo() => new(
        JsonRpcTransportKind.InProcess,
        _services,
        items: new Dictionary<string, object?>(Items, StringComparer.Ordinal));

    private sealed class CallbackSink(Func<JsonRpcRequest, CancellationToken, ValueTask> onNotification) : IJsonRpcStreamSink
    {
        public ValueTask StartAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask WriteAsync(JsonRpcRequest notification, CancellationToken cancellationToken)
            => onNotification(notification, cancellationToken);
    }
}
