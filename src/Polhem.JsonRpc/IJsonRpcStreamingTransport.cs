namespace Polhem.JsonRpc;

/// <summary>
/// A transport that can deliver a streamed call: a request answered by any number of notifications and then by its one
/// response.
/// </summary>
/// <remarks>
/// A transport that wraps another one implements this interface only when it can pass the notifications on. A
/// wrapper that implements only <see cref="IJsonRpcTransport"/> cannot carry a streamed call.
/// </remarks>
public interface IJsonRpcStreamingTransport : IJsonRpcTransport
{
    /// <summary>
    /// Sends one request and reads its answer as a stream.
    /// </summary>
    /// <param name="request">The request. It must have an id: a notification has no answer to stream.</param>
    /// <param name="onNotification">
    /// Called once for each notification that arrives before the response, in order. The next notification is not
    /// read until the task it returns has completed. A notification is a <see cref="JsonRpcRequest"/> whose
    /// <see cref="JsonRpcRequest.IsNotification"/> is <c>true</c>; the items of a streaming method arrive as
    /// <see cref="JsonRpcStreamItem.Method"/>, read with <see cref="JsonRpcStreamItem.ReadValue"/>.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The response, which comes after every notification.</returns>
    /// <remarks>
    /// When <paramref name="onNotification"/> throws, the call is cancelled and the exception propagates from this
    /// method.
    /// </remarks>
    Task<JsonRpcResponse> SendStreamingAsync(
        JsonRpcRequest request,
        Func<JsonRpcRequest, CancellationToken, ValueTask> onNotification,
        CancellationToken cancellationToken = default);
}
