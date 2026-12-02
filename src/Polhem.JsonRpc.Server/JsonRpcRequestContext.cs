using System.Text.Json;

namespace Polhem.JsonRpc.Server;

/// <summary>
/// One call as it passes through the dispatcher: the request, what the transport knows about it, the resolved
/// method and, once it has run, the result.
/// </summary>
public sealed class JsonRpcRequestContext
{
    private Dictionary<string, object?>? _items;
    private IDictionary<string, object?>? _messageItems;

    /// <summary>
    /// Initializes a new instance of the <see cref="JsonRpcRequestContext"/> class.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="transport">What the transport knows about the call.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    public JsonRpcRequestContext(JsonRpcRequest request, JsonRpcTransportInfo transport, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(transport);
        Request = request;
        Transport = transport;
        CancellationToken = cancellationToken;
    }

    /// <summary>
    /// Gets the request. A filter may rewrite its <see cref="JsonRpcRequest.Params"/>.
    /// </summary>
    public JsonRpcRequest Request { get; }

    /// <summary>
    /// Gets what the transport knows about the call.
    /// </summary>
    public JsonRpcTransportInfo Transport { get; }

    /// <summary>
    /// Gets the services of the call's scope, or <c>null</c> when there are none.
    /// </summary>
    public IServiceProvider? Services => Transport.Services;

    /// <summary>
    /// Gets a token that cancels the call.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Gets the resolved method, or <c>null</c> before resolution.
    /// </summary>
    public JsonRpcMethod? Method { get; internal set; }

    /// <summary>
    /// Gets or sets the value the method returned, before it is serialized. It is set when the method returns.
    /// </summary>
    /// <remarks>
    /// A filter that writes the answer in its own form, such as a host's payload envelope, reads this value after
    /// calling <c>next</c> and sets <see cref="Result"/>; the value is then never serialized with
    /// <see cref="JsonRpcServerOptions.SerializerOptions"/>.
    /// </remarks>
    public object? ReturnValue { get; set; }

    /// <summary>
    /// Gets or sets the declared type of <see cref="ReturnValue"/> (the result type of a task), or <c>null</c> when
    /// the method returns nothing.
    /// </summary>
    public Type? ReturnType { get; set; }

    /// <summary>
    /// Gets or sets the result of the call as JSON. A filter sets it to answer in its own form; when no filter does,
    /// <see cref="ReturnValue"/> is serialized after the filters have run.
    /// </summary>
    /// <remarks>
    /// A filter that needs the serialized result after calling <c>next</c>, for example to encrypt it, calls
    /// <see cref="GetResult"/> instead of reading this property.
    /// </remarks>
    public JsonElement? Result { get; set; }

    internal JsonSerializerOptions? SerializerOptions { get; set; }

    internal JsonRpcStreamState? Stream { get; set; }

    /// <summary>
    /// Gets whether the caller can receive a stream: the call came through
    /// <see cref="JsonRpcDispatcher.DispatchStreamingAsync"/>, alone and not as a notification. It is true for a method
    /// that does not stream as well, whose answer then carries no items.
    /// </summary>
    /// <remarks>
    /// A filter that writes the answer in its own form uses it to answer a streaming caller in the form of a stream,
    /// even when the method writes no items, as the payload envelope binds the result of a stream (ADR-005, decision 7).
    /// </remarks>
    public bool AcceptsStream => Stream is not null && !Request.IsNotification;

    /// <summary>
    /// Gets or sets a function that turns each item of a streaming method into the <c>value</c> of its <c>rpc.item</c>
    /// notification, or <c>null</c> to serialize the item with <see cref="JsonRpcServerOptions.SerializerOptions"/>.
    /// </summary>
    /// <remarks>
    /// A filter sets it before calling <c>next</c>, as a host's payload envelope seals each item. It is called for one
    /// item at a time, in the order the items are sent, so it may count them. An exception it throws fails that write,
    /// and the method sees it.
    /// <para>
    /// WARNING: the dispatcher reads the property once, when the method is about to run, so whatever the innermost filter
    /// left there is used. A filter placed after one that seals the items should wrap the function it finds rather than
    /// replace it or set it to <c>null</c>: the items of an encrypted call would otherwise go out unsealed, and the client
    /// refusing them comes too late to keep them secret. Nothing checks this. The other order is checked:
    /// <c>PayloadFilter</c> refuses a streaming call whose function a filter before it has already set.
    /// </para>
    /// </remarks>
    public Func<object?, JsonElement>? StreamItemSerializer { get; set; }

    /// <summary>
    /// Gets the result as JSON: <see cref="Result"/> when it is set, otherwise <see cref="ReturnValue"/> serialized
    /// with <see cref="JsonRpcServerOptions.SerializerOptions"/>. The serialized value is kept in
    /// <see cref="Result"/>.
    /// </summary>
    /// <returns>The result, or <c>null</c> when the method returned nothing.</returns>
    public JsonElement? GetResult()
    {
        if (Result is not null || ReturnValue is null || ReturnType is null) { return Result; }
        var options = SerializerOptions ?? throw new InvalidOperationException("The context has no serializer options.");
        Result = JsonSerializer.SerializeToElement(ReturnValue, options.GetTypeInfo(ReturnType));
        return Result;
    }

    /// <summary>
    /// Gets values that filters and the object factory share during this call. It starts with a copy of
    /// <see cref="JsonRpcTransportInfo.Items"/>.
    /// </summary>
    public IDictionary<string, object?> Items => _items ??= new Dictionary<string, object?>(Transport.Items, StringComparer.Ordinal);

    /// <summary>
    /// Gets values shared by every call of the message this call came in: the call alone, or all the calls of a batch.
    /// A filter keeps here what it accounts for the whole message, such as a budget the calls of a batch draw on together.
    /// </summary>
    /// <remarks>
    /// <see cref="JsonRpcDispatcher"/> runs the calls of a batch one after another, so they never use it at the same time.
    /// A message is assumed to come from one caller, as an HTTP request does: a custom transport that joins the calls of
    /// different callers into one batch makes them share what is kept here, a decompression budget included.
    /// </remarks>
    public IDictionary<string, object?> MessageItems
    {
        get => _messageItems ??= new Dictionary<string, object?>(StringComparer.Ordinal);
        internal set => _messageItems = value;
    }
}
