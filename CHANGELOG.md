# Changelog

**English** | [繁體中文](CHANGELOG.zh-TW.md)

Notable changes to the Polhem.JsonRpc packages. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/), except for the entries marked **Breaking**.

## [Unreleased]

## [1.4.0] - 2026-12-02

### Security

- **Behavior change:** `PayloadFilter` refuses a streaming call, with `-32603` and before it opens the request, when a filter
  before it has already set `JsonRpcRequestContext.StreamItemSerializer`. It replaced that function with its own, so
  whatever the earlier filter did to the items, redacting them for instance, was lost without a word. A filter that
  transforms items runs after the payload filter and wraps the function it finds.
- `HttpTransport` holds a JSON answer to a streamed call to the limits of a stream: `MaxStreamEventSize` (or
  `MaxStreamSize` when smaller) and `StreamIdleTimeout`. It read such an answer whole, with no limit but
  `JsonRpcClientOptions.Timeout`, so a server could make `InvokeStreamingAsync` take any amount of memory, or wait as
  long as the call may last, by answering with JSON instead of a stream. A method that does not stream, called with
  `InvokeStreamingAsync`, now fails with `InvalidDataException` when its answer is larger than 4 MiB by default.
- `PayloadConnector.InvokeAsync`, the overload that returns nothing, checks the result before it returns: it must be in
  the format of the call and, when encrypted, authenticate for the method and the response direction. It took any
  answer as the confirmation that the method ran, so somebody on the way could answer an encrypted call without passing
  it on. As for `InvokeAsync<T>`, an earlier result of the same method still passes (ADR-003, decision 5). A plain call
  through this overload now needs a plain envelope as its result, as `InvokeAsync<T>` does.
- `JsonRpcDispatcher` refuses streaming methods, with `-32603` and before they run, while
  `Polhem.JsonRpc.Payload.Server` before 1.3 is loaded in any context of the process (one in a collectible context
  until it unloads) or its filter is in the pipeline, wrapped in a filter of the host's or not. That package does not know of items, so under `Polhem.JsonRpc.Server` 1.3 every item of
  an encrypted call went out unencrypted. Upgrade the Polhem.JsonRpc packages together.

### Added

- `JsonRpcStreamItem` writes and reads the `rpc.item` notification of a streamed call, so the server, the client and a
  transport of its own share one definition of it. The bytes on the wire do not change. An overload takes the item
  with its `JsonTypeInfo` and serializes it into the notification directly.
- `PayloadProcessor.VerifyResult` checks the result of a call without reading its value or resolving its type: its
  format and, when encrypted, its authentication for the method and the response direction.

### Changed

- A streaming method's plain items are serialized straight into their notification, into a buffer each thread keeps,
  rather than through a `JsonElement` of their own and a buffer grown anew for each item. Measured through
  `JsonRpcDispatcher.DispatchStreamingAsync`, a small item allocates 488 bytes instead of 1168 and takes about a fifth
  less time. Encrypted items save the buffer only, since the payload filter hands each one over as a `JsonElement`.

### Fixed

- The event stream reader skips a byte order mark that arrives over more than one read. It skipped one only when the
  first read held all three bytes, and otherwise dropped the first event.
- A write that a streaming method left running when it returned could throw `ObjectDisposedException` instead of the
  documented `InvalidOperationException`, and reading `IJsonRpcStream<T>.CancellationToken` after the method had
  returned threw `ObjectDisposedException`. Such a write now throws `InvalidOperationException`, and the token can be
  read after the method has returned; it is no longer cancelled then.

## [1.3.0] - 2026-11-28

### Added

- Streamed responses (ADR-005). A method that takes an `IJsonRpcStream<{Action}Item>` as a second parameter sends
  items before its response, such as the text of an answer as it is written:
  - Each item reaches the caller as an `rpc.item` notification, and the response comes last.
  - The method writes each item with `IJsonRpcStream<T>.WriteAsync`. `IJsonRpcStream<T>.CancellationToken` is
    cancelled when the call is, for example when the client disconnects.
  - Over HTTP, a caller that sends `Accept: text/event-stream` gets server-sent events.
  - `JsonRpcConnector.InvokeStreamingAsync<TItem, TResult>` hands each item to a callback as it arrives.
  - `HttpTransport` and `InProcessTransport` implement the new `IJsonRpcStreamingTransport`.
  - `HttpTransport.MaxStreamEventSize`, `MaxStreamSize` and `StreamIdleTimeout` bound what a client reads.
  - `JsonRpcHttpOptions.StreamKeepAliveInterval` writes a comment while a method is quiet, so that proxies keep the
    connection open.
  - A transport of your own calls `JsonRpcDispatcher.DispatchStreamingAsync` with an `IJsonRpcStreamSink`.
- A streaming method is refused, without running, for a caller that cannot read a stream and inside a batch. The
  error is `-32600`, with a `data.reason` of `streaming-required` or `streaming-not-allowed-in-batch`.
- Encrypted streams.
  - `PayloadConnector.InvokeStreamingAsync<TItem, TResult>` makes a streamed call with the payload envelope.
  - `PayloadFilter` seals each item in the format of the request.
  - `PayloadProcessor.CreateStreamSealer` and `CreateStreamOpener` do the same for code that seals by hand. They
    return a `PayloadStreamSealer` and a `PayloadStreamOpener`, which keep the count of one call in `Count`.
  - A filter learns whether the caller reads a stream from `JsonRpcRequestContext.AcceptsStream`, and whether the
    method streams from `JsonRpcMethod.ItemType`. It can replace how items are serialized with
    `JsonRpcRequestContext.StreamItemSerializer`.

### Security

- The items of an encrypted streamed call are encrypted and bound under the HMAC to the digest of the request, to their
  place in the stream and to the method. The result that ends the stream is bound to the number of items. An item
  that is dropped, repeated, reordered or moved in from another call fails to open, and so does a stream cut short or
  ended with another result. Two runs of the same request can still be joined unless replay protection refuses the
  second. The wire format, with fixed vectors for other clients, is in ADR-005, decision 7.

### Changed

- **Breaking (wire format, older readers):** small payload bodies are written uncompressed. `GzipPayloadCompressor`
  compresses an encoded or encrypted body from `MinBytesToCompress` bytes, 256 by default
  (`GzipPayloadCompressor.DefaultMinBytesToCompress`), and a shorter one only when it starts with the gzip header, which
  a reader would otherwise take for compressed, because gzip makes a short body slower to write and read and
  often larger. Readers since 1.1.0, the Polhem framework since 1.3.0, and polhem-connector-js already read such a body.
  A deployment that still has an older reader (Polhem.JsonRpc 1.0.0, or the Polhem framework up to 1.2.x) fails on a
  short encoded body; it passes a threshold of 0 to the new constructor `GzipPayloadCompressor(long, int)` on its
  writers. ADR-002, decision 2, amended for 1.3.0.
- **Breaking:** the ProgId `rpc` is no longer found. JSON-RPC 2.0 reserves method names that start with `rpc.`,
  so a method named `rpc.Something` is answered with `-32601 Method not found`. Before, an application could register
  a ProgId named `rpc`.
- **Behavior change:** `HttpTransport` names `Accept: application/json` on ordinary calls. An `Accept` header set in
  `HttpClient.DefaultRequestHeaders` no longer reaches them. Without this, an `Accept` that included
  `text/event-stream` made the server answer an encrypted ordinary call as a stream, which the call could not open.
  Set the header in a `DelegatingHandler` if a proxy needs another value.
- **Breaking (wire format, older clients):** upgrade the clients first, or together with the server, where a client's
  `HttpClient` lists `text/event-stream` in `DefaultRequestHeaders.Accept`. A server from this version takes a call
  whose `Accept` header includes `text/event-stream` as a streamed call, and seals its encrypted result as the end of a
  stream, even for a method that does not stream (ADR-005, decision 7). `HttpTransport` before this version sends the
  default `Accept` header on every call, so such a client fails every encrypted call it sends on its own and whose
  result it opens (`PayloadConnector.InvokeAsync<T>`, or `UnwrapResult` by hand) against an upgraded server, with
  `CryptographicException` ("HMAC validation failed"). Batches, which are answered with JSON, and calls whose result
  is not read are not affected; nor are plain and encoded calls, nor a client from this version, which names `Accept`
  on each request. A client that cannot be upgraded first removes `text/event-stream` from its default headers.
- **Behavior change:** method policies see streaming methods. A method with two parameters was never resolved before,
  so no `IJsonRpcMethodPolicy` saw one. A method whose second parameter is an `IJsonRpcStream<T>` is now resolved and
  passed to the policy. `JsonRpcNamingConventionPolicy` accepts it when its item type is named `{Action}Item`. A policy
  that decides without looking at the parameters admits it as well; no existing method takes such a parameter.
- polhem-connector-js cannot call streaming methods until it implements ADR-005. Its other calls are unchanged.

## [1.2.0] - 2026-10-05

### Added

- A new package, `Polhem.JsonRpc.Payload.Client`, with `PayloadConnector`: it seals the parameters of each call into
  the payload envelope and opens its result, so an encrypted call is written like a plain one,
  `rpc.InvokeAsync<AddResponse>("Calculator.Add", request)`. `PayloadConnectorOptions` sets the default format
  (encrypted), the codec, a function that returns the key, and optionally one that returns the sequence numbers; an
  overload takes the format of a single call. An encrypted call without a key fails before it is sent. See ADR-004.

### Security

- `PayloadEnvelope.Read` and `PayloadEnvelope.ReadFormat` refuse an envelope in which `format`, `value`, `type` or
  `codec` appears more than once (`InvalidPayloadException`, answered `-32602` by `UsePayload`). Both took the last
  value until now, but only because of how System.Text.Json reads them; an access filter that decides by
  `ReadFormat`, as the Polhem framework's does, could otherwise be shown another format than the one the payload is
  opened in. Neither this package nor polhem-connector-js writes a member twice.

### Changed

- **Behavior change:** under Native AOT, the `JsonRpcDispatcher` constructor throws `InvalidOperationException` saying
  that the server package does not support Native AOT. Since 1.1.0 it threw `PlatformNotSupportedException` there, from
  the check for code compiled against `Polhem.JsonRpc.Server` 1.0, which cannot list assembly references under Native
  AOT. `Polhem.JsonRpc.Server` has never supported Native AOT (it is marked `RequiresDynamicCode`); 1.0 happened to run.

## [1.1.1] - 2026-10-05

### Security

- **Breaking:** `JsonRpcServerOptions.AllowCodeCompiledAgainst10` has no effect and is marked obsolete: the `JsonRpcDispatcher`
  constructor throws while any assembly compiled against `Polhem.JsonRpc.Server` 1.0 is loaded, whatever the option
  says. In 1.1.0 the option let such code run, and the exception message advised setting it for code that "never reads
  the transport kind". Code compiled against 1.0 that reads or sets the kind takes HTTP and in-process calls for each
  other: `Polhem.JsonRpc.AspNetCore` 1.0 marks every HTTP call as in-process, and the Polhem framework 1.2.0 takes every
  HTTP call for an in-process one. Either lets a call past access checks an application skips for in-process calls.
  A host that set the option upgrades `Polhem.JsonRpc.Server` to 1.1.1 and recompiles, or upgrades, what the exception
  names.

## [1.1.0] - 2026-10-05

### Added

- `JsonRpcServerOptions.AllowCodeCompiledAgainst10`, and a check behind it: **behavior change**, the
  `JsonRpcDispatcher` constructor throws `InvalidOperationException` when a loaded assembly was compiled against
  `Polhem.JsonRpc.Server` 1.0, naming it, because such code reads `JsonRpcTransportKind` with the old numbers. Set the
  option only for code that never reads the transport kind.
- A `JsonRpcDispatcher` constructor that takes the object factory apart from the options.
- `PayloadProcessor.WrapRequest`, `SealResponse`, `UnwrapResult` and `UnwrapResult<T>`, and overloads of
  `OpenRequest` and `OpenResult` that take the JSON-RPC method: they bind an encrypted payload to its call (see
  Changed). `IPayloadEncryptor` gains `Encrypt` and `Decrypt` overloads that authenticate associated data.
- `PayloadOptions.TimeProvider`: the clock frames are stamped with and their timestamps checked against. It defaults to
  the system clock, and `PayloadFilter` passes it to the in-memory replay store it creates.
- `JsonRpcSerializer.ReadRequests(utf8Json, maxBatchSize)`: refuses a batch larger than the limit from the length of
  the parsed array, before a request is read from any of its entries.
- `IPayloadServerPolicy.GetMinimumFormat`: the lowest format a method accepts. A call in a lower format is answered
  `-32602` before a key is asked for or its body is read. The default accepts every format, as before.
- `JsonRpcRequestContext.MessageItems`: values shared by every call of one message, the call alone or all the calls of
  a batch, for a filter that accounts for the whole message.
- `PayloadOptions.MaxDecompressedBytesPerMessage` (default 50 MiB): how much a server decompresses for one message in
  total, the call alone or all the calls of a batch. `PayloadDecompressionBudget`,
  `IPayloadCompressor.Decompress(byte[], long)` (with a default implementation, and implemented by
  `GzipPayloadCompressor`) and an overload of
  `PayloadProcessor.OpenRequest` carry it. `PayloadFilter` reads the setting once, when it is created.

### Changed

- **Breaking (wire format):** the HMAC of an encrypted payload also covers the direction and the JSON-RPC method of the
  call (ADR-003), so a captured encrypted call cannot be sent to another method, nor a result sent back as a request.
  Both were possible before, with or without frames. The bytes keep their layout, but a payload written by 1.0, by the
  Polhem framework before its matching release, or by polhem-connector-js before its matching release fails its HMAC
  and is refused; there is no compatibility mode, because a reader that accepted both would be downgraded. The three
  are released together. Like the renumbering of `JsonRpcTransportKind` below, this breaks compatibility in a minor
  release, an exception to Semantic Versioning.
- **Breaking (wire format):** a result answers in the format of its request (ADR-003, decision 6). A method that
  returns null is no longer answered with a plain `null`: the result is sealed in the request's format with an empty
  `type` and an empty body. `UnwrapResult` and `OpenResult` take the format the request was sent in and refuse a result
  in another one with `InvalidPayloadException`, so a result swapped on the way for a plain one is not taken.
- **Breaking (behavior):** `Wrap`, `Seal`, `Unwrap`, `Unwrap<T>`, and the `OpenRequest` and `OpenResult` overloads
  that take no method refuse an encrypted payload with `InvalidOperationException`; plain and encoded payloads work as
  before. An `IPayloadEncryptor` written against 1.0 throws `NotSupportedException` until it implements the overloads
  with associated data. The two-argument `Encrypt` and `Decrypt` of `AesCbcHmacPayloadEncryptor` stay as in 1.0,
  unbound, for data that is not a payload.
- `JsonRpcDispatcher` resolves the methods of an object type once, the first time the type is used, and asks the method
  policy about each of them then, once, rather than one method name at a time; the answers are kept for the
  dispatcher's life.
- **Wire-visible:** a method the policy throws for is not callable and is answered `-32601 Method not found`, every
  time; the type's other methods still are. Before, each such call failed with `-32603`, or what the host's `ExceptionMapper` made of the exception.
- **Wire-visible:** `PayloadParameterBinder` answers a plain value that is not an object, or that System.Text.Json cannot create, with
  `-32602 Invalid params` instead of `-32603 Internal error`, as the dispatcher's own binder does.
- **Wire-visible:** `UsePayload` answers `InvalidPayloadException` (a malformed envelope, a call below the method's minimum format, or an unencrypted call refused where unique sequence numbers are checked) with `-32602 Invalid params` instead of
  `-32603 Internal error`. An `ExceptionMapper` set before `UsePayload` still answers first; every other payload failure
  stays `-32603`, so the answer does not say which check failed.
- **Behavior change:** `JsonRpcConnector` reads its `JsonRpcClientOptions` once, when it is created, interceptors included. Before, only
  `SerializerOptions` was read then, and the rest on every call, so adding an interceptor while calls ran could throw.
- **Behavior change:** `JsonRpcConnector` refuses a response that carries the id of another request, and an `IdGenerator` that returns no
  id. A batch refuses a call whose id is null or already in the batch.
- The PayloadQuickStart sample derives each client's key from the demo key and its `X-Client-Id`, so a call replayed
  under another client id no longer starts over in a fresh replay scope. It also requires encrypted calls.
- **Breaking (binary):** `JsonRpcTransportKind.Http` is now 0 and `InProcess` 1; `Custom` stays 2. `InProcess` was the
  default value, so a custom transport that left the kind unset was treated as in process, which a host may trust more
  than a remote caller. Recompile against this version: code compiled against 1.0 compares with the old numbers and
  takes every HTTP call for an in-process one. This version breaks binary compatibility in a minor release, an exception
  to Semantic Versioning: the Polhem framework releases a build against it at the same time and deprecates the one
  before. An application that upgrades these packages but still runs code compiled against 1.0 lets unauthenticated
  HTTP calls through as in-process ones. **Upgrade every `Polhem.JsonRpc` package together:** the 1.0 packages accept
  any later version of each other, so upgrading only one of them, `Polhem.JsonRpc.Payload.Server` for instance, can
  bring in `Polhem.JsonRpc.Server` 1.1 under `Polhem.JsonRpc.AspNetCore` 1.0, which then marks every HTTP call as in
  process. The `JsonRpcDispatcher` constructor now throws in that case (see Added).
- **Wire-visible:** A request without `params` is answered with `-32602 Invalid params`, with or without the payload packages. It used to
  bind `null`, so the method usually failed and the caller got `-32603`.
- **Behavior change:** a record's `Equals(T)` is no longer resolvable as an action, even under a method policy that admits every method.
- **Wire format (readers):** `GzipPayloadCompressor` reads a body that does not start with the gzip header as it is,
  uncompressed. This is the
  first step towards leaving small bodies uncompressed: every reader has to accept them before a writer sends one.
  An encoded body is decompressed without a key; besides the limits on decompression below, a deployment that cares
  requires encrypted calls with `IPayloadServerPolicy.GetMinimumFormat`.
- **Wire-visible:** where sequence numbers are checked (`PayloadOptions.RequireFrame` on, and a replay scope from
  `IPayloadServerPolicy.GetReplayScope`), a method whose `RequiresUniqueSequence` is true refuses plain and encoded
  calls with `-32602`. Only an encrypted frame is covered by the HMAC; anybody can write the frame of an encoded call,
  so it can neither prove its sequence number new nor be allowed to move the scope's window. In 1.0.0 an encoded call
  was checked, and a forged one could lock out the genuine encrypted calls after it; a plain call carries no frame and
  was never checked. Without frames or a scope nothing is checked or refused, as before. The policy answers
  `RequiresUniqueSequence` and `GetReplayScope` for a plain or encoded call without being asked for a key, so it has
  to answer them from the request context.
- **Behavior change:** a message shares one decompression budget (`MaxDecompressedBytesPerMessage`), the call alone or
  all the calls of a batch, each call drawing on what the calls before it left, notifications included. An encoded
  body is decompressed without a key; with gzip compressed at its best level, one 4 MiB request of 62 bodies could
  otherwise make the server allocate about 11 GiB and spend about 10 seconds of CPU. The budget sits on top of each
  body's own limit, `GzipPayloadCompressor.MaxDecompressedBytes`: neither raises the other. A body that fails to
  decompress uses up the rest of the budget, and a body sent uncompressed draws on it by its length.

### Fixed

- `AddJsonRpcServer` no longer writes the object factory it resolves into the shared `JsonRpcServerOptions`. A second
  service provider built from the same services used the first provider's factory, and failed once that provider was
  disposed.
- `HttpTransport` gives each request a `Content-Type` value of its own. All requests of the process shared one, so a
  handler that changed it in place, adding a parameter for instance, changed every later request, of every
  `HttpClient`, until the header grew too long to send.
- A method name the caller made up no longer stays in the dispatcher's method cache, so names that resolve to nothing
  cannot grow its memory. The lookup runs before any filter, so before authentication.
- A batch larger than `MaxBatchSize` is refused before a request object is built for each of its entries.
- An exception from `IJsonRpcObjectFactory.ReleaseObjectAsync` or from `ExceptionMapper` no longer escapes the
  dispatcher: the call is answered `-32603` and the rest of the batch is answered as usual. A call that already failed
  keeps its own error.
- A batch whose caller cancels stops before its next call instead of running every remaining call.
- `MemoryPayloadReplayStore` could accept a replayed sequence number when a call reached an idle scope while a sweep
  was removing it.
- When the server answers a whole batch with one error (too large, for instance), each call of the batch now fails with
  that error, instead of "The server did not answer this call of the batch".
- A batch whose `IdGenerator` repeated an id left a task that never completed.
- `JsonRpcConnector` no longer needs `JsonElement` in a source-generated serializer context, for a `JsonElement`
  sent as parameters (what `PayloadProcessor.Wrap` returns) or read as the result, so the payload flow works under
  Native AOT. The non-generic `InvokeAsync` does not read the result at all.
- A trimmed application, such as an iOS head, no longer gets warning IL2072 from `PayloadParameterBinder` or
  `DefaultParameterBinder`. `Polhem.JsonRpc.Server`, `Polhem.JsonRpc.AspNetCore` and `Polhem.JsonRpc.Payload.Server`
  now run the trim analyzer, though they still do not claim to support trimming.
- A request or response that starts with a UTF-8 byte order mark is read instead of answered with `-32700 Parse error`.
- A frame timestamp whose distance from the server clock overflows a 64-bit integer is refused like any other
  timestamp outside the tolerance, instead of failing with an arithmetic overflow.
- `PayloadFilter` reads `FrameTimestampTolerance` and the `TimeProvider` that checks request timestamps once, when it
  is created, together with the lifetime of the replay store they decide. A tolerance raised after `UsePayload` let a captured call be replayed
  after its scope was forgotten.

## [1.0.0] - 2026-10-03

### Removed

- The options for an older wire format: `JsonRpcServerOptions.InternalErrorCode`, `JsonRpcRequestContext.ResponseMembers`,
  `JsonRpcResponse.AdditionalMembers`, and `JsonRpcWriteOptions` with `OmitNullId` (and the `options` parameters that
  took it, and `JsonRpcHttpOptions.WriteOptions`). Responses are always written as the specification defines them, and
  unknown response members are ignored when read ([ADR-001](maintainers/adr/adr-001-package-split-and-design.md),
  decision 6).

### Added

- `Polhem.JsonRpc.Payload` (optional): the payload envelope around `params` and `result` (`format`, `value`, `type`,
  `codec`), the JSON codec, gzip with a limit on the decompressed size, AES-256-CBC with HMAC-SHA256, the 17-byte
  replay frame, and `PayloadProcessor`, which wraps parameters and unwraps results per call. A reader that decides the
  type itself (a server from the method's parameter, a client through `Unwrap<T>`) only checks the envelope's `type`
  against it, so contract types are registered only for a client that resolves results by name. It supports trimming
  and Native AOT. The wire format is the one the Polhem framework and polhem-connector-js already speak
  ([ADR-002](maintainers/adr/adr-002-payload-packages.md)).
- `Polhem.JsonRpc.Payload.Server` (optional): `PayloadFilter`, which opens the envelope of a request, checks the frame's
  timestamp and sequence number, and answers in the same format and codec; `IPayloadServerPolicy` for the key, the
  replay scope and the type to decode into; `MemoryPayloadReplayStore`; and `JsonRpcServerOptions.UsePayload`.
- The PayloadQuickStart samples: an encrypted call and a replayed call refused, end to end.

## [0.1.0] - 2026-10-02

### Added

- `Polhem.JsonRpc`: request, response, error and id types, the standard error codes, `JsonRpcSerializer` (reads and
  writes messages without reflection) and `IJsonRpcTransport`.
- `Polhem.JsonRpc.Server`: `JsonRpcDispatcher` with batches and notifications. A method name `ProgId.Action` calls
  the action on the object the application's `IJsonRpcObjectFactory` creates for the ProgId; an action is callable
  when its parameter is named `{Action}Request` and its result `{Action}Response`. Filters, exception mapping and
  `InProcessTransport`. A method's return value is serialized after the filters have run, so a filter can write the
  result in its own form from `ReturnValue`.
- `Polhem.JsonRpc.AspNetCore`: `AddJsonRpcServer`, `MapJsonRpc` and `JsonRpcHttpHandler`. `AddJsonRpcServer` builds
  on server and HTTP options registered before it, so a framework can set them up and an application add to them.
- Options for a host that keeps an older wire format: `InternalErrorCode`, `ResponseMembers`, `OmitNullId` and
  `StatusCodeSelector`.
- `Polhem.JsonRpc.Client`: `JsonRpcConnector` with calls, notifications and batches, `HttpTransport` and
  interceptors. It supports trimming and Native AOT.

[Unreleased]: https://github.com/polhem-dev/polhem-jsonrpc/compare/v1.4.0...HEAD
[1.4.0]: https://github.com/polhem-dev/polhem-jsonrpc/compare/v1.3.0...v1.4.0
[1.3.0]: https://github.com/polhem-dev/polhem-jsonrpc/compare/v1.2.0...v1.3.0
[1.2.0]: https://github.com/polhem-dev/polhem-jsonrpc/compare/v1.1.1...v1.2.0
[1.1.1]: https://github.com/polhem-dev/polhem-jsonrpc/compare/v1.1.0...v1.1.1
[1.1.0]: https://github.com/polhem-dev/polhem-jsonrpc/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/polhem-dev/polhem-jsonrpc/compare/v0.1.0...v1.0.0
[0.1.0]: https://github.com/polhem-dev/polhem-jsonrpc/releases/tag/v0.1.0
