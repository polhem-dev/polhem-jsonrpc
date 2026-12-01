# Polhem.JsonRpc.Payload

An optional payload envelope for Polhem.JsonRpc: the `params` of a request and the `result` of a response travel as
plain JSON, as an encoded body (a codec, then gzip, by default for a body of 256 bytes or more), or as an encrypted one
(AES-256-CBC with HMAC-SHA256), with an optional frame that guards against replay. It is the wire format of the Polhem
framework; its TypeScript client reads the envelope, the `json` codec and the encryption, but not yet the frame.
It supports trimming and Native AOT, so it runs on iOS, Android and WebAssembly.

```csharp
var payload = new PayloadProcessor(new PayloadOptions { RequireFrame = true });

var parameters = payload.WrapRequest("Calculator.Add", new AddRequest { A = 1, B = 2 }, PayloadFormat.Encrypted, key: sessionKey, sequence: next);
var result = await rpc.InvokeAsync<JsonElement>("Calculator.Add", parameters);
var added = payload.UnwrapResult<AddResponse>("Calculator.Add", PayloadFormat.Encrypted, result, sessionKey)!;
```

`Polhem.JsonRpc.Payload.Client` does this for every call: its `PayloadConnector` is called like `JsonRpcConnector`.
The format, the codec, the key and the sequence number are chosen per call. An encrypted payload is bound to the method
and the direction under its HMAC, so it cannot be sent to another method or sent back as a request.
The items of a streamed call are sealed and opened with `PayloadProcessor.CreateStreamSealer` and
`CreateStreamOpener`; an encrypted item is also bound to the request and to its place in the stream.
`UnwrapResult<T>` decodes into the type the caller expects and only checks the envelope's `type` against it;
`UnwrapResult` without a type argument resolves the type from
that name and accepts only the types registered with `PayloadOptions.TypeResolver`. Under Native AOT, give `PayloadOptions.SerializerOptions` and the JSON codec options
whose `TypeInfoResolver` is a source-generated `JsonSerializerContext`.

Documentation and samples: https://github.com/polhem-dev/polhem-jsonrpc
