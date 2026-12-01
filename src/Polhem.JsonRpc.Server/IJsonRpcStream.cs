namespace Polhem.JsonRpc.Server;

/// <summary>
/// The writer a streaming method sends its items with, before it returns its response.
/// </summary>
/// <typeparam name="T">The item type, named <c>{Action}Item</c> under <see cref="JsonRpcNamingConventionPolicy"/>.</typeparam>
/// <remarks>
/// A streaming method takes it as its second parameter, for example
/// <c>Task&lt;RunResponse&gt; Run(RunRequest request, IJsonRpcStream&lt;RunItem&gt; stream)</c>. Each item reaches the caller
/// as an <c>rpc.item</c> notification whose <c>params</c> hold the request's <c>id</c> and the item as <c>value</c>.
/// </remarks>
public interface IJsonRpcStream<T>
{
    /// <summary>
    /// Gets a token that is cancelled when the call is, for example when the client disconnects. Pass it on to
    /// expensive work: the method has no other way to learn that nobody is reading. Work the method leaves running can
    /// still read it after the method has returned, but it is no longer cancelled then, even when the client
    /// disconnects; such work learns that the call has ended from the <see cref="InvalidOperationException"/> that
    /// <see cref="WriteAsync"/> throws.
    /// </summary>
    CancellationToken CancellationToken { get; }

    /// <summary>
    /// Sends one item.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>A task that completes once the transport has taken the item, so a slow reader slows the method down.</returns>
    /// <remarks>
    /// It may be called from several threads at once; the items are sent one at a time, in the order the calls
    /// acquire the writer.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The method has already completed.</exception>
    ValueTask WriteAsync(T item);
}
