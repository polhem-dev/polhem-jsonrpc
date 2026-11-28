using System.Text.Json;

namespace Polhem.JsonRpc.Payload;

/// <summary>
/// Opens the answer to one streamed call: each item in order, then the result, which must be in the format of the
/// request.
/// </summary>
/// <remarks>
/// An encrypted item must be bound to the digest of the request, to the next sequence number and to the method, and
/// the result to the digest, to the number of items opened before it and to the method (ADR-005, decision 7). An item
/// that was dropped, repeated, reordered or taken from the stream of another request, and a result that ends the
/// stream early, fail authentication. Two runs of the same request share a digest, so their parts can be joined unless
/// the server refuses to run a request twice (see <see cref="PayloadStreamSealer"/>). Plain and encoded streams have no
/// HMAC, and nothing in them is checked this way.
/// <para>
/// The caller always names the item type: the envelope's <c>type</c> is outside the HMAC, so it only has to agree.
/// It is not thread-safe; the items of a call are read one at a time.
/// </para>
/// </remarks>
public sealed class PayloadStreamOpener
{
    private readonly PayloadProcessor _processor;
    private readonly string _method;
    private readonly PayloadFormat _format;
    private readonly byte[]? _key;
    private readonly byte[] _requestDigest;
    private readonly PayloadDecompressionBudget _budget;

    internal PayloadStreamOpener(PayloadProcessor processor, string method, PayloadFormat format, byte[]? key, byte[] requestDigest, PayloadDecompressionBudget budget)
    {
        _processor = processor;
        _method = method;
        _format = format;
        _key = key;
        _requestDigest = requestDigest;
        _budget = budget;
    }

    /// <summary>Gets the number of items opened so far.</summary>
    public long Count { get; private set; }

    /// <summary>Opens the next item.</summary>
    /// <typeparam name="T">The item type the caller expects.</typeparam>
    /// <param name="payload">The <c>value</c> of the item's notification.</param>
    /// <returns>The item.</returns>
    /// <exception cref="InvalidPayloadException">The element is not an envelope, or not in the format of the request.</exception>
    /// <exception cref="InvalidOperationException">
    /// The type name names another type, the key is missing, or the body could not be decoded, which includes a body
    /// that decompresses beyond what is left of the stream's budget.
    /// </exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">An encrypted item fails authentication.</exception>
    /// <exception cref="JsonException">A plain item cannot be read as <typeparamref name="T"/>.</exception>
    public T? OpenItem<T>(JsonElement? payload)
    {
        var envelope = Read(payload);
        var item = _processor.OpenStreamPart<T>(envelope, _key, PayloadBinding.StreamItem(_method, _requestDigest, Count), _budget);
        Count++;
        return item;
    }

    /// <summary>Opens the result, after the last item, into <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The result type the caller expects.</typeparam>
    /// <param name="payload">The <c>result</c> element.</param>
    /// <returns>The result, or the default value when the method returned nothing.</returns>
    /// <exception cref="InvalidPayloadException">The element is not an envelope, or not in the format of the request.</exception>
    /// <exception cref="InvalidOperationException">The type name names another type, the key is missing, or the body could not be decoded.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// An encrypted result fails authentication, which includes one written after another number of items than were
    /// opened.
    /// </exception>
    /// <exception cref="ReplayRejectedException">Frames are required and the body's frame is missing or of another version.</exception>
    /// <exception cref="JsonException">A plain result cannot be read as <typeparamref name="T"/>.</exception>
    public T? OpenResult<T>(JsonElement? payload)
        => _processor.OpenStreamPart<T>(Read(payload), _key, PayloadBinding.StreamResult(_method, _requestDigest, Count), _budget);

    /// <summary>
    /// Opens the result, after the last item, into the type its <c>type</c> member names, which must be registered with
    /// <see cref="PayloadOptions.TypeResolver"/>.
    /// </summary>
    /// <param name="payload">The <c>result</c> element.</param>
    /// <returns>The result. A plain one is returned as a <see cref="JsonElement"/>, or <see langword="null"/>.</returns>
    /// <exception cref="InvalidPayloadException">The element is not an envelope, or not in the format of the request.</exception>
    /// <exception cref="InvalidOperationException">The type name is not allowed, the key is missing, or the body could not be decoded.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">An encrypted result fails authentication.</exception>
    /// <exception cref="ReplayRejectedException">Frames are required and the body's frame is missing or of another version.</exception>
    public object? OpenResult(JsonElement? payload)
        => _processor.OpenStreamResult(Read(payload), _key, PayloadBinding.StreamResult(_method, _requestDigest, Count), _budget);

    private PayloadEnvelope Read(JsonElement? payload)
    {
        var envelope = PayloadEnvelope.Read(payload);
        PayloadProcessor.EnsureAnswersRequest(envelope, _format);
        return envelope;
    }
}
