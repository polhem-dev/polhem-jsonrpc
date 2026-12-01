using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Polhem.JsonRpc.Payload;

namespace Polhem.JsonRpc.AotSmoke;

/// <summary>
/// Answers streamed calls with server-sent events, as a server does: <c>stream.run</c> with three items, written with
/// the line endings, comments and multi-line data the SSE specification allows; <c>stream.fail</c> with one item and an
/// error; <c>stream.big</c> with an item larger than a small limit; <c>stream.plain</c> with JSON, as a method that does
/// not stream; and the <c>sealed.*</c> methods through the payload envelope.
/// </summary>
internal sealed class FakeStreamingServerHandler(PayloadProcessor processor, byte[] key) : HttpMessageHandler
{
    /// <summary>A name that makes an item longer than the size from which a body is compressed.</summary>
    public static readonly string LongName = new('z', 400);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
        var call = JsonRpcSerializer.ReadRequests(body).Entries[0].Request!;
        var events = new StringBuilder();

        switch (call.Method)
        {
            case "stream.plain":
                return Json(JsonRpcResponse.Success(call.Id, Element(new StreamResult(42))));
            case "sealed.ordinary":
            {
                var (envelope, callKey) = Open(call);
                return Json(JsonRpcResponse.Success(call.Id,
                    processor.SealResponse(call.Method, new StreamResult(7), envelope.Format, envelope.Codec, callKey).ToElement()));
            }
            case "stream.run":
                events.Append(": ping\n\n");
                for (var i = 0; i < 3; i++) { Item(events, call.Id, Element(new StreamItem("run", i)), "\r\n"); }
                // Two data lines of one event, ended with CRLF, which the reader joins with a line feed.
                events.Append("data: {\"jsonrpc\":\"2.0\",\r\n")
                    .Append("data: \"id\":").Append(call.Id.NumberValue).Append(",\"result\":{\"total\":3}}\r\n\r\n");
                break;
            case "stream.fail":
                Item(events, call.Id, Element(new StreamItem("fail", 0)), "\n");
                Final(events, JsonRpcResponse.Failure(call.Id, new JsonRpcError(-32001, "Failed on purpose")));
                break;
            case "stream.big":
                Item(events, call.Id, Element(new StreamItem(new string('x', 200), 0)), "\n");
                Final(events, JsonRpcResponse.Success(call.Id, Element(new StreamResult(1))));
                break;
            case "sealed.stream":
            case "sealed.swapped":
            {
                var (envelope, callKey) = Open(call);
                var sealer = processor.CreateStreamSealer(call.Method, envelope, callKey);
                // The last item is long enough to be compressed, so gzip runs on both sides.
                var items = Enumerable.Range(0, 3).Select(i => sealer.SealItem(new StreamItem(i == 2 ? LongName : "sealed", i))).ToList();
                if (call.Method == "sealed.swapped") { (items[0], items[1]) = (items[1], items[0]); }
                foreach (var item in items) { Item(events, call.Id, item, "\n"); }
                Final(events, JsonRpcResponse.Success(call.Id, sealer.SealResult(new StreamResult(3)).ToElement()));
                break;
            }
            default:
                return Json(JsonRpcResponse.Failure(call.Id, new JsonRpcError(-32601, "Method not found")));
        }

        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(events.ToString()));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    // Opens the parameters as the server does, so a long one is decompressed here.
    private (PayloadEnvelope Envelope, byte[]? Key) Open(JsonRpcRequest call)
    {
        var envelope = PayloadEnvelope.Read(call.Params);
        var callKey = envelope.Format == PayloadFormat.Encrypted ? key : null;
        if (processor.OpenRequest(envelope, typeof(StreamItem), callKey, call.Method, out _) is not StreamItem)
        {
            throw new InvalidOperationException("The parameters did not open.");
        }
        return (envelope, callKey);
    }

    private static JsonElement Element(StreamItem item) => JsonSerializer.SerializeToElement(item, SmokeJsonContext.Default.StreamItem);

    private static JsonElement Element(StreamResult result) => JsonSerializer.SerializeToElement(result, SmokeJsonContext.Default.StreamResult);

    private static void Item(StringBuilder events, JsonRpcId id, JsonElement value, string newline)
    {
        var parameters = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(parameters))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id.NumberValue);
            writer.WritePropertyName("value");
            value.WriteTo(writer);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(parameters.WrittenMemory);
        var notification = new JsonRpcRequest("rpc.item", document.RootElement.Clone());
        events.Append("data: ").Append(Encoding.UTF8.GetString(JsonRpcSerializer.SerializeRequest(notification)))
            .Append(newline).Append(newline);
    }

    private static void Final(StringBuilder events, JsonRpcResponse response) =>
        events.Append("data: ").Append(Encoding.UTF8.GetString(JsonRpcSerializer.SerializeResponse(response))).Append("\n\n");

    private static HttpResponseMessage Json(JsonRpcResponse response)
    {
        var content = new ByteArrayContent(JsonRpcSerializer.SerializeResponse(response));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
}
