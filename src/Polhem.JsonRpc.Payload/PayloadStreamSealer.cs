using System.Text.Json;

namespace Polhem.JsonRpc.Payload;

/// <summary>
/// Seals the answer to one streamed call: each item, then the result, in the format and codec of the request.
/// </summary>
/// <remarks>
/// An encrypted item is bound to the digest of the request, to its sequence number and to the method; the result is
/// bound to the digest, to the number of items sealed before it and to the method (ADR-005, decision 7). A reader that
/// sees an item dropped, repeated, reordered or taken from the stream of another request, or a stream cut short, cannot
/// authenticate what follows. Items carry no frame; the result carries one when <see cref="PayloadOptions.RequireFrame"/>
/// is set, as an ordinary result does.
/// <para>
/// WARNING: two runs of the same request share a digest, so their parts can be joined into a stream the server never
/// sent. The binding does not stop a request from running twice; replay protection does, as for ordinary calls:
/// <see cref="PayloadOptions.RequireFrame"/>, and a replay scope that covers every holder of the key with a policy that
/// requires unique sequence numbers. <c>PayloadStreamingTests.Attack_ReplayStreamingRequest_IsRefusedWithReplayProtection</c>
/// shows the second run refused.
/// </para>
/// <para>
/// It is not thread-safe. The dispatcher seals the items of a call one at a time, in the order they are sent.
/// </para>
/// </remarks>
public sealed class PayloadStreamSealer
{
    private readonly PayloadProcessor _processor;
    private readonly string _method;
    private readonly PayloadFormat _format;
    private readonly string _codec;
    private readonly byte[]? _key;
    private readonly byte[] _requestDigest;

    internal PayloadStreamSealer(PayloadProcessor processor, string method, PayloadFormat format, string codec, byte[]? key, byte[] requestDigest)
    {
        _processor = processor;
        _method = method;
        _format = format;
        _codec = codec;
        _key = key;
        _requestDigest = requestDigest;
    }

    /// <summary>Gets the number of items sealed so far.</summary>
    public long Count { get; private set; }

    /// <summary>Seals the next item.</summary>
    /// <param name="value">The item. It may be <see langword="null"/> only in a plain stream.</param>
    /// <returns>The envelope as the <c>value</c> of the item's notification.</returns>
    /// <exception cref="InvalidOperationException">
    /// The item is <see langword="null"/> in a stream that is not plain, an encrypted stream has no key, or the item
    /// could not be encoded.
    /// </exception>
    /// <exception cref="NotSupportedException">The codec is not registered, or the encryptor does not authenticate associated data.</exception>
    public JsonElement SealItem(object? value)
    {
        var envelope = _processor.SealStreamPart(value, _format, PayloadBinding.StreamItem(_method, _requestDigest, Count), _codec, _key);
        // Counted only once sealed: an item that failed to seal is not sent, so the reader never expects it.
        Count++;
        return envelope.ToElement();
    }

    /// <summary>Seals the result, after the last item.</summary>
    /// <param name="value">The result. It may be <see langword="null"/>: a null result is sealed in the format too.</param>
    /// <returns>The envelope.</returns>
    /// <exception cref="InvalidOperationException">An encrypted stream has no key, or the result could not be encoded.</exception>
    /// <exception cref="NotSupportedException">The codec is not registered, or the encryptor does not authenticate associated data.</exception>
    public PayloadEnvelope SealResult(object? value)
        => _processor.SealStreamPart(value, _format, PayloadBinding.StreamResult(_method, _requestDigest, Count), _codec, _key);
}
