using Polhem.JsonRpc;
using Polhem.JsonRpc.Server;
using QuickStart.Contracts;

namespace QuickStart.Server;

/// <summary>
/// The methods behind <c>Calculator.Add</c>, <c>Calculator.Divide</c>, <c>Calculator.Log</c> and
/// <c>Calculator.Countdown</c>. A method is callable because its parameter is named <c>{Action}Request</c> and its
/// result <c>{Action}Response</c>; a streaming method also takes an <c>IJsonRpcStream</c> of <c>{Action}Item</c>.
/// </summary>
public sealed class Calculator
{
    public AddResponse Add(AddRequest request) => new() { Sum = request.A + request.B };

    public DivideResponse Divide(DivideRequest request) => request.Divisor == 0
        ? throw new JsonRpcErrorException(-32001, "Division by zero")
        : new DivideResponse { Quotient = request.Dividend / request.Divisor };

    public LogResponse Log(LogRequest request)
    {
        Console.WriteLine($"Client says: {request.Message}");
        return new LogResponse { LoggedAt = DateTime.UtcNow };
    }

    // A streaming method: each item reaches the client as it is written, then the response.
    public async Task<CountdownResponse> Countdown(CountdownRequest request, IJsonRpcStream<CountdownItem> stream)
    {
        for (var value = request.From; value > 0; value--)
        {
            await stream.WriteAsync(new CountdownItem { Value = value });
            await Task.Delay(200, stream.CancellationToken);
        }
        return new CountdownResponse { Count = request.From };
    }
}
