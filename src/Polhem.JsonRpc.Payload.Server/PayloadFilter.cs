using Polhem.JsonRpc.Server;

namespace Polhem.JsonRpc.Payload.Server;

/// <summary>
/// Opens the payload envelope of a request, checks its frame, and seals the result in the same format and codec.
/// </summary>
/// <remarks>
/// It runs after the method is resolved and allowed, and after any filter placed before it, so a body is decrypted only
/// for a call that is allowed to happen. The opened payload is left in the request items as a
/// <see cref="PayloadRequest"/>; <see cref="PayloadParameterBinder"/> binds the parameter from it.
/// <para>
/// For a caller that can receive a stream, each item is sealed in the format of the request, and the result is sealed
/// as the end of a stream, bound to the request and to the number of items, even when the method writes none
/// (ADR-005, decision 7). A filter that transforms items runs after this one and wraps the
/// <see cref="JsonRpcRequestContext.StreamItemSerializer"/> it finds: a streaming call to which a filter before this one
/// has already given a function is refused, with an <see cref="InvalidOperationException"/>, before the method runs,
/// since sealing would replace that function and its transformation would be lost without a word.
/// </para>
/// </remarks>
public sealed class PayloadFilter : IJsonRpcFilter
{
    private readonly PayloadProcessor _processor;
    private readonly IPayloadServerPolicy _policy;
    private readonly IPayloadReplayStore _replayStore;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _tolerance;
    private readonly long _maxDecompressedBytesPerMessage;

    // The key of the message's decompression budget in JsonRpcRequestContext.MessageItems.
    private const string BudgetItem = "Polhem.JsonRpc.Payload.DecompressionBudget";

    /// <summary>Initializes a new instance.</summary>
    /// <remarks>
    /// <see cref="PayloadOptions.FrameTimestampTolerance"/>, <see cref="PayloadOptions.MaxDecompressedBytesPerMessage"/>
    /// and the <see cref="PayloadOptions.TimeProvider"/> that checks request timestamps are read here, once; the other
    /// settings, and the clock that stamps the frames of responses, are read on each call. The tolerance and the clock go
    /// together with the lifetime of the in-memory replay store they decide: a tolerance raised later would let a frame
    /// outlive the scope that remembers its sequence number.
    /// </remarks>
    /// <param name="options">The payload settings shared with the clients.</param>
    /// <param name="policy">The application's answers about each call.</param>
    /// <param name="replayStore">Where sequence numbers are remembered; an in-memory store when <see langword="null"/>.</param>
    public PayloadFilter(PayloadOptions options, IPayloadServerPolicy policy, IPayloadReplayStore? replayStore = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _processor = new PayloadProcessor(options);
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _clock = options.TimeProvider;
        _tolerance = options.FrameTimestampTolerance;
        _maxDecompressedBytesPerMessage = options.MaxDecompressedBytesPerMessage;
        _replayStore = replayStore ?? new MemoryPayloadReplayStore(_tolerance * 2, _clock);
    }

    /// <inheritdoc/>
    public async ValueTask InvokeAsync(JsonRpcRequestContext context, JsonRpcFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var cancellationToken = context.CancellationToken;

        // Checked before anything is read, so that a call refused here costs no key, no decryption and no sequence number.
        if (context.AcceptsStream && context.Method?.ItemType is not null && context.StreamItemSerializer is not null)
        {
            throw new InvalidOperationException(
                "A filter that runs before the payload filter set JsonRpcRequestContext.StreamItemSerializer, which " +
                "sealing the items would replace. Add a filter that transforms items after the payload filter, and have " +
                "it wrap the function it finds; or, if the payload filter was added twice, add it once.");
        }

        var envelope = PayloadEnvelope.Read(context.Request.Params);
        if (envelope.Format < _policy.GetMinimumFormat(context))
        {
            throw new InvalidPayloadException("The method requires a more protected payload format.");
        }
        // Only an encrypted frame is covered by the HMAC, so only an encrypted call can prove its sequence number is new.
        // Where sequence numbers are checked at all (frames on, a replay scope for the caller), a method that requires
        // unique ones refuses the other formats rather than letting them repeat unchecked. Without frames or a scope
        // nothing is checked for any format, so nothing is refused either, as in 1.0.
        if (envelope.Format != PayloadFormat.Encrypted
            // Read on each call, as the processor reads it to decide whether a frame is extracted at all.
            && _processor.Options.RequireFrame
            && _policy.RequiresUniqueSequence(context)
            && _policy.GetReplayScope(context) is not null)
        {
            throw new InvalidPayloadException("The method requires an encrypted payload, whose sequence number can be checked.");
        }
        var key = envelope.Format == PayloadFormat.Encrypted
            ? await _policy.GetKeyAsync(context).ConfigureAwait(false)
            : null;

        // The frame rides inside the body, so the replay checks can only run once the body is decrypted.
        if (!context.MessageItems.TryGetValue(BudgetItem, out var item) || item is not PayloadDecompressionBudget budget)
        {
            budget = new PayloadDecompressionBudget(_maxDecompressedBytesPerMessage);
            context.MessageItems[BudgetItem] = budget;
        }
        var method = context.Request.Method;
        var value = _processor.OpenRequest(envelope, _policy.GetPayloadType(context), key, budget, method, out var frame);
        if (frame != null)
        {
            ValidateTimestamp(frame);
            // Only an encrypted frame is covered by the HMAC. Anybody can write the frame of an encoded body, so recording
            // its sequence number would let a forged call move the scope's window and lock out the genuine ones.
            if (envelope.Format == PayloadFormat.Encrypted)
            {
                await ValidateSequenceAsync(context, frame).ConfigureAwait(false);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        new PayloadRequest(envelope.Format, envelope.Codec, value, frame).Attach(context);

        // Decided by how the call arrived, not by the method: a streaming caller expects the result of a stream, and a
        // method that writes no items ends one with none (ADR-005, decision 7).
        var stream = context.AcceptsStream ? _processor.CreateStreamSealer(method, envelope, key) : null;
        if (stream is not null && context.Method?.ItemType is not null)
        {
            context.StreamItemSerializer = stream.SealItem;
        }

        await next(context).ConfigureAwait(false);

        // The result answers in the format of the request, a null one included, so a client that sent an encrypted call
        // accepts nothing less (ADR-003, decision 6).
        context.Result = stream is not null
            ? stream.SealResult(context.ReturnValue).ToElement()
            : _processor.SealResponse(method, context.ReturnValue, envelope.Format, envelope.Codec, key).ToElement();
    }

    private void ValidateTimestamp(PayloadFrame frame)
    {
        // The difference is taken in double: the timestamp comes from the caller, and `now - TimestampMs` overflows a long
        // for a timestamp near either end of its range.
        double driftMs = Math.Abs((double)_clock.GetUtcNow().ToUnixTimeMilliseconds() - frame.TimestampMs);
        if (driftMs > _tolerance.TotalMilliseconds)
        {
            throw new ReplayRejectedException(
                $"The request timestamp is {Math.Floor(driftMs / 1000)} seconds away from server time, outside the accepted window. Check the client clock.");
        }
    }

    private async ValueTask ValidateSequenceAsync(JsonRpcRequestContext context, PayloadFrame frame)
    {
        if (_policy.GetReplayScope(context) is not { } scope || !_policy.RequiresUniqueSequence(context)) { return; }

        if (!await _replayStore.TryAcceptAsync(scope, frame.Sequence, context.CancellationToken).ConfigureAwait(false))
        {
            throw new ReplayRejectedException(
                "This request repeats a sequence number the session has already used, or falls outside the accepted range.");
        }
    }
}
