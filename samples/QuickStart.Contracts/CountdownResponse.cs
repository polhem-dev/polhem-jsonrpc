namespace QuickStart.Contracts;

/// <summary>
/// Response of <c>Calculator.Countdown</c>, after its last item.
/// </summary>
public sealed class CountdownResponse
{
    /// <summary>
    /// Gets or sets how many items were sent.
    /// </summary>
    public int Count { get; set; }
}
