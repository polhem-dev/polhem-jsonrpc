namespace QuickStart.Contracts;

/// <summary>
/// An item of <c>Calculator.Countdown</c>, sent before its response.
/// </summary>
public sealed class CountdownItem
{
    /// <summary>
    /// Gets or sets the number counted.
    /// </summary>
    public int Value { get; set; }
}
