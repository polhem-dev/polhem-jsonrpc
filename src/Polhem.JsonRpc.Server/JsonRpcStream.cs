using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Polhem.JsonRpc.Server;

/// <summary>
/// The writer the dispatcher passes to a streaming method: it serializes each item and hands it to the call's state.
/// </summary>
internal sealed class JsonRpcStream<T>(JsonRpcStreamState state, JsonTypeInfo typeInfo) : IJsonRpcStream<T>
{
    public CancellationToken CancellationToken => state.Token;

    public ValueTask WriteAsync(T item) => state.WriteAsync(JsonSerializer.SerializeToElement(item, typeInfo));
}
