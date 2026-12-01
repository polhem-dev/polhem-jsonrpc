using System.Text;
using System.Text.Json;

namespace Polhem.JsonRpc.UnitTests;

/// <summary>
/// The item notification of a streamed call, as both ends read and write it (ADR-005, decision 2).
/// </summary>
public class JsonRpcStreamItemTests
{
    private static JsonElement Value() => DispatcherFixture.Element("""{"index":3}""");

    [Theory(DisplayName = "Stream item: an item is written as an rpc.item notification whose params hold the request id, in its JSON kind, and the value")]
    [InlineData("number", """{"jsonrpc":"2.0","method":"rpc.item","params":{"id":7,"value":{"index":3}}}""")]
    [InlineData("string", """{"jsonrpc":"2.0","method":"rpc.item","params":{"id":"call-7","value":{"index":3}}}""")]
    public void Create_Item_WritesNotificationWithIdAndValue(string idKind, string expected)
    {
        var id = idKind == "number" ? JsonRpcId.FromNumber(7) : JsonRpcId.FromString("call-7");

        var written = Encoding.UTF8.GetString(JsonRpcSerializer.SerializeRequest(JsonRpcStreamItem.Create(id, Value())));

        Assert.Equal(expected, written);
    }

    [Fact(DisplayName = "Stream item: an item without a JSON value is refused when it is created")]
    public void Create_UndefinedValue_ThrowsArgumentException()
    {
        var error = Assert.Throws<ArgumentException>(() => JsonRpcStreamItem.Create(JsonRpcId.FromNumber(7), default));

        Assert.Equal("value", error.ParamName);
    }

    [Fact(DisplayName = "Stream item: the value of an item of the call is read back")]
    public void ReadValue_ItemOfCall_ReturnsValue()
    {
        var id = JsonRpcId.FromNumber(7);

        var value = JsonRpcStreamItem.ReadValue(JsonRpcStreamItem.Create(id, Value()), id);

        Assert.Equal(3, value.GetProperty("index").GetInt32());
    }

    [Theory(DisplayName = "Stream item: a notification of another method, of another call, with an id of another JSON kind, a fraction, out of range or null, or without a value is refused")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.progress","params":{"id":7,"value":{}}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":8,"value":{}}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":"7","value":{}}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":7.0,"value":{}}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":9223372036854775808,"value":{}}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":null,"value":{}}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":7}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":[7,{}]}""")]
    public void ReadValue_NotAnItemOfCall_ThrowsJsonException(string notification)
    {
        var request = JsonRpcSerializer.ReadRequests(Encoding.UTF8.GetBytes(notification)).Entries[0].Request!;

        Assert.Throws<JsonException>(() => JsonRpcStreamItem.ReadValue(request, JsonRpcId.FromNumber(7)));
    }
}
