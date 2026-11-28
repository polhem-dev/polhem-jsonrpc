using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Polhem.JsonRpc.Client;
using Polhem.JsonRpc.Payload;
using Polhem.JsonRpc.Payload.Client;
using QuickStart.Contracts;

namespace Polhem.JsonRpc.UnitTests;

/// <summary>
/// Runs the PayloadQuickStart server sample and calls it the way the PayloadQuickStart client sample does, and with
/// parameters sealed by hand, so that the samples cannot drift away from the API.
/// </summary>
public sealed class PayloadQuickStartSampleTests : IDisposable
{
    private readonly byte[] _demoKey = RandomNumberGenerator.GetBytes(AesCbcHmacPayloadEncryptor.KeySize);
    private readonly WebApplicationFactory<PayloadQuickStart.Server.Calculator> _factory;

    public PayloadQuickStartSampleTests()
    {
        var key = Convert.ToBase64String(_demoKey);
        _factory = new WebApplicationFactory<PayloadQuickStart.Server.Calculator>()
            .WithWebHostBuilder(builder => builder.UseSetting("PayloadDemoKey", key));
    }

    public void Dispose() => _factory.Dispose();

    // Derives the key as PayloadQuickStart.Client does.
    private (JsonRpcConnector Rpc, byte[] Key) Connect(string? clientId = null)
    {
        clientId ??= Guid.NewGuid().ToString("N");
        var http = _factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", clientId);
        var key = HMACSHA512.HashData(_demoKey, Encoding.UTF8.GetBytes(clientId));
        return (new JsonRpcConnector(new HttpTransport(http, new Uri("/api", UriKind.Relative))), key);
    }

    private static PayloadProcessor CreateProcessor() => new(new PayloadOptions { RequireFrame = true });

    [Fact(DisplayName = "PayloadQuickStart sample: encrypted Calculator.Add calls through PayloadConnector return the sums")]
    public async Task CalculatorAdd_PayloadConnector_ReturnsSums()
    {
        var (connector, key) = Connect();
        var rpc = new PayloadConnector(connector, CreateProcessor(), new PayloadConnectorOptions { KeyProvider = () => key });

        var added = await rpc.InvokeAsync<AddResponse>("Calculator.Add", new AddRequest { A = 1, B = 2 });
        var sum = await rpc.InvokeAsync<AddResponse>("Calculator.Add", new AddRequest { A = 2, B = 3 });

        Assert.Equal(3, added!.Sum);
        Assert.Equal(5, sum!.Sum);
    }

    [Fact(DisplayName = "PayloadQuickStart sample: an encrypted Calculator.Countdown streams its items through PayloadConnector, then answers with their count")]
    public async Task CalculatorCountdown_PayloadConnector_ReturnsItemsThenCount()
    {
        var (connector, key) = Connect();
        var rpc = new PayloadConnector(connector, CreateProcessor(), new PayloadConnectorOptions { KeyProvider = () => key });
        var values = new List<int>();

        var result = await rpc.InvokeStreamingAsync<CountdownItem, CountdownResponse>(
            "Calculator.Countdown", new CountdownRequest { From = 3 },
            (item, _) => { values.Add(item.Value); return ValueTask.CompletedTask; });

        Assert.Equal([3, 2, 1], values);
        Assert.Equal(3, result!.Count);
    }

    [Fact(DisplayName = "PayloadQuickStart sample: a connector that numbers from 1 again under the same client id is refused with -32005")]
    public async Task CalculatorAdd_RestartedConnector_IsRefused()
    {
        var (connector, key) = Connect();
        var options = new PayloadConnectorOptions { KeyProvider = () => key };
        await new PayloadConnector(connector, CreateProcessor(), options).InvokeAsync<AddResponse>("Calculator.Add", new AddRequest { A = 1, B = 2 });
        var restarted = new PayloadConnector(connector, CreateProcessor(), options);

        var ex = await Assert.ThrowsAsync<JsonRpcErrorException>(() => restarted.InvokeAsync<AddResponse>("Calculator.Add", new AddRequest { A = 1, B = 2 }));

        Assert.Equal(-32005, ex.Code);
    }

    [Fact(DisplayName = "PayloadQuickStart sample: sending the same parameters twice is refused with -32005")]
    public async Task CalculatorAdd_Replayed_IsRefused()
    {
        var (rpc, key) = Connect();
        var parameters = CreateProcessor().WrapRequest("Calculator.Add", new AddRequest { A = 1, B = 2 }, PayloadFormat.Encrypted, key: key, sequence: 1);
        var result = await rpc.InvokeAsync<JsonElement>("Calculator.Add", parameters);
        Assert.Equal(PayloadFormat.Encrypted, PayloadEnvelope.ReadFormat(result));

        var ex = await Assert.ThrowsAsync<JsonRpcErrorException>(() => rpc.InvokeAsync<JsonElement>("Calculator.Add", parameters));

        Assert.Equal(-32005, ex.Code);
    }

    [Fact(DisplayName = "PayloadQuickStart sample: a call replayed under another client id does not decrypt, so it is refused")]
    public async Task CalculatorAdd_ReplayedUnderAnotherClientId_IsRefused()
    {
        var (rpc, key) = Connect();
        var parameters = CreateProcessor().WrapRequest("Calculator.Add", new AddRequest { A = 1, B = 2 }, PayloadFormat.Encrypted, key: key, sequence: 1);
        await rpc.InvokeAsync<JsonElement>("Calculator.Add", parameters);
        var (other, _) = Connect();

        var ex = await Assert.ThrowsAsync<JsonRpcErrorException>(() => other.InvokeAsync<JsonElement>("Calculator.Add", parameters));

        Assert.Equal(JsonRpcErrorCodes.InternalError, ex.Code);
    }

    [Theory(DisplayName = "PayloadQuickStart sample: a plain or encoded call is refused with -32602, because the sample requires encryption")]
    [InlineData(PayloadFormat.Plain)]
    [InlineData(PayloadFormat.Encoded)]
    public async Task CalculatorAdd_BelowEncrypted_IsRefused(PayloadFormat format)
    {
        var (rpc, _) = Connect();
        var parameters = CreateProcessor().WrapRequest("Calculator.Add", new AddRequest { A = 1, B = 2 }, format, sequence: 1);

        var ex = await Assert.ThrowsAsync<JsonRpcErrorException>(() => rpc.InvokeAsync<JsonElement>("Calculator.Add", parameters));

        Assert.Equal(JsonRpcErrorCodes.InvalidParams, ex.Code);
    }
}
