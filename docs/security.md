# Security

**English** | [繁體中文](security.zh-TW.md)

What the Polhem.JsonRpc packages do against hostile callers and hostile networks, what they leave to the application,
and the limits that are known and accepted. Where a design record explains a protection, the section or the row links
it. Defaults are not repeated here: each option's documentation states its own.

Everything up to the method's own code runs on bytes the caller controls, often before the caller is authenticated.

## Resource limits

| Protection | Where |
|------------|-------|
| The HTTP body is limited before it is parsed, with or without `Content-Length`, including chunked bodies. | `JsonRpcHttpOptions.MaxRequestBodySize` |
| A batch is limited in the number of requests it holds. | `JsonRpcServerOptions.MaxBatchSize` |
| Gzip output is limited per body. | `GzipPayloadCompressor` |
| A body is decompressed only when it starts with the gzip header, whatever its length, under the gzip limit and the budget where one is drawn on. A body shorter than the threshold is written uncompressed unless it starts with that header. An uncompressed body only draws on the budget and is never refused by it, so adding or removing the header of an encoded body on the way gains nothing. | `GzipPayloadCompressor.MinBytesToCompress` |
| All bodies of one message share one decompression budget, so a batch cannot multiply the gzip limit. A body that fails to decompress uses up what is left of it. A body sent uncompressed is not held to the gzip limit, but its length is taken from the budget. | `PayloadOptions.MaxDecompressedBytesPerMessage` |
| The in-memory replay store forgets a scope that stays idle, and a sequence number cannot jump forward without bound. | `MemoryPayloadReplayStore` |

## Which methods can be called

The server registers nothing: it finds a method from its name, so what it refuses to find is the first line of defence
([ADR-001](../maintainers/adr/adr-001-package-split-and-design.md), decisions 2 and 3; the rules are in the
[README](../README.md#how-a-method-is-found)).

| Protection | Where |
|------------|-------|
| Only a public, non-generic instance method with exactly one parameter, or two when the second is an `IJsonRpcStream<T>`, can be an action. Static methods, property accessors and methods declared by `object` are not. | `JsonRpcMethod.IsResolvableAction` |
| The ProgId `rpc` is never found, because the specification reserves method names that start with `rpc.`. | `JsonRpcDispatcher`, ADR-005 decision 3 |
| A streaming method runs only for a single request whose caller reads a stream. A notification, a call inside a batch, and a call from a caller that cannot read a stream are refused before the method runs. | `JsonRpcDispatcher`, ADR-005 decision 2 |
| A name that matches more than one candidate is ambiguous and answered as not found; the server does not pick one. | `JsonRpcDispatcher` |
| By default a method is callable only when its types follow `{Action}Request` → `{Action}Response`, so a public helper that does not follow it is answered as if it did not exist. A policy that throws makes the method not callable. | `JsonRpcServerOptions.MethodPolicy` |
| The ProgId and the action are limited in characters and length before anything is looked up. | `JsonRpcDispatcher` |
| The method policy runs before every filter, so a payload is decrypted only for a call that is allowed to happen. | ADR-001 decision 2, ADR-002 decision 4 |
| The built-in HTTP and in-process transports set the transport kind themselves; headers and `params` cannot claim another. | `JsonRpcTransportInfo`, ADR-001 decision 4 |

## Encrypted payloads

The optional payload packages carry `params` and `result` in an envelope that can be encrypted end to end
([ADR-002](../maintainers/adr/adr-002-payload-packages.md), decisions 2 and 6;
[ADR-003](../maintainers/adr/adr-003-bind-method-into-payload-hmac.md)).

| Protection | Where |
|------------|-------|
| AES-256-CBC with HMAC-SHA256, encrypt-then-MAC, with a 64-byte key. | `AesCbcHmacPayloadEncryptor` |
| The HMAC is compared in constant time and verified before anything is decrypted, so padding errors cannot be told apart from tampering. | `AesCbcHmacPayloadEncryptor` |
| A fresh random IV for every message, from `RandomNumberGenerator`. | `AesCbcHmacPayloadEncryptor` |
| Length fields are checked before the data is sliced, so a truncated message is refused rather than read out of range. | `AesCbcHmacPayloadEncryptor`, `PayloadFrame` |
| The HMAC covers the method name and the direction (request or response). A captured call cannot be sent to another method, and a response cannot be sent back as a request. | ADR-003 decisions 1 and 2 |
| A result comes back in the format of its request, `null` results included. A client that reads results with `UnwrapResult` or `UnwrapResult<T>`, or checks one it does not read with `VerifyResult` (or `OpenResult` given the request's format), refuses a result in another format, so an encrypted call cannot be answered with a plain result. The older `Unwrap` methods do not check this. | ADR-003 decision 6 |
| A method can require a lowest format, and lower ones are refused before a key is asked for. | `IPayloadServerPolicy.GetMinimumFormat` |
| An envelope in which `format`, `value`, `type` or `codec` appears twice is refused (`-32602` unless the application's `ExceptionMapper` maps it), so code that reads the format before the payload is opened sees the format it is opened in. | `PayloadEnvelope.Read`, `PayloadEnvelope.ReadFormat` |
| `NoPayloadEncryptor`, which does not encrypt, is refused unless allowed for development. | `PayloadOptions.AllowNoEncryption` |

## Replayed calls

Replay protection works only where both conditions hold: frames are required, and the policy gives the call a replay
scope. Without either, nothing is checked and a repeated call runs again (ADR-002 decision 4).

| Protection | Where |
|------------|-------|
| With frames required, every encoded and encrypted payload carries a timestamp and a sequence number. The server refuses a request whose timestamp is outside the tolerance. The timestamps of results are not checked. | `PayloadOptions.RequireFrame`, `PayloadOptions.FrameTimestampTolerance` |
| A method that requires unique sequence numbers refuses one already seen in the caller's scope. The built-in store also refuses one too far behind the highest seen, or too far ahead of it. | `IPayloadServerPolicy.RequiresUniqueSequence`, `IPayloadServerPolicy.GetReplayScope`, `MemoryPayloadReplayStore` |
| Such a method accepts encrypted calls only. A plain call has no frame, and the frame of an encoded call is not authenticated, so neither can prove its sequence number new. | ADR-002 decision 4 (amended for 1.1.0) |
| Whether frames are required is a server setting. A request cannot switch them off. | ADR-002 decision 7 |
| The store that `UsePayload` creates when it is given none keeps a scope twice as long as the timestamp tolerance, so a frame old enough to have been forgotten is already refused by its timestamp. A store you create yourself must be given such a lifetime. | `JsonRpcServerOptions.UsePayload`, `MemoryPayloadReplayStore` |

## Types, codecs and parameters

| Protection | Where |
|------------|-------|
| Where the reader decides the type (the server from the method's parameter, a client through `UnwrapResult<T>`), the `type` member is only compared with it; no type is loaded. | ADR-002 decision 5 |
| Where a name must be resolved, the built-in registry resolves only the names registered with it, compared exactly, and never loads a type by name. A resolver you supply instead must screen the whole assembly-qualified name, generic arguments included. | `PayloadTypeRegistry`, `PayloadOptions.TypeResolver` |
| The built-in `json` codec cannot be replaced by registering another codec under its name, and codec names, registered or received, are restricted in characters and length. | `PayloadOptions.RegisterCodec` |
| `params` must be a JSON object. Positional parameters and a missing value are answered with `-32602 Invalid params`. | ADR-001 decision 2 |

## Errors and information leaks

| Protection | Where |
|------------|-------|
| An unexpected exception is answered with `-32603 Internal error`, without its message, type or stack trace. Only `JsonRpcErrorException`, or an `ExceptionMapper` the application sets, chooses what the caller sees. | `JsonRpcDispatcher`, `JsonRpcServerOptions.ExceptionMapper` |
| Payload failures other than a malformed or too-low envelope (a failed HMAC, a replayed frame, a foreign type name, a missing key) all answer the same `-32603`, so the caller cannot tell which check failed, unless the application's `ExceptionMapper` maps them to errors of its own. | `JsonRpcServerOptions.UsePayload` |
| The exception's message is sent in `data` only when `IncludeExceptionDetails` is set. It can reveal which check failed, so it is for development only. | `JsonRpcServerOptions.IncludeExceptionDetails` |
| A call the client aborted is cancelled, not reported as an internal error. | `JsonRpcDispatcher`, `JsonRpcHttpHandler` |

## Deployment

| Protection | Where |
|------------|-------|
| The dispatcher refuses to start when an assembly loaded at that moment was compiled against `Polhem.JsonRpc.Server` 1.0, whose transport kinds have other values. An assembly loaded later is not seen. There is no exception to this check. | `JsonRpcDispatcher`, ADR-001 decision 4 |
| The packages depend on nothing but .NET, and ASP.NET Core for the endpoint. The repository's build fails on a package reference that would reach consumers. | ADR-001 decision 1 |

## Streamed responses

A streamed call keeps a connection open while the method writes, and the client reads data that keeps coming
([ADR-005](../maintainers/adr/adr-005-streaming-responses.md), decisions 7 and 8).

| Protection | Where |
|------------|-------|
| The client limits the size of one event and of the whole stream. It refuses a line that would pass the limit before the end of the line arrives. A server that answers a streamed call with JSON instead is held to the same limits, as a stream of one event. | `HttpTransport.MaxStreamEventSize`, `HttpTransport.MaxStreamSize` |
| A stream, or a JSON answer to a streamed call, that carries no data for a while, keep-alive comments included, counts as lost. The client aborts the request, which cancels the method on the server. | `HttpTransport.StreamIdleTimeout` |
| The client refuses a request with an id inside a stream, because the server cannot call the client. It also refuses an item that names another request. | `HttpTransport`, `JsonRpcConnector` |
| Every item of an encrypted call is encrypted too. Its HMAC covers the digest of the request, the item's sequence number and the method. An item that is dropped, repeated, reordered or moved in from the stream of another request fails to open. | `PayloadStreamSealer`, `PayloadStreamOpener`, ADR-005 decision 7 |
| The result that ends an encrypted stream is bound to the number of items. A stream cut short fails to open, and so does a stream ended with the result of another call or of an ordinary call. | ADR-005 decision 7 |
| The items and the result of a stream share one decompression budget on the client. | `PayloadOptions.MaxDecompressedBytesPerMessage` |

## What the application is responsible for

- **HTTPS.** The payload packages protect `params` and `result`; the rest of the request, the method name included, is
  readable without HTTPS.
- **Authentication and authorization**, in the object factory or in a filter placed before the payload filter. The
  method policy only decides which methods exist; it never sees the caller.
- **Keys**: how they are agreed, stored and rotated. `IPayloadServerPolicy.GetKeyAsync` returns the key of each call.
- **The replay scope** must come from a session authenticated before the payload filter, and cover every holder of the
  key. When several sessions share one key, a call captured in one session can be replayed in another by anybody who
  can present that session; give each session its own key and use the session as the scope
  (`IPayloadServerPolicy.GetReplayScope`).
- **More than one server process.** The in-memory replay store belongs to one process: another server, or the same one
  after a restart, accepts a call it has not seen within the timestamp tolerance. Supply a shared
  `IPayloadReplayStore` when that matters.
- **A custom transport** sets `JsonRpcTransportInfo.Kind` itself; its default is HTTP.
- **Header values.** Repeated headers of one name are joined with commas (`JsonRpcTransportInfo.Headers`); code that
  expects a single value, such as a token, refuses one that contains a comma.
- **Response size on the client.** The HTTP transport reads a whole ordinary response; bound it with
  `HttpClient.MaxResponseContentBufferSize`. A streamed call has limits of its own, which also bound a JSON answer to
  it.
- **Long connections.** The server sets no limit on the items a method writes, because its own code writes them.
  Limit the number of open streams with the host's connection limits or rate limiting.
- **Proxies and compression.** A proxy that buffers the response holds every item back until the end; response
  compression does the same. Configure proxies to pass `text/event-stream` through, and keep compression off the
  endpoint.
- **A filter that runs after the payload filter** wraps `JsonRpcRequestContext.StreamItemSerializer` rather than
  replacing it. Replacing it sends the items of an encrypted call unencrypted, and the client refusing them comes too
  late to keep them secret; the server does not check it. A filter that transforms items runs after the payload filter: one
  before it would have its function replaced by the sealing, so the payload filter refuses such a streaming call with
  `-32603` before the method runs.
- **Leaving `IncludeExceptionDetails` and `AllowNoEncryption` off** in production.

## Known limits

- **Error responses are not authenticated.** A JSON-RPC error carries no payload, so an attacker on the network can
  replace a result with an error. It cannot forge the result of an encrypted call (ADR-003 decisions 5 and 6).
- **The `format`, `type` and `codec` members and the request `id` are outside the HMAC** (ADR-003 decision 5).
  With the built-in codecs and encryptor, changing `format` or `codec` makes the body fail to decode or authenticate;
  a sealed null result has no body to decode, so its `codec` is never resolved. A client that opens a result without
  naming its type resolves it from `type`, among the types its `PayloadTypeRegistry` allows; name the type with
  `UnwrapResult<T>` to rule that out.
- **A result can be swapped with, or replayed as, another result of the same method** on its way to the client,
  because the `id` is not bound. Binding it would make every client track it; it was left out.
- **The replay check runs after decryption and decompression.** A replayed call costs the server the key lookup,
  decryption and decompression of the original body, once per replay; the method does not run.
- **Encoded payloads are not authenticated.** Encoding is compression, not protection; only encrypted payloads are.
  The same holds for the items of a stream.
- **Two runs of the same request can be joined.** The items of an encrypted stream are bound to their request. When
  the server runs the same request twice, a network attacker can join the first items of one run to the rest of the
  other, so the client sees a stream the server never sent. Only replay protection stops the second run (see
  [Replayed calls](#replayed-calls)); without it, an ordinary call can be run twice as well (ADR-005 decision 7).
- **A stream can be ended with an error.** Error responses are not authenticated, so a network attacker can end a
  stream early with one. The client then sees a failed call, not a shorter success.
- **Keep-alive comments are outside every payload.** An inserted comment only resets the client's idle timer.
- **The length of each item of an encrypted stream is visible.** Each item is encrypted and sent on its own, so its
  length shows, in steps of 16 bytes with the built-in AES-CBC encryptor; TLS shows the length of each event as well.
  A stream of short pieces, such as a model writing a reply, can reveal the length of each piece. An application for
  which this matters writes fewer, longer items, for instance by merging what the method produces over a short
  interval. A body long enough to be compressed (`GzipPayloadCompressor.MinBytesToCompress`) is compressed before it
  is encrypted, so its length also depends on how well its content compresses (ADR-005, Consequences).
