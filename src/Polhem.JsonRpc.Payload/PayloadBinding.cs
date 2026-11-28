using System.Buffers.Binary;
using System.Text;

namespace Polhem.JsonRpc.Payload;

/// <summary>
/// The call an encrypted payload belongs to: the JSON-RPC method and the direction. The HMAC of an encrypted payload
/// covers them, so a captured payload cannot be sent to another method, or a response sent back as a request
/// (ADR-003). The parts of a streamed call are also bound to their request and to their place in the stream
/// (ADR-005, decision 7).
/// </summary>
internal sealed class PayloadBinding
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="direction">Which way the payload travels.</param>
    /// <param name="method">The JSON-RPC method of the call, exactly as the request names it; a response names the method
    /// of the request it answers.</param>
    /// <exception cref="ArgumentException">The direction is not defined, or the method is empty.</exception>
    public PayloadBinding(PayloadDirection direction, string method)
    {
        if (direction is not (PayloadDirection.Request or PayloadDirection.Response))
            throw new ArgumentException("The direction of a payload binding is not defined.", nameof(direction));
        ArgumentException.ThrowIfNullOrEmpty(method);
        Direction = direction;
        Method = method;
    }

    private PayloadBinding(PayloadDirection direction, string method, byte[] requestDigest, long counter)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        if (requestDigest.Length != RequestDigestSize)
            throw new ArgumentException("A request digest is 32 bytes.", nameof(requestDigest));
        ArgumentOutOfRangeException.ThrowIfNegative(counter);
        Direction = direction;
        Method = method;
        _requestDigest = requestDigest;
        _counter = counter;
    }

    /// <summary>The size of a request digest: SHA-256.</summary>
    public const int RequestDigestSize = 32;

    private readonly byte[]? _requestDigest;
    private readonly long _counter;

    /// <summary>Gets which way the payload travels.</summary>
    public PayloadDirection Direction { get; }

    /// <summary>Gets the JSON-RPC method of the call.</summary>
    public string Method { get; }

    /// <summary>Gets the binding of the parameters of a call to a method.</summary>
    /// <param name="method">The JSON-RPC method.</param>
    /// <returns>The binding.</returns>
    public static PayloadBinding Request(string method) => new(PayloadDirection.Request, method);

    /// <summary>Gets the binding of the result of a call to a method.</summary>
    /// <param name="method">The JSON-RPC method of the request the result answers.</param>
    /// <returns>The binding.</returns>
    public static PayloadBinding Response(string method) => new(PayloadDirection.Response, method);

    /// <summary>Gets the binding of an item of a streamed call.</summary>
    /// <param name="method">The JSON-RPC method of the request the stream answers.</param>
    /// <param name="requestDigest">The digest of the request's encrypted payload.</param>
    /// <param name="sequence">The item's place in the stream, counting from 0.</param>
    /// <returns>The binding.</returns>
    public static PayloadBinding StreamItem(string method, byte[] requestDigest, long sequence)
        => new(PayloadDirection.StreamItem, method, requestDigest, sequence);

    /// <summary>Gets the binding of the result that ends a streamed call.</summary>
    /// <param name="method">The JSON-RPC method of the request the stream answers.</param>
    /// <param name="requestDigest">The digest of the request's encrypted payload.</param>
    /// <param name="count">The number of items before the result.</param>
    /// <returns>The binding.</returns>
    public static PayloadBinding StreamResult(string method, byte[] requestDigest, long count)
        => new(PayloadDirection.StreamResult, method, requestDigest, count);

    /// <summary>
    /// Gets the bytes the HMAC covers after the ciphertext: the direction as one byte; for a part of a stream, the
    /// 32-byte request digest and the item's sequence number or the item count as an unsigned 64-bit big-endian integer;
    /// then the method in UTF-8.
    /// </summary>
    /// <returns>The associated data.</returns>
    public byte[] ToAssociatedData()
    {
        var streamPart = _requestDigest is null ? 0 : RequestDigestSize + sizeof(ulong);
        var data = new byte[1 + streamPart + Encoding.UTF8.GetByteCount(Method)];
        data[0] = (byte)Direction;
        if (_requestDigest is not null)
        {
            _requestDigest.CopyTo(data, 1);
            BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(1 + RequestDigestSize), (ulong)_counter);
        }
        Encoding.UTF8.GetBytes(Method, data.AsSpan(1 + streamPart));
        return data;
    }
}
