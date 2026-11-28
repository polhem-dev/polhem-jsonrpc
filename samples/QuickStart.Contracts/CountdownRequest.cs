namespace QuickStart.Contracts;

/// <summary>
/// Request of <c>Calculator.Countdown</c>, a streaming method.
/// </summary>
public sealed class CountdownRequest
{
    /// <summary>
    /// Gets or sets the number to count down from.
    /// </summary>
    public int From { get; set; }
}
