using Microsoft.AspNetCore.Mvc.Testing;
using Polhem.JsonRpc.Client;
using QuickStart.Contracts;
using QuickStart.Server;

namespace Polhem.JsonRpc.UnitTests;

/// <summary>
/// Runs the QuickStart server sample and calls it the way the QuickStart client sample does, so that the samples
/// cannot drift away from the API.
/// </summary>
public sealed class QuickStartSampleTests(WebApplicationFactory<Calculator> factory) : IClassFixture<WebApplicationFactory<Calculator>>
{
    private JsonRpcConnector Connect()
    {
        var http = factory.CreateClient();
        return new JsonRpcConnector(new HttpTransport(http, new Uri("/api", UriKind.Relative)));
    }

    [Fact(DisplayName = "QuickStart sample: Calculator.Add returns the sum")]
    public async Task CalculatorAdd_Call_ReturnsSum()
    {
        Assert.Equal(3, (await Connect().InvokeAsync<AddResponse>("Calculator.Add", new AddRequest { A = 1, B = 2 }))!.Sum);
    }

    [Fact(DisplayName = "QuickStart sample: Calculator.Divide by zero answers with error -32001")]
    public async Task Divide_ByZero_ReturnsError()
    {
        var ex = await Assert.ThrowsAsync<JsonRpcErrorException>(() => Connect().InvokeAsync<DivideResponse>("Calculator.Divide", new DivideRequest { Dividend = 1, Divisor = 0 }));

        Assert.Equal(-32001, ex.Code);
    }

    [Fact(DisplayName = "QuickStart sample: a notification and a batch work end to end")]
    public async Task Batch_WithNotification_AnswersCalls()
    {
        var rpc = Connect();
        await rpc.NotifyAsync("Calculator.Log", new LogRequest { Message = "test" });

        var batch = rpc.CreateBatch();
        var first = batch.Add<AddResponse>("Calculator.Add", new AddRequest { A = 2, B = 3 });
        var second = batch.Add<AddResponse>("Calculator.Add", new AddRequest { A = 4, B = 5 });
        await batch.SendAsync();

        Assert.Equal(5, (await first)!.Sum);
        Assert.Equal(9, (await second)!.Sum);
    }

    [Fact(DisplayName = "QuickStart sample: Calculator.Countdown streams its items over HTTP, then answers with their count")]
    public async Task CalculatorCountdown_StreamedCall_ReturnsItemsThenCount()
    {
        var values = new List<int>();

        var result = await Connect().InvokeStreamingAsync<CountdownItem, CountdownResponse>(
            "Calculator.Countdown", new CountdownRequest { From = 3 },
            (item, _) => { values.Add(item.Value); return ValueTask.CompletedTask; });

        Assert.Equal([3, 2, 1], values);
        Assert.Equal(3, result!.Count);
    }
}
