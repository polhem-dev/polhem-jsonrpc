namespace Polhem.JsonRpc.Server;

/// <summary>
/// Runs around every call, after the method is resolved and before its parameters are bound.
/// </summary>
/// <remarks>
/// A filter can reject a call by throwing <see cref="JsonRpcErrorException"/>, rewrite
/// <see cref="JsonRpcRequest.Params"/> before calling <c>next</c> (for example to decrypt it), and rewrite
/// <see cref="JsonRpcRequestContext.Result"/> after <c>next</c> returns (for example to encrypt it).
/// <para>
/// The items of a streaming method do not pass through <see cref="JsonRpcRequestContext.Result"/>, which holds only the
/// result that ends the stream. A filter that transforms results transforms the items too, by setting
/// <see cref="JsonRpcRequestContext.StreamItemSerializer"/> before calling <c>next</c>, or refuses a call whose method
/// streams (<see cref="JsonRpcMethod.ItemType"/>); otherwise the items go out as the method wrote them. A filter placed
/// after one that sets <see cref="JsonRpcRequestContext.StreamItemSerializer"/>, such as <c>PayloadFilter</c> in
/// <c>Polhem.JsonRpc.Payload.Server</c>, wraps the function it finds rather than replacing it: replacing the payload
/// filter's function sends the items of an encrypted call unencrypted. A filter placed before <c>PayloadFilter</c>
/// cannot transform items: the payload filter refuses a streaming call that already has a function, so a filter that
/// transforms items runs after it.
/// </para>
/// </remarks>
public interface IJsonRpcFilter
{
    /// <summary>
    /// Runs the filter.
    /// </summary>
    /// <param name="context">The call.</param>
    /// <param name="next">The rest of the pipeline.</param>
    /// <returns>A task that completes when the filter and the rest of the pipeline have run.</returns>
    ValueTask InvokeAsync(JsonRpcRequestContext context, JsonRpcFilterDelegate next);
}
