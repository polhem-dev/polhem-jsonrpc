using System.Buffers;
using System.Text.Json;

namespace Polhem.JsonRpc;

/// <summary>
/// The notification that carries one item of a streamed call: method <c>rpc.item</c>, with <c>params</c> holding the
/// <c>id</c> of the request and the item as <c>value</c> (ADR-005, decision 2).
/// </summary>
/// <remarks>
/// The server writes items with <see cref="Create"/> and the client reads them with <see cref="ReadValue"/>, so both
/// ends share one definition of the wire. A transport of its own uses them the same way.
/// </remarks>
public static class JsonRpcStreamItem
{
    /// <summary>The method of an item notification. JSON-RPC 2.0 reserves names that start with <c>rpc.</c>.</summary>
    public const string Method = "rpc.item";

    /// <summary>
    /// Creates the notification that carries one item of the call with the given id.
    /// </summary>
    /// <param name="id">The id of the request the item answers. An id that is neither a string nor a number is written as
    /// <c>null</c>, which <see cref="ReadValue"/> refuses.</param>
    /// <param name="value">The item.</param>
    /// <returns>The notification.</returns>
    /// <exception cref="ArgumentException"><paramref name="value"/> holds no JSON value.</exception>
    public static JsonRpcRequest Create(JsonRpcId id, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined)
        {
            throw new ArgumentException("The item holds no JSON value.", nameof(value));
        }
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("id");
            JsonRpcSerializer.WriteId(writer, id);
            writer.WritePropertyName("value");
            value.WriteTo(writer);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return new JsonRpcRequest(Method, document.RootElement.Clone());
    }

    /// <summary>
    /// Reads the item that a notification carries for the call with the given id.
    /// </summary>
    /// <param name="notification">A notification whose method is <see cref="Method"/>.</param>
    /// <param name="id">The id of the call the item must belong to.</param>
    /// <returns>The item.</returns>
    /// <exception cref="JsonException">
    /// The notification is not an item notification, or its <c>params</c> name another call or hold no <c>value</c>.
    /// </exception>
    /// <remarks>
    /// A stream may carry other notifications too. Compare the method with <see cref="Method"/> first and skip the
    /// notifications of other methods: this method takes any other method for an item the server sent wrong.
    /// </remarks>
    public static JsonElement ReadValue(JsonRpcRequest notification, JsonRpcId id)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!string.Equals(notification.Method, Method, StringComparison.Ordinal)
            || notification.Params is not { ValueKind: JsonValueKind.Object } itemParams
            || !itemParams.TryGetProperty("id", out var itemId)
            || !IsId(itemId, id)
            || !itemParams.TryGetProperty("value", out var value))
        {
            throw new JsonException("The server sent an item that does not belong to this call.");
        }
        return value;
    }

    private static bool IsId(JsonElement element, JsonRpcId id) => element.ValueKind switch
    {
        JsonValueKind.String => id.Kind == JsonRpcIdKind.String && element.ValueEquals(id.StringValue),
        JsonValueKind.Number => id.Kind == JsonRpcIdKind.Number && element.TryGetInt64(out var number) && number == id.NumberValue,
        _ => false,
    };
}
