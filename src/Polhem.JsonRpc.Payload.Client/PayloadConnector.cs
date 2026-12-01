using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Polhem.JsonRpc.Client;

namespace Polhem.JsonRpc.Payload.Client;

/// <summary>
/// Calls the methods of a JSON-RPC server that uses the payload envelope: it seals the parameters of each call and opens
/// its result, so an encrypted call is made the way a plain call is made with <see cref="JsonRpcConnector"/>.
/// </summary>
/// <remarks>
/// The parameters are sealed with <see cref="PayloadProcessor.WrapRequest"/>, in the format of the call, with the codec
/// of <see cref="PayloadConnectorOptions"/>, the key <see cref="PayloadConnectorOptions.KeyProvider"/> returns and the
/// next sequence number. The result is opened with <see cref="PayloadProcessor.UnwrapResult{T}"/> for the same method
/// and format, or, by a call that returns nothing, checked with <see cref="PayloadProcessor.VerifyResult"/>. Errors are
/// thrown as <see cref="JsonRpcConnector"/> throws them.
/// <para>
/// The connector is thread-safe and meant to be shared by the calls of one key and one replay scope.
/// </para>
/// </remarks>
public sealed class PayloadConnector
{
    private readonly JsonRpcConnector _connector;
    private readonly PayloadProcessor _processor;
    private readonly PayloadFormat _format;
    private readonly string? _codec;
    private readonly Func<byte[]?>? _keyProvider;
    private readonly Func<long>? _sequenceGenerator;
    private long _lastSequence;

    /// <summary>
    /// Initializes a new instance of the <see cref="PayloadConnector"/> class.
    /// </summary>
    /// <param name="connector">The connector the calls are sent through.</param>
    /// <param name="processor">The processor that seals the parameters and opens the results, with the settings the
    /// server uses.</param>
    /// <param name="options">The settings, or <see langword="null"/> for the defaults.</param>
    public PayloadConnector(JsonRpcConnector connector, PayloadProcessor processor, PayloadConnectorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(processor);
        options ??= new PayloadConnectorOptions();
        _connector = connector;
        _processor = processor;
        _format = options.Format;
        _codec = options.Codec;
        _keyProvider = options.KeyProvider;
        _sequenceGenerator = options.SequenceGenerator;
    }

    /// <summary>
    /// Calls a method in the format of <see cref="PayloadConnectorOptions.Format"/> and returns its result.
    /// </summary>
    /// <typeparam name="TResult">The type of the result. <see cref="object"/> opens the result into the type its
    /// envelope names, which must be registered with <see cref="PayloadOptions.TypeResolver"/>.</typeparam>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The parameters. Only a plain call may pass <see langword="null"/>.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The result, or the default value when the method returns nothing.</returns>
    /// <exception cref="JsonRpcErrorException">The server answered with an error.</exception>
    /// <exception cref="InvalidOperationException">
    /// The call is encrypted and there is no key, or the parameters are <see langword="null"/> in a call that is not
    /// plain, or they could not be encoded.
    /// </exception>
    /// <exception cref="InvalidPayloadException">The result is not an envelope, or not in the format of the call.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">An encrypted result fails authentication.</exception>
    [SuppressMessage("ApiDesign", "RS0027:API with optional parameter(s) should have the most parameters amongst its public overloads",
        Justification = "The signature is JsonRpcConnector.InvokeAsync<TResult>, so that a plain call and a sealed one are written alike.")]
    public Task<TResult?> InvokeAsync<TResult>(string method, object? parameters = null, CancellationToken cancellationToken = default)
        => InvokeAsync<TResult>(method, parameters, _format, cancellationToken);

    /// <summary>
    /// Calls a method in the given format and returns its result.
    /// </summary>
    /// <typeparam name="TResult">The type of the result. <see cref="object"/> opens the result into the type its
    /// envelope names, which must be registered with <see cref="PayloadOptions.TypeResolver"/>.</typeparam>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The parameters. Only a plain call may pass <see langword="null"/>.</param>
    /// <param name="format">The format of this call.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The result, or the default value when the method returns nothing.</returns>
    /// <exception cref="JsonRpcErrorException">The server answered with an error.</exception>
    /// <exception cref="InvalidOperationException">
    /// The call is encrypted and there is no key, or the parameters are <see langword="null"/> in a call that is not
    /// plain, or they could not be encoded.
    /// </exception>
    /// <exception cref="InvalidPayloadException">The result is not an envelope, or not in the format of the call.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">An encrypted result fails authentication.</exception>
    public async Task<TResult?> InvokeAsync<TResult>(string method, object? parameters, PayloadFormat format, CancellationToken cancellationToken)
    {
        var key = KeyFor(format);
        var sealedParameters = Wrap(method, parameters, format, key);
        var result = await _connector.InvokeAsync<JsonElement?>(method, sealedParameters, cancellationToken).ConfigureAwait(false);

        // `UnwrapResult<object>` would demand an envelope typed as object, which no server writes.
        return typeof(TResult) == typeof(object)
            ? (TResult?)_processor.UnwrapResult(method, format, result, key)
            : _processor.UnwrapResult<TResult>(method, format, result, key);
    }

    /// <summary>
    /// Calls a method that returns nothing in the format of <see cref="PayloadConnectorOptions.Format"/>, and waits for
    /// the server to confirm it ran.
    /// </summary>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The parameters. Only a plain call may pass <see langword="null"/>.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>A task that completes when the server has answered.</returns>
    /// <exception cref="JsonRpcErrorException">The server answered with an error.</exception>
    /// <exception cref="InvalidOperationException">
    /// The call is encrypted and there is no key, or the parameters are <see langword="null"/> in a call that is not
    /// plain, or they could not be encoded.
    /// </exception>
    /// <exception cref="InvalidPayloadException">The result is not an envelope, or not in the format of the call.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">An encrypted result fails authentication.</exception>
    /// <exception cref="ReplayRejectedException">Frames are required and the result's frame is missing or of another version.</exception>
    public Task InvokeAsync(string method, object? parameters, CancellationToken cancellationToken)
        => InvokeAsync(method, parameters, _format, cancellationToken);

    /// <summary>
    /// Calls a method that returns nothing in the given format, and waits for the server to confirm it ran.
    /// </summary>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The parameters. Only a plain call may pass <see langword="null"/>.</param>
    /// <param name="format">The format of this call.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>A task that completes when the server has answered.</returns>
    /// <exception cref="JsonRpcErrorException">The server answered with an error.</exception>
    /// <exception cref="InvalidOperationException">
    /// The call is encrypted and there is no key, or the parameters are <see langword="null"/> in a call that is not
    /// plain, or they could not be encoded.
    /// </exception>
    /// <exception cref="InvalidPayloadException">The result is not an envelope, or not in the format of the call.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">An encrypted result fails authentication.</exception>
    /// <exception cref="ReplayRejectedException">Frames are required and the result's frame is missing or of another version.</exception>
    /// <remarks>
    /// The result is checked with <see cref="PayloadProcessor.VerifyResult"/> but not opened, so a method that does
    /// return a value needs no registered result type here. For an encrypted call, the check tells the server's answer
    /// from one written without the key; an earlier result of the same method is not told apart (ADR-003, decision 5).
    /// </remarks>
    public async Task InvokeAsync(string method, object? parameters, PayloadFormat format, CancellationToken cancellationToken)
    {
        var key = KeyFor(format);
        var sealedParameters = Wrap(method, parameters, format, key);
        var result = await _connector.InvokeAsync<JsonElement?>(method, sealedParameters, cancellationToken).ConfigureAwait(false);
        _processor.VerifyResult(method, format, result, key);
    }

    /// <summary>
    /// Calls a streaming method in the format of <see cref="PayloadConnectorOptions.Format"/>: each item reaches
    /// <paramref name="onItem"/> as the server writes it, and the result is returned once the stream has ended.
    /// </summary>
    /// <typeparam name="TItem">The type of an item, <c>{Action}Item</c> on the server.</typeparam>
    /// <typeparam name="TResult">The type of the result. <see cref="object"/> opens the result into the type its
    /// envelope names, which must be registered with <see cref="PayloadOptions.TypeResolver"/>.</typeparam>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The parameters. Only a plain call may pass <see langword="null"/>.</param>
    /// <param name="onItem">Called for each item, one at a time and in order.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The result, or the default value when the method returns nothing.</returns>
    /// <exception cref="JsonRpcErrorException">The server answered with an error. Items before it have already reached
    /// <paramref name="onItem"/>.</exception>
    /// <exception cref="NotSupportedException">The transport of the connector cannot stream.</exception>
    /// <exception cref="InvalidPayloadException">An item or the result is not an envelope, or not in the format of the call.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// An encrypted item or result fails authentication: it belongs to another call, is out of order or repeated, or
    /// the result ends the stream before all of its items arrived.
    /// </exception>
    [SuppressMessage("ApiDesign", "RS0027:API with optional parameter(s) should have the most parameters amongst its public overloads",
        Justification = "The signature is JsonRpcConnector.InvokeStreamingAsync, so that a plain call and a sealed one are written alike.")]
    public Task<TResult?> InvokeStreamingAsync<TItem, TResult>(string method, object? parameters,
        Func<TItem, CancellationToken, ValueTask> onItem, CancellationToken cancellationToken = default)
        => InvokeStreamingAsync<TItem, TResult>(method, parameters, _format, onItem, cancellationToken);

    /// <summary>
    /// Calls a streaming method in the given format: each item reaches <paramref name="onItem"/> as the server writes it,
    /// and the result is returned once the stream has ended.
    /// </summary>
    /// <typeparam name="TItem">The type of an item, <c>{Action}Item</c> on the server.</typeparam>
    /// <typeparam name="TResult">The type of the result. <see cref="object"/> opens the result into the type its
    /// envelope names, which must be registered with <see cref="PayloadOptions.TypeResolver"/>.</typeparam>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The parameters. Only a plain call may pass <see langword="null"/>.</param>
    /// <param name="format">The format of this call; the items and the result come back in it.</param>
    /// <param name="onItem">Called for each item, one at a time and in order.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The result, or the default value when the method returns nothing.</returns>
    /// <exception cref="JsonRpcErrorException">The server answered with an error. Items before it have already reached
    /// <paramref name="onItem"/>.</exception>
    /// <exception cref="NotSupportedException">The transport of the connector cannot stream.</exception>
    /// <exception cref="InvalidPayloadException">An item or the result is not an envelope, or not in the format of the call.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// An encrypted item or result fails authentication: it belongs to another call, is out of order or repeated, or
    /// the result ends the stream before all of its items arrived.
    /// </exception>
    /// <remarks>
    /// The items are opened as <typeparamref name="TItem"/>: the envelope's <c>type</c> only has to agree with it. The
    /// items and the result share one decompression budget of <see cref="PayloadOptions.MaxDecompressedBytesPerMessage"/>,
    /// so a long stream, such as a chat, may need a larger value than single calls do.
    /// <para>
    /// A server on 1.3.0 or later answers a method that does not stream with no items. A server on an earlier version
    /// seals the result of such a call as the answer to an ordinary call, so an encrypted call to it fails
    /// authentication; plain and encoded calls read the result.
    /// </para>
    /// </remarks>
    public async Task<TResult?> InvokeStreamingAsync<TItem, TResult>(string method, object? parameters, PayloadFormat format,
        Func<TItem, CancellationToken, ValueTask> onItem, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onItem);
        var key = KeyFor(format);
        var sealedParameters = Wrap(method, parameters, format, key);
        var stream = _processor.CreateStreamOpener(method, PayloadEnvelope.Read(sealedParameters), key);

        var result = await _connector.InvokeStreamingAsync<JsonElement, JsonElement?>(method, sealedParameters,
            (item, itemToken) => onItem(stream.OpenItem<TItem>(item)!, itemToken),
            cancellationToken).ConfigureAwait(false);

        // `OpenResult<object>` would demand an envelope typed as object, which no server writes.
        return typeof(TResult) == typeof(object)
            ? (TResult?)stream.OpenResult(result)
            : stream.OpenResult<TResult>(result);
    }

    private byte[]? KeyFor(PayloadFormat format) => format == PayloadFormat.Encrypted ? _keyProvider?.Invoke() : null;

    private JsonElement Wrap(string method, object? parameters, PayloadFormat format, byte[]? key)
    {
        var sequence = format != PayloadFormat.Plain && _processor.Options.RequireFrame ? NextSequence() : 0;
        return _processor.WrapRequest(method, parameters, format, _codec, key, sequence);
    }

    private long NextSequence() => _sequenceGenerator?.Invoke() ?? Interlocked.Increment(ref _lastSequence);
}
