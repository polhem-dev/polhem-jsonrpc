using System.Buffers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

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

    private static readonly JsonSerializerOptions s_options = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private static string Written(JsonRpcRequest notification) => Encoding.UTF8.GetString(JsonRpcSerializer.SerializeRequest(notification));

    [Fact(DisplayName = "Stream item: an item serialized directly is written as the same notification as one passed as JSON")]
    public void Create_ItemWithTypeInfo_WritesSameAsElement()
    {
        var item = new CountItem(3);
        var typeInfo = s_options.GetTypeInfo(typeof(CountItem));

        var direct = Written(JsonRpcStreamItem.Create(JsonRpcId.FromNumber(7), item, typeInfo));

        Assert.Equal("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":7,"value":{"index":3}}}""", direct);
        Assert.Equal(Written(JsonRpcStreamItem.Create(JsonRpcId.FromNumber(7), JsonSerializer.SerializeToElement(item, typeInfo))), direct);
    }

    [Fact(DisplayName = "Stream item: text with characters outside ASCII or with HTML meaning is written byte for byte as a fresh writer writes it")]
    public void Create_EscapedText_WritesAsFreshWriter()
    {
        var item = new Nested("héllo <&+> 中文 \u2028 \"quoted\"");
        var typeInfo = s_options.GetTypeInfo(typeof(Nested));

        var direct = Written(JsonRpcStreamItem.Create(JsonRpcId.FromString("é"), item, typeInfo));
        var fromElement = Written(JsonRpcStreamItem.Create(JsonRpcId.FromString("é"), JsonSerializer.SerializeToElement(item, typeInfo)));

        // How the params were written before the buffer was kept: a new writer with default options for every item.
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", "é");
            writer.WritePropertyName("value");
            JsonSerializer.SerializeToElement(item, typeInfo).WriteTo(writer);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var fresh = Written(new JsonRpcRequest(JsonRpcStreamItem.Method, document.RootElement.Clone()));

        Assert.Equal(fresh, direct);
        Assert.Equal(fresh, fromElement);
    }

    [Fact(DisplayName = "Stream item: a thread keeps its buffer after a small item and drops it after one larger than 64 KiB")]
    public void Create_LargeItem_DropsThreadBuffer()
    {
        var buffer = typeof(JsonRpcStreamItem).GetField("s_buffer", BindingFlags.NonPublic | BindingFlags.Static)!;
        var typeInfo = s_options.GetTypeInfo(typeof(Nested));

        JsonRpcStreamItem.Create(JsonRpcId.FromNumber(1), new Nested("small"), typeInfo);
        var kept = buffer.GetValue(null);
        JsonRpcStreamItem.Create(JsonRpcId.FromNumber(2), new Nested(new string('x', 100 * 1024)), typeInfo);
        var afterLarge = buffer.GetValue(null);

        Assert.NotNull(kept);
        Assert.Null(afterLarge);
    }

    [Fact(DisplayName = "Stream item: an item whose converter creates another item while it is written gets both right")]
    public void Create_ConverterCreatesItem_BothAreWhole()
    {
        var options = new JsonSerializerOptions(s_options) { Converters = { new NestingConverter() } };

        var outer = Written(JsonRpcStreamItem.Create(JsonRpcId.FromNumber(1), new Nested("outer"), options.GetTypeInfo(typeof(Nested))));

        Assert.Equal("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":1,"value":{"name":"outer","inner":{"id":2,"value":{"index":9}}}}}""", outer);
    }

    [Fact(DisplayName = "Stream item: an item that fails while it is written leaves the next item of the thread whole")]
    public void Create_AfterFailedItem_NextIsWhole()
    {
        var options = new JsonSerializerOptions(s_options) { Converters = { new FailingConverter() } };
        Assert.Throws<InvalidOperationException>(() =>
            JsonRpcStreamItem.Create(JsonRpcId.FromNumber(1), new Nested("fails"), options.GetTypeInfo(typeof(Nested))));

        var next = Written(JsonRpcStreamItem.Create(JsonRpcId.FromNumber(7), new CountItem(3), s_options.GetTypeInfo(typeof(CountItem))));

        Assert.Equal("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":7,"value":{"index":3}}}""", next);
    }

    [Fact(DisplayName = "Stream item: items created on many threads at once are each whole")]
    public async Task Create_ManyThreads_EachItemIsWhole()
    {
        var typeInfo = s_options.GetTypeInfo(typeof(CountItem));

        var written = await Task.WhenAll(Enumerable.Range(0, 2000).Select(i => Task.Run(() =>
            (i, Written(JsonRpcStreamItem.Create(JsonRpcId.FromNumber(i), new CountItem(i), typeInfo))))));

        Assert.All(written, entry => Assert.Equal(
            "{\"jsonrpc\":\"2.0\",\"method\":\"rpc.item\",\"params\":{\"id\":" + entry.i + ",\"value\":{\"index\":" + entry.i + "}}}",
            entry.Item2));
    }

    public sealed record Nested(string Name);

    // Writes the item, then another item of its own call in the middle of it.
    private sealed class NestingConverter : JsonConverter<Nested>
    {
        public override Nested Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Nested value, JsonSerializerOptions options)
        {
            var inner = JsonRpcStreamItem.Create(JsonRpcId.FromNumber(2), new CountItem(9), s_options.GetTypeInfo(typeof(CountItem)));
            writer.WriteStartObject();
            writer.WriteString("name", value.Name);
            writer.WritePropertyName("inner");
            inner.Params!.Value.WriteTo(writer);
            writer.WriteEndObject();
        }
    }

    // Starts the item, then fails, leaving the writer in the middle of an object.
    private sealed class FailingConverter : JsonConverter<Nested>
    {
        public override Nested Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Nested value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("name", value.Name);
            throw new InvalidOperationException("The item cannot be written.");
        }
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
