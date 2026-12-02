using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Polhem.JsonRpc.Client;
using Polhem.JsonRpc.Payload;
using Polhem.JsonRpc.Payload.Client;
using Polhem.JsonRpc.Payload.Server;
using Polhem.JsonRpc.Server;

namespace Polhem.JsonRpc.UnitTests.Payload;

/// <summary>
/// Streamed calls through <see cref="PayloadFilter"/> and <see cref="PayloadConnector"/>, and what a man in the middle
/// can do to an encrypted stream (ADR-005, decision 7).
/// </summary>
public class PayloadStreamingTests
{
    private const string Count = "Stream.Count";

    private static readonly byte[] s_key = RandomNumberGenerator.GetBytes(AesCbcHmacPayloadEncryptor.KeySize);

    // Compresses every body, however short, so the decompression budget applies to each item.
    private static PayloadOptions CompressingEveryBody(PayloadOptions options)
    {
        options.Compressor = new GzipPayloadCompressor(GzipPayloadCompressor.DefaultMaxDecompressedBytes, minBytesToCompress: 0);
        return options;
    }

    private static PayloadOptions Options(long maxDecompressed = 50L * 1024 * 1024) => new()
    {
        RequireFrame = true,
        MaxDecompressedBytesPerMessage = maxDecompressed,
        TypeResolver = new PayloadTypeRegistry()
            .Register<CountRequest>().Register<CountItem>().Register<CountResponse>()
            .Register<SubtractRequest>().Register<SubtractResponse>()
            .Register<BigRequest>().Register<BigItem>().Register<BigResponse>()
            .Register<NullsRequest>().Register<NullsItem>().Register<NullsResponse>()
            .Register<EmptyRequest>().Register<EmptyItem>().Register<EmptyResponse>(),
    };

    // Reads and writes JSON backwards, so that a body read with another codec fails.
    private sealed class ReversingCodec : IPayloadCodec
    {
        public const string CodecName = "reversed-json";

        private static readonly JsonPayloadCodec s_json = new();

        public string Name => CodecName;

        public byte[] Serialize(object value, Type type) => [.. s_json.Serialize(value, type).Reverse()];

        public object? Deserialize(byte[] bytes, Type type) => s_json.Deserialize([.. bytes.Reverse()], type);
    }

    private sealed class Policy : IPayloadServerPolicy
    {
        public string? ReplayScope { get; init; }

        public ValueTask<byte[]?> GetKeyAsync(JsonRpcRequestContext context) => ValueTask.FromResult<byte[]?>(s_key);

        public string? GetReplayScope(JsonRpcRequestContext context) => ReplayScope;

        public bool RequiresUniqueSequence(JsonRpcRequestContext context) => ReplayScope is not null;
    }

    private const int ReplayRejected = -32010;

    private static JsonRpcDispatcher Dispatcher(PayloadOptions options, Policy? policy = null) =>
        DispatcherFixture.Create(server =>
        {
            server.UsePayload(options, policy ?? new Policy());
            server.ExceptionMapper = (exception, _) => exception is ReplayRejectedException
                ? new JsonRpcError(ReplayRejected, "Replay rejected")
                : null;
        });

    private static PayloadConnector Connector(IJsonRpcTransport transport, PayloadFormat format, PayloadOptions options) =>
        new(new JsonRpcConnector(transport), new PayloadProcessor(options), new PayloadConnectorOptions { Format = format, KeyProvider = () => s_key });

    private static PayloadConnector Connector(PayloadFormat format = PayloadFormat.Encrypted, Func<Captured, Captured>? tamper = null)
    {
        var options = Options();
        var inner = new InProcessTransport(Dispatcher(options));
        return Connector(tamper is null ? inner : new TamperingTransport(inner, tamper), format, options);
    }

    private static async Task<(List<int> Items, CountResponse? Result)> CountAsync(PayloadConnector connector, int count, string tag)
    {
        var items = new List<int>();
        var result = await connector.InvokeStreamingAsync<CountItem, CountResponse>(Count, new CountRequest(count, tag),
            (item, _) => { items.Add(item.Index); return ValueTask.CompletedTask; });
        return (items, result);
    }

    [Theory(DisplayName = "Payload stream: each format returns the items in order and the result, with frames required")]
    [InlineData(PayloadFormat.Plain)]
    [InlineData(PayloadFormat.Encoded)]
    [InlineData(PayloadFormat.Encrypted)]
    public async Task InvokeStreamingAsync_EachFormat_ReturnsItemsAndResult(PayloadFormat format)
    {
        var (items, result) = await CountAsync(Connector(format), 4, $"payload-{format}");

        Assert.Equal([0, 1, 2, 3], items);
        Assert.Equal(4, result!.Written);
    }

    [Theory(DisplayName = "Payload stream: every item travels as an envelope in the format of the request, and an encrypted one hides the item")]
    [InlineData(PayloadFormat.Plain)]
    [InlineData(PayloadFormat.Encoded)]
    [InlineData(PayloadFormat.Encrypted)]
    public async Task InvokeStreamingAsync_Items_AreEnvelopesInRequestFormat(PayloadFormat format)
    {
        var seen = new List<Captured>();
        await CountAsync(Connector(format, captured => { seen.Add(captured); return captured; }), 2, $"payload-wire-{format}");

        var captured = Assert.Single(seen);
        Assert.Equal(2, captured.Items.Count);
        foreach (var item in captured.Items)
        {
            var value = item.Params!.Value.GetProperty("value");
            Assert.Equal(format, PayloadEnvelope.ReadFormat(value));
            if (format == PayloadFormat.Encrypted)
            {
                Assert.DoesNotContain("index", value.GetRawText(), StringComparison.Ordinal);
            }
        }
        Assert.Equal(format, PayloadEnvelope.ReadFormat(captured.Final.Result));
    }

    [Theory(DisplayName = "Payload stream: the items and the result are sealed with the codec of the request, not the server's default")]
    [InlineData(PayloadFormat.Encoded)]
    [InlineData(PayloadFormat.Encrypted)]
    public async Task InvokeStreamingAsync_RequestCodec_SealsItemsAndResult(PayloadFormat format)
    {
        var options = Options();
        options.RegisterCodec(new ReversingCodec());
        var seen = new List<Captured>();
        var transport = new TamperingTransport(new InProcessTransport(Dispatcher(options)), captured => { seen.Add(captured); return captured; });
        var connector = new PayloadConnector(new JsonRpcConnector(transport), new PayloadProcessor(options),
            new PayloadConnectorOptions { Format = format, KeyProvider = () => s_key, Codec = ReversingCodec.CodecName });

        var (items, result) = await CountAsync(connector, 2, $"payload-codec-{format}");

        Assert.Equal([0, 1], items);
        Assert.Equal(2, result!.Written);
        var captured = Assert.Single(seen);
        Assert.All(captured.Items, item => Assert.Equal(ReversingCodec.CodecName, PayloadEnvelope.Read(item.Params!.Value.GetProperty("value")).Codec));
        Assert.Equal(ReversingCodec.CodecName, PayloadEnvelope.Read(captured.Final.Result).Codec);
    }

    [Fact(DisplayName = "Payload stream: a null result of an encrypted stream is sealed encrypted too, and opens to null")]
    public async Task InvokeStreamingAsync_EncryptedNullResult_IsSealedEncrypted()
    {
        var seen = new List<Captured>();
        var items = new List<int>();

        var result = await Connector(tamper: captured => { seen.Add(captured); return captured; })
            .InvokeStreamingAsync<EmptyItem, EmptyResponse>("Stream.Empty", new EmptyRequest($"payload-null-{Guid.NewGuid():N}"),
                (item, _) => { items.Add(item.Index); return ValueTask.CompletedTask; });

        Assert.Null(result);
        Assert.Equal([0], items);
        Assert.Equal(PayloadFormat.Encrypted, PayloadEnvelope.ReadFormat(Assert.Single(seen).Final.Result));
    }

    [Fact(DisplayName = "Payload stream: an item that fails to seal is not counted, so the next item still opens at its place")]
    public void SealItem_FailedItem_IsNotCounted()
    {
        var processor = new PayloadProcessor(Options());
        var request = PayloadEnvelope.Read(processor.WrapRequest(Count, new CountRequest(1, "count-failed"), PayloadFormat.Encrypted, key: s_key, sequence: 1));
        var sealer = processor.CreateStreamSealer(Count, request, s_key);

        Assert.Throws<InvalidOperationException>(() => sealer.SealItem(null));
        var item = sealer.SealItem(new CountItem(7));

        Assert.Equal(1, sealer.Count);
        Assert.Equal(7, processor.CreateStreamOpener(Count, request, s_key).OpenItem<CountItem>(item)!.Index);
    }

    private static PayloadConnector ConnectorWithFilters(IJsonRpcFilter? before, IJsonRpcFilter? after, PayloadFormat format = PayloadFormat.Encrypted)
    {
        var options = Options();
        var dispatcher = DispatcherFixture.Create(server =>
        {
            if (before is not null) { server.Filters.Add(before); }
            server.UsePayload(options, new Policy());
            if (after is not null) { server.Filters.Add(after); }
        });
        return Connector(new InProcessTransport(dispatcher), format, options);
    }

    [Theory(DisplayName = "Payload stream: a streaming call that a filter before the payload filter has given an item serializer is refused with -32603 before the method runs, in every format")]
    [InlineData(PayloadFormat.Plain)]
    [InlineData(PayloadFormat.Encoded)]
    [InlineData(PayloadFormat.Encrypted)]
    public async Task InvokeStreamingAsync_ItemSerializerSetBeforePayloadFilter_IsRefused(PayloadFormat format)
    {
        var tag = $"payload-before-{format}-{Guid.NewGuid():N}";
        var connector = ConnectorWithFilters(new SettingItemSerializerFilter(), after: null, format);

        var error = await Assert.ThrowsAsync<JsonRpcErrorException>(() => CountAsync(connector, 2, tag));

        Assert.Equal(JsonRpcErrorCodes.InternalError, error.Code);
        Assert.DoesNotContain(tag, StreamTarget.Ran);
    }

    [Fact(DisplayName = "Payload stream: a method that does not stream, called through the streaming API, is not refused when a filter before the payload filter set an item serializer")]
    public async Task InvokeStreamingAsync_OrdinaryMethodWithItemSerializerSetBefore_ReturnsResult()
    {
        var connector = ConnectorWithFilters(new SettingItemSerializerFilter(), after: null);

        var result = await connector.InvokeStreamingAsync<CountItem, SubtractResponse>("Stream.Subtract", new SubtractRequest(8, 3),
            (_, _) => ValueTask.CompletedTask);

        Assert.Equal(5, result!.Difference);
    }

    [Fact(DisplayName = "Payload stream: a filter after the payload filter that wraps the item serializer sees every item, and the items still open")]
    public async Task InvokeStreamingAsync_ItemSerializerWrappedAfterPayloadFilter_ItemsOpen()
    {
        var wrapping = new WrappingItemSerializerFilter();

        var (items, result) = await CountAsync(ConnectorWithFilters(before: null, wrapping), 3, $"payload-after-{Guid.NewGuid():N}");

        Assert.Equal([0, 1, 2], items);
        Assert.Equal(3, result!.Written);
        Assert.Equal(3, wrapping.Seen);
    }

    // Gives the items a serializer of its own, as a filter that redacts them would.
    private sealed class SettingItemSerializerFilter : IJsonRpcFilter
    {
        public ValueTask InvokeAsync(JsonRpcRequestContext context, JsonRpcFilterDelegate next)
        {
            context.StreamItemSerializer = item => JsonSerializer.SerializeToElement(item, context.SerializerOptions!.GetTypeInfo(item!.GetType()));
            return next(context);
        }
    }

    // Wraps the function it finds, counting the items that pass through it.
    private sealed class WrappingItemSerializerFilter : IJsonRpcFilter
    {
        public int Seen { get; private set; }

        public ValueTask InvokeAsync(JsonRpcRequestContext context, JsonRpcFilterDelegate next)
        {
            if (context.StreamItemSerializer is { } inner)
            {
                context.StreamItemSerializer = item =>
                {
                    Seen++;
                    return inner(item);
                };
            }
            return next(context);
        }
    }

    [Fact(DisplayName = "Payload stream: an encrypted method that does not stream is answered through the streaming API as a stream of no items")]
    public async Task InvokeStreamingAsync_OrdinaryMethodEncrypted_ReturnsResult()
    {
        var called = false;

        var result = await Connector().InvokeStreamingAsync<CountItem, SubtractResponse>("Stream.Subtract", new SubtractRequest(8, 3),
            (_, _) => { called = true; return ValueTask.CompletedTask; });

        Assert.Equal(5, result!.Difference);
        Assert.False(called);
    }

    [Fact(DisplayName = "Payload stream: the same method called without the streaming API is answered with an ordinary result")]
    public async Task InvokeAsync_OrdinaryMethodEncrypted_StillReturnsResult()
    {
        var result = await Connector().InvokeAsync<SubtractResponse>("Stream.Subtract", new SubtractRequest(8, 3));

        Assert.Equal(5, result!.Difference);
    }

    [Fact(DisplayName = "Payload stream: a result typed as object is opened into the type its envelope names")]
    public async Task InvokeStreamingAsync_ObjectResult_OpensRegisteredType()
    {
        var result = await Connector().InvokeStreamingAsync<CountItem, object>(Count, new CountRequest(1, "payload-object"), (_, _) => ValueTask.CompletedTask);

        Assert.Equal(1, Assert.IsType<CountResponse>(result).Written);
    }

    [Fact(DisplayName = "Payload stream: a null item cannot be sealed in an encrypted stream, so the method fails and nothing is sent")]
    public async Task InvokeStreamingAsync_NullItemEncrypted_FailsWithoutItems()
    {
        var called = false;

        await Assert.ThrowsAsync<JsonRpcErrorException>(() => Connector().InvokeStreamingAsync<NullsItem, NullsResponse>(
            "Stream.Nulls", new NullsRequest("payload-null"), (_, _) => { called = true; return ValueTask.CompletedTask; }));

        Assert.False(called);
    }

    [Fact(DisplayName = "Payload stream: the items and the result share one decompression budget on the client, so many small compressed items cannot pass it")]
    public async Task InvokeStreamingAsync_CompressedItemsPassBudget_Fail()
    {
        var server = new InProcessTransport(Dispatcher(CompressingEveryBody(Options())));
        var connector = Connector(server, PayloadFormat.Encoded, Options(maxDecompressed: 3000));
        var items = 0;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => connector.InvokeStreamingAsync<CountItem, CountResponse>(
            Count, new CountRequest(400, "payload-budget"), (_, _) => { items++; return ValueTask.CompletedTask; }));

        Assert.Contains("decoding", error.Message, StringComparison.Ordinal);
        Assert.InRange(items, 1, 399);
    }

    // A body sent uncompressed decompresses nothing, so it only draws on the budget and is never refused by it. The
    // transport's own limits (HttpTransport.MaxStreamSize) bound how much such a stream can send.
    [Fact(DisplayName = "Payload stream: items shorter than the threshold are sent uncompressed, so they draw on the client's budget without being refused by it")]
    public async Task InvokeStreamingAsync_UncompressedItemsPastBudget_Open()
    {
        var server = new InProcessTransport(Dispatcher(Options()));
        var connector = Connector(server, PayloadFormat.Encoded, Options(maxDecompressed: 3000));

        var (items, result) = await CountAsync(connector, 400, "payload-uncompressed");

        Assert.Equal(400, items.Count);
        Assert.Equal(400, result!.Written);
    }

    [Fact(DisplayName = "Payload stream: a stream of compressed items within the budget opens, though it would not fit twice")]
    public async Task InvokeStreamingAsync_ItemsWithinBudget_Open()
    {
        var server = new InProcessTransport(Dispatcher(CompressingEveryBody(Options())));
        var connector = Connector(server, PayloadFormat.Encoded, Options(maxDecompressed: 3000));

        var first = await CountAsync(connector, 50, "payload-budget-a");
        var second = await CountAsync(connector, 50, "payload-budget-b");

        Assert.Equal(50, first.Items.Count);
        Assert.Equal(50, second.Items.Count);
    }

    [Fact(DisplayName = "Payload stream over HTTP: an encrypted stream reaches the client item by item and authenticates")]
    public async Task InvokeStreamingAsync_EncryptedOverHttp_ReturnsItemsAndResult()
    {
        var options = Options();
        await using var host = await StreamingHost.StartAsync(server: server => server.UsePayload(options, new Policy()));
        var connector = Connector(new HttpTransport(host.Client, new Uri("/api", UriKind.Relative)), PayloadFormat.Encrypted, options);

        var (items, result) = await CountAsync(connector, 3, "payload-http");

        Assert.Equal([0, 1, 2], items);
        Assert.Equal(3, result!.Written);
    }

    [Fact(DisplayName = "Payload stream over HTTP: an ordinary encrypted call succeeds when the HttpClient asks for text/event-stream by default")]
    public async Task InvokeAsync_DefaultAcceptsEventStream_StillReadsOrdinaryResult()
    {
        var options = Options();
        await using var host = await StreamingHost.StartAsync(server: server => server.UsePayload(options, new Policy()));
        host.Client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        var connector = Connector(new HttpTransport(host.Client, new Uri("/api", UriKind.Relative)), PayloadFormat.Encrypted, options);

        var result = await connector.InvokeAsync<SubtractResponse>("Stream.Subtract", new SubtractRequest(8, 3));

        Assert.Equal(5, result!.Difference);
    }

    // ---- What a man in the middle can do to an encrypted stream ----

    [Fact(DisplayName = "Payload attack: with replay protection on, the same streaming request sent again is refused as a replay before it runs")]
    public async Task Attack_ReplayStreamingRequest_IsRefusedWithReplayProtection()
    {
        var options = Options();
        var transport = new InProcessTransport(Dispatcher(options, new Policy { ReplayScope = "session-1" }));
        var sealedParameters = new PayloadProcessor(options).WrapRequest(Count, new CountRequest(2, "attack-replay"), PayloadFormat.Encrypted, key: s_key, sequence: 1);
        var request = new JsonRpcRequest(Count, sealedParameters, JsonRpcId.FromNumber(1));
        var items = 0;

        var first = await transport.SendStreamingAsync(request, (_, _) => { items++; return ValueTask.CompletedTask; });
        var second = await transport.SendStreamingAsync(request, (_, _) => { items++; return ValueTask.CompletedTask; });

        Assert.True(first.IsSuccess);
        Assert.Equal(ReplayRejected, second.Error!.Code);
        Assert.Equal(2, items);
    }

    [Fact(DisplayName = "Payload attack: dropping an item makes the next one fail authentication")]
    public async Task Attack_DropItem_IsRefused()
    {
        var connector = Connector(tamper: c => c with { Items = [c.Items[0], c.Items[2]] });

        await Assert.ThrowsAnyAsync<CryptographicException>(() => CountAsync(connector, 3, "attack-drop"));
    }

    [Fact(DisplayName = "Payload attack: swapping two items is refused")]
    public async Task Attack_ReorderItems_IsRefused()
    {
        var connector = Connector(tamper: c => c with { Items = [c.Items[1], c.Items[0], c.Items[2]] });

        await Assert.ThrowsAnyAsync<CryptographicException>(() => CountAsync(connector, 3, "attack-reorder"));
    }

    [Fact(DisplayName = "Payload attack: repeating an item is refused")]
    public async Task Attack_RepeatItem_IsRefused()
    {
        var connector = Connector(tamper: c => c with { Items = [c.Items[0], c.Items[0], c.Items[1]] });

        await Assert.ThrowsAnyAsync<CryptographicException>(() => CountAsync(connector, 2, "attack-repeat"));
    }

    [Theory(DisplayName = "Payload attack: cutting the stream short and keeping its result is refused, because the result counts the items")]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Attack_TruncateBeforeResult_IsRefused(int keep)
    {
        var connector = Connector(tamper: c => c with { Items = [.. c.Items.Take(keep)] });
        var items = new List<int>();

        await Assert.ThrowsAnyAsync<CryptographicException>(() => connector.InvokeStreamingAsync<CountItem, CountResponse>(
            Count, new CountRequest(3, $"attack-truncate-{keep}"), (item, _) => { items.Add(item.Index); return ValueTask.CompletedTask; }));
        Assert.Equal(keep, items.Count);
    }

    [Fact(DisplayName = "Payload attack: an item moved in from another stream of the same method is refused")]
    public async Task Attack_ItemFromOtherStream_IsRefused()
    {
        Captured? first = null;
        var connector = Connector(tamper: c =>
        {
            if (first is null) { first = c; return c; }
            return c with { Items = [Retarget(first.Items[0], c.Final.Id), c.Items[1]] };
        });
        await CountAsync(connector, 2, "attack-transplant-a");

        await Assert.ThrowsAnyAsync<CryptographicException>(() => CountAsync(connector, 2, "attack-transplant-b"));
    }

    [Fact(DisplayName = "Payload attack: the result of another stream of the same method and length is refused")]
    public async Task Attack_ResultFromOtherStream_IsRefused()
    {
        Captured? first = null;
        var connector = Connector(tamper: c =>
        {
            if (first is null) { first = c; return c; }
            return c with { Final = JsonRpcResponse.Success(c.Final.Id, first.Final.Result) };
        });
        await CountAsync(connector, 2, "attack-result-a");

        await Assert.ThrowsAnyAsync<CryptographicException>(() => CountAsync(connector, 2, "attack-result-b"));
    }

    [Fact(DisplayName = "Payload attack: an ordinary result of the same method cannot end a stream")]
    public async Task Attack_OrdinaryResultEndsStream_IsRefused()
    {
        var options = Options();
        var connector = Connector(tamper: c =>
        {
            var ordinary = new PayloadProcessor(options).SealResponse(Count, new CountResponse(0), PayloadFormat.Encrypted, codec: null, key: s_key);
            return c with { Items = [], Final = JsonRpcResponse.Success(c.Final.Id, ordinary.ToElement()) };
        });

        await Assert.ThrowsAnyAsync<CryptographicException>(() => CountAsync(connector, 2, "attack-ordinary-result"));
    }

    [Fact(DisplayName = "Payload attack: a plain result in place of an encrypted stream's result is refused")]
    public async Task Attack_PlainResult_IsRefused()
    {
        var plain = JsonDocument.Parse("""{"value":{"written":0}}""").RootElement.Clone();
        var connector = Connector(tamper: c => c with { Items = [], Final = JsonRpcResponse.Success(c.Final.Id, plain) });

        await Assert.ThrowsAsync<InvalidPayloadException>(() => CountAsync(connector, 2, "attack-plain-result"));
    }

    [Fact(DisplayName = "Payload attack: a plain item inside an encrypted stream is refused")]
    public async Task Attack_PlainItem_IsRefused()
    {
        var connector = Connector(tamper: c =>
        {
            var plain = new JsonRpcRequest("rpc.item", JsonDocument.Parse("{\"id\":" + c.Final.Id + ""","value":{"value":{"index":9}}}""").RootElement.Clone());
            return c with { Items = [plain, .. c.Items] };
        });

        await Assert.ThrowsAsync<InvalidPayloadException>(() => CountAsync(connector, 1, "attack-plain-item"));
    }

    // Gives a captured item the id of another call, as an attacker would, so that the connector's id check passes and
    // only the payload binding is left to catch it.
    private static JsonRpcRequest Retarget(JsonRpcRequest item, JsonRpcId id)
    {
        var value = item.Params!.Value.GetProperty("value").GetRawText();
        return new JsonRpcRequest(item.Method, JsonDocument.Parse($$"""{"id":{{id}},"value":{{value}}}""").RootElement.Clone());
    }

    internal sealed record Captured(List<JsonRpcRequest> Items, JsonRpcResponse Final);

    // Stands where a man in the middle stands: it receives the whole answer from the server, changes it, and only then
    // hands it to the client.
    private sealed class TamperingTransport(IJsonRpcStreamingTransport inner, Func<Captured, Captured> tamper) : IJsonRpcStreamingTransport
    {
        public Task<JsonRpcResponse?> SendAsync(JsonRpcRequest request, CancellationToken cancellationToken = default) => inner.SendAsync(request, cancellationToken);

        public Task<IReadOnlyList<JsonRpcResponse>> SendBatchAsync(IReadOnlyList<JsonRpcRequest> requests, CancellationToken cancellationToken = default) =>
            inner.SendBatchAsync(requests, cancellationToken);

        public async Task<JsonRpcResponse> SendStreamingAsync(JsonRpcRequest request, Func<JsonRpcRequest, CancellationToken, ValueTask> onNotification, CancellationToken cancellationToken = default)
        {
            var items = new List<JsonRpcRequest>();
            var final = await inner.SendStreamingAsync(request, (item, _) => { items.Add(item); return ValueTask.CompletedTask; }, cancellationToken);
            var changed = tamper(new Captured(items, final));
            foreach (var item in changed.Items)
            {
                await onNotification(item, cancellationToken);
            }
            return changed.Final;
        }
    }

    [Fact(DisplayName = "Payload stream: the request digest is SHA-256 of the bytes of the request's value")]
    public void CreateStreamSealer_Digest_IsSha256OfRequestBody()
    {
        var processor = new PayloadProcessor(Options());
        var request = PayloadEnvelope.Read(processor.WrapRequest(Count, new CountRequest(1, "digest"), PayloadFormat.Encrypted, key: s_key, sequence: 1));
        var sealer = processor.CreateStreamSealer(Count, request, s_key);
        var item = sealer.SealItem(new CountItem(0));
        var body = PayloadEnvelope.Read(item).Body!;

        byte[] binding = [0x03, .. SHA256.HashData(request.Body!), 0, 0, 0, 0, 0, 0, 0, 0, .. Encoding.UTF8.GetBytes(Count)];
        var opened = new AesCbcHmacPayloadEncryptor().Decrypt(body, s_key, binding);

        Assert.NotEmpty(opened);
        Assert.Equal(1, sealer.Count);
    }
}
