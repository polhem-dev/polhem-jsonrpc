using Polhem.JsonRpc.Server;
using QuickStart.Contracts;

namespace PayloadQuickStart.Server;

/// <summary>
/// The methods behind <c>Calculator.Add</c> and <c>Calculator.Countdown</c>. They know nothing about the envelope: the
/// payload filter opens the request before the call, seals each item of a stream as it is written, and seals the
/// result after it.
/// </summary>
public sealed class Calculator
{
    public AddResponse Add(AddRequest request) => new() { Sum = request.A + request.B };

    public async Task<CountdownResponse> Countdown(CountdownRequest request, IJsonRpcStream<CountdownItem> stream)
    {
        for (var value = request.From; value > 0; value--)
        {
            await stream.WriteAsync(new CountdownItem { Value = value });
        }
        return new CountdownResponse { Count = request.From };
    }
}
