using Polhem.JsonRpc;
using Polhem.JsonRpc.Client;
using QuickStart.Contracts;

using var http = new HttpClient { BaseAddress = new Uri(args.FirstOrDefault() ?? "http://localhost:5080/api") };
var rpc = new JsonRpcConnector(new HttpTransport(http));

// A call with a result.
var added = await rpc.InvokeAsync<AddResponse>("Calculator.Add", new AddRequest { A = 1, B = 2 });
Console.WriteLine($"1 + 2 = {added!.Sum}");

// An error from the server arrives as JsonRpcErrorException.
try
{
    await rpc.InvokeAsync<DivideResponse>("Calculator.Divide", new DivideRequest { Dividend = 1, Divisor = 0 });
}
catch (JsonRpcErrorException ex)
{
    Console.WriteLine($"Error {ex.Code}: {ex.Message}");
}

// A notification: the server runs it and does not answer.
await rpc.NotifyAsync("Calculator.Log", new LogRequest { Message = "Hello from the client" });

// A batch: several calls in one message.
var batch = rpc.CreateBatch();
var first = batch.Add<AddResponse>("Calculator.Add", new AddRequest { A = 2, B = 3 });
var second = batch.Add<AddResponse>("Calculator.Add", new AddRequest { A = 4, B = 5 });
await batch.SendAsync();
Console.WriteLine($"Batch: {(await first)!.Sum}, {(await second)!.Sum}");

// A streamed call: each item reaches the callback as the server writes it, then the result is returned.
var countdown = await rpc.InvokeStreamingAsync<CountdownItem, CountdownResponse>(
    "Calculator.Countdown", new CountdownRequest { From = 3 },
    (item, _) =>
    {
        Console.WriteLine($"Countdown: {item.Value}");
        return ValueTask.CompletedTask;
    });
Console.WriteLine($"Countdown sent {countdown!.Count} items");
