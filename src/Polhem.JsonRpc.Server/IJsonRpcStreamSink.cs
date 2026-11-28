namespace Polhem.JsonRpc.Server;

/// <summary>
/// Where <see cref="JsonRpcDispatcher.DispatchStreamingAsync"/> sends the notifications of a streamed call: the part of a
/// transport that writes them to the caller.
/// </summary>
/// <remarks>
/// A failure of the sink is a failure of the transport, not of the method: the dispatcher cancels the call and the
/// exception propagates from <see cref="JsonRpcDispatcher.DispatchStreamingAsync"/> instead of becoming an error
/// response, because the caller can no longer be reached.
/// </remarks>
public interface IJsonRpcStreamSink
{
    /// <summary>
    /// Called once, right before a streaming method runs and before its first item. It is not called for a method that
    /// does not stream, or for a call that fails before its method runs, so a transport that has not seen it answers
    /// as it would answer any call.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>A task that completes once the transport is ready for the items.</returns>
    ValueTask StartAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Sends one notification. Calls never overlap: the next one starts after the task this one returns has completed.
    /// </summary>
    /// <param name="notification">The notification.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>A task that completes once the notification has been sent.</returns>
    ValueTask WriteAsync(JsonRpcRequest notification, CancellationToken cancellationToken);
}
