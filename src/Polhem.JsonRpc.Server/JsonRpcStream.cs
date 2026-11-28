using System.Text.Json.Serialization.Metadata;

namespace Polhem.JsonRpc.Server;

/// <summary>
/// The writer the dispatcher passes to a streaming method: it hands each item to the call's state, which serializes it
/// in the order the items are sent.
/// </summary>
internal sealed class JsonRpcStream<T>(JsonRpcStreamState state, JsonTypeInfo typeInfo) : IJsonRpcStream<T>
{
    public CancellationToken CancellationToken => state.Token;

    public ValueTask WriteAsync(T item) => state.WriteAsync(item, typeInfo);
}
