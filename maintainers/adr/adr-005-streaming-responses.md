# ADR-005: Streamed responses: notifications before the final response

## Status

**Accepted (2026-11-28)**. Extends [ADR-001](adr-001-package-split-and-design.md) and
[ADR-003](adr-003-bind-method-into-payload-hmac.md). The wire format only gains new forms; a client or a server that
does not stream keeps working unchanged against one that does.

> Amended (2026-12-02): an older client can be affected. A server from 1.3.0 takes a call whose `Accept` header includes
> `text/event-stream` as a streamed call and seals its encrypted result with the direction `0x04`, even for a method
> that does not stream (decision 7, point 4). `HttpTransport` before 1.3.0 sends the `Accept` header of
> `HttpClient.DefaultRequestHeaders` on every call, so a client of that age whose `HttpClient` lists
> `text/event-stream` there fails, against a 1.3.0 server, every encrypted call it sends on its own and whose result it
> opens, with "HMAC validation failed". Batches, calls whose result is not read, plain and encoded calls, and clients
> from 1.3.0, which name `Accept` on each request, are not affected. The
> release notes of 1.3.0 tell such deployments to upgrade the clients first, or to remove the header from them.

## Context

The Polhem framework plans an AI assistant whose model, server tools and approval rules stay on the server, with the
client reaching it through the .NET connector. A model's reply has to arrive as it is written, piece by piece. This
package answers each call with one HTTP response holding one JSON-RPC message (ADR-001), so a call cannot report
anything before it ends.

JSON-RPC 2.0 defines no streaming, and does not forbid it. A response "MUST be the same as the value of the id member
in the Request Object", and there is one response per request, so sending several responses with the same `id` breaks
the specification. Notifications can be sent at any time.

Prior art, surveyed 2026-11-28:

| Protocol | How a call streams | Fit |
|----------|--------------------|-----|
| StreamJsonRpc | `IAsyncEnumerable<T>` is pulled by the client with repeated `$/enumerator/next` calls | Needs a duplex connection, or enumerator state kept on the server between calls |
| MCP Streamable HTTP (2025-11-25) | A POST is answered with `text/event-stream`: notifications related to the request, then the response, then the stream ends | Stateless when sessions and resumption are not used; follows JSON-RPC 2.0 |
| Google A2A (`message/stream`) | JSON-RPC over HTTP answered with server-sent events, each a response with the request's `id` | Several responses to one request |
| OpenAI and Anthropic streaming APIs, AG-UI | A POST answered with server-sent events in a format of their own | Not JSON-RPC, but the same HTTP pattern |

"POST one request, read one event stream" is how AI APIs stream, so adopting it surprises nobody, although this package
is not specific to AI.

## Decision

### 1. The pattern is MCP Streamable HTTP's stateless subset

A streamed call is a JSON-RPC request answered by any number of `rpc.item` notifications and then its one response.
The call lives exactly as long as its HTTP request; the server keeps no state about it afterwards. Not adopted from
MCP: the GET stream for messages the server starts, sessions (`Mcp-Session-Id`), resumption (`Last-Event-ID`), and
requests from the server to the client. There is still no duplex connection.

### 2. Wire format

**Request.** An ordinary JSON-RPC request. A client that can read a stream sends
`Accept: application/json, text/event-stream`; only an explicit `text/event-stream` counts, not `*/*`.

**Response to a streaming method, when the client accepts a stream.** Status `200`, `Content-Type: text/event-stream`,
`Cache-Control: no-cache` and `X-Accel-Buffering: no`. The status and the headers are written and flushed as soon as
the method starts, before its first item. Each event carries one JSON-RPC message in its `data` field:

```text
data: {"jsonrpc":"2.0","method":"rpc.item","params":{"id":7,"value":{"text":"Hel"}}}

data: {"jsonrpc":"2.0","method":"rpc.item","params":{"id":7,"value":{"text":"lo"}}}

: ping

data: {"jsonrpc":"2.0","id":7,"result":{"finishReason":"stop"}}

```

- `rpc.item` uses the prefix the specification reserves for "rpc-internal methods and extensions". `params.id` is the
  request's `id`; `params.value` is the item.
- The final response is the last event; the server ends the stream after it. An error after the stream has started is
  a final `error` response, because the status is already `200`. `JsonRpcHttpOptions.StatusCodeSelector` does not
  apply to a streamed response.
- A line starting with `:` is an SSE comment. The server writes `: ping` when nothing has been written for
  `JsonRpcHttpOptions.StreamKeepAliveInterval` (15 seconds by default; `null` turns it off), because proxies close idle
  connections (nginx and AWS ALB after 60 seconds, Cloudflare after 100 by default). A reader ignores comments and the
  SSE fields `event`, `id` and `retry`, and joins several `data` lines of one event with a line feed, as the SSE
  specification says.
- Every event is written and flushed on its own. Response compression must not apply to the endpoint.

**Everything else is unchanged.**

| Case | Answer |
|------|--------|
| A method that does not stream, whatever the client accepts | The `application/json` response of today; a streaming client reads it as a call with no items |
| A streaming method, and the client does not accept a stream (no `text/event-stream`, or a transport's `SendAsync`) | The method does not run. Error `-32600` (Invalid Request) with `data` `{"reason":"streaming-required"}` |
| A streaming method called as a notification | The method does not run and nothing is answered, as for any notification. Nobody would read what it produced |
| A streaming method inside a batch | That call does not run: `-32600` with `data` `{"reason":"streaming-not-allowed-in-batch"}`. The other calls run. A batch is always answered with a JSON array, never a stream |

The error code is the standard `-32600`, not a new one in `-32000`…`-32099`: applications use that range for their own
errors (the Polhem framework uses `-32000`…`-32005` and `-32099`), and a call that needs a stream is a mistake of the
caller, not a condition an application handles at run time.

### 3. `rpc` is not a ProgId

The dispatcher answers `MethodNotFound` to a method whose ProgId is `rpc` (ordinal comparison), so that an application
cannot define a method the specification reserves. This changes behavior for an application that registered a ProgId
named `rpc`; the release notes say so.

### 4. A streaming method takes a stream writer as its second parameter

```csharp
public Task<RunResponse> Run(RunRequest request, IJsonRpcStream<RunItem> stream);
```

- `JsonRpcNamingConventionPolicy` accepts a method `Action` with two parameters when the first is `{Action}Request`,
  the second is `IJsonRpcStream<{Action}Item>`, and it returns `{Action}Response`, `Task<>` or `ValueTask<>` of it.
  Whether another method policy admits the shape depends on what it checks. One that requires a single parameter does
  not. One that decides by something else, such as the Polhem framework's policy, which looks only at an attribute,
  admits a streaming method that carries the attribute. Either way no existing method becomes callable, since none
  takes an `IJsonRpcStream<T>`.
- A call still takes one request and gives one response. The writer is not on the wire: `params` is still one object
  bound to the request class, so the fixed shape that ADR-001, decision 2 (amended 2026-10-05) keeps for evolving a
  contract still holds. The items are a third named type, so they follow the same versioning as requests and
  responses: adding a member does not break an older client.
- `IJsonRpcStream<T>.WriteAsync(T item)` sends one item and completes once it has been written and flushed, so a slow
  reader slows the method down. It may be called from several threads; the writes are serialized, because the sequence
  numbers of decision 7 need one order.
- `IJsonRpcStream<T>.CancellationToken` is cancelled when the call is: when the client disconnects, for HTTP
  `HttpContext.RequestAborted`. The method has no other way to learn of it, so it should pass the token on to expensive
  work such as a model call.
- Writing after the method has completed throws `InvalidOperationException`. If the method throws, the items already
  written stay written and the final response is an error.
- Disconnecting is cancelling. There is no resumption to wait for, and no cancel notification, because there is no
  second channel to send it on.

Turning an existing method into a streaming method breaks every client that calls it without a stream (decision 2).
Add a new method instead.

Rejected:

- **Returning `IAsyncEnumerable<{Action}Item>`.** Natural for an iterator, awkward when the items come from callbacks
  such as a tool running, and it leaves no final response for what a call ends with, such as the reason it finished.
- **Returning a type that wraps the items and the result.** Two things in one return value, and the order "items, then
  the result" is not visible in it.

### 5. Transports gain streaming through a separate interface

```csharp
public interface IJsonRpcStreamingTransport : IJsonRpcTransport
{
    Task<JsonRpcResponse> SendStreamingAsync(
        JsonRpcRequest request,
        Func<JsonRpcRequest, CancellationToken, ValueTask> onNotification,
        CancellationToken cancellationToken = default);
}
```

- `HttpTransport` and `InProcessTransport` implement it. `onNotification` is called once per notification, in order,
  and awaited before the next one is read. The task completes with the final response, so its type says there is
  exactly one, and that it comes last. A notification is a `JsonRpcRequest` whose `IsNotification` is true.
- `JsonRpcConnector` throws `NotSupportedException` for a streamed call over a transport that does not implement it.
- A transport reaches the dispatcher through `JsonRpcDispatcher.DispatchStreamingAsync`, which takes an
  `IJsonRpcStreamSink` in place of the callback:

  ```csharp
  public interface IJsonRpcStreamSink
  {
      ValueTask StartAsync(CancellationToken cancellationToken);
      ValueTask WriteAsync(JsonRpcRequest notification, CancellationToken cancellationToken);
  }
  ```

  `StartAsync` is called once, right before a streaming method runs. When a filter refuses the call, no method
  matches, or the method does not stream, it is not called, and the call is answered as `DispatchAsync` answers it.
  This lets the HTTP handler choose between a JSON body and an event stream once it knows which one it writes.
  `WriteAsync` is called for each `rpc.item` notification, one at a time. If the sink throws, the method is cancelled
  and the exception propagates from `DispatchStreamingAsync` instead of becoming an error response, because nobody is
  left to read one.
- Rejected: a default interface method on `IJsonRpcTransport`. The Polhem framework wraps transports in its own
  `IJsonRpcTransport` implementations; a default that fell back to `SendAsync` would drop every item without a word,
  and one that threw would put a member on every transport that most of them never implement.

### 6. Clients name the item type and receive items through a callback

```csharp
Task<RunResponse> InvokeStreamingAsync<RunItem, RunResponse>(
    string method, object? parameters,
    Func<RunItem, CancellationToken, ValueTask> onItem, CancellationToken cancellationToken = default);
```

- `JsonRpcConnector` and `PayloadConnector` each provide it; `PayloadConnector`'s also takes the `PayloadFormat`.
- The caller always names the item type. A payload item is decoded as that type; the envelope's `type` is written as
  for a result but is not used to choose the type, because it is outside the HMAC (ADR-003, decision 5). There is no
  overload that resolves the type from the envelope: the API is new, so no existing client needs one.
- `onItem` is called for one item at a time. If it throws, the call is aborted (for HTTP, the request is cancelled, so
  the server is cancelled too) and the exception propagates.
- Rejected for now: an `IAsyncEnumerable` form. Ending the enumeration early has to cancel the call, and an unread final
  response must not swallow its error. The Polhem framework's chat client wraps the callback in a channel where it
  knows what an item means; an `IAsyncEnumerable` form can be added later without breaking anything.

### 7. An encrypted stream is bound to its request

The new attacks a stream allows, beyond those ADR-003 covers: dropping, reordering or repeating items; cutting the
stream short and ending it with another final response; and moving items in from another stream of the same method.
The final response protects only itself.

1. **Items are payloads in the format of the request** (ADR-003, decision 6), sealed with the request's codec and key,
   and read only in that format. An item carries no frame: a timestamp per item would not stop an item from being held
   back, and replay is a matter for the request (point 5). The final result of a stream carries
   a frame when `PayloadOptions.RequireFrame` is set, exactly as an ordinary result does, so a reader opens it the same
   way.
2. **The request digest** is SHA-256 of the bytes the request envelope's Base64 `value` decodes to: the encrypted
   payload exactly as sent. The server computes it from the request it received, the client from the request it sent;
   it is never written to the wire. The built-in `AesCbcHmacPayloadEncryptor` uses a random IV, so two requests the
   client seals never share a digest. An `IPayloadEncryptor` that encrypts the same input to the same bytes would let
   two identical unframed requests share one, so an encryptor used with streams must not be deterministic. The same
   request delivered twice does share one; see point 5.
3. **An item's HMAC covers**, after the ciphertext as in ADR-003: the direction `0x03`, the 32-byte request digest, the
   item's sequence number as an unsigned 64-bit big-endian integer counting from 0, and the method in UTF-8, last and
   without a length prefix as in ADR-003. The reader expects the next number and refuses the call on any other.
4. **The final result of a stream** uses the direction `0x04`, followed by the request digest, the number of items as an
   unsigned 64-bit big-endian integer, and the method. The client refuses a result whose count differs from what it
   received. A direction of its own keeps the result of an ordinary call (`0x02`) from ending a stream.
   - Which binding the result takes depends on how the call arrived, not on the method. A call made through the
     streaming entry (`DispatchStreamingAsync`) is answered with a `0x04` result even when its method does not
     stream, with a count of 0. A streaming client therefore accepts `0x04` only, and still reads an ordinary method
     as a call with no items (decision 2).
   - For HTTP, the streaming entry is chosen by the `Accept` header. A client must send `text/event-stream` only on a
     call it reads as a stream: an ordinary encrypted call sent with it gets a `0x04` result that it cannot open as an
     ordinary one. `HttpTransport` names `application/json` on its ordinary calls for this reason.
   - The alternative, a client that accepts `0x02` when no item arrived, was rejected. A man in the middle could cut
     the stream before its first item and end it with the `0x02` result of another call of the same method, which
     reopens the swap of ADR-003, decision 5.
5. **What this does not cover.**
   - Plain and encoded payloads have no HMAC (ADR-002), so their streams have no integrity either.
   - An `error` response is not authenticated (ADR-003, decision 5), so a man in the middle can still end a stream with
     one. The client then sees a failed call, not a shortened success.
   - SSE comments are outside every payload. One inserted by an attacker only resets the client's idle timer
     (decision 8), no more than holding the connection open already does.
   - **A request the server runs twice.** The binding tells streams apart by their request. A man in the middle who
     sends the same encrypted request to the server again gets a second stream with the same digest, so it can join the
     first items of one run to the rest of the other and its result. For a method whose output varies, such as a chat,
     the client then sees a stream the server never sent. The defence is the one ordinary calls already have against
     replay: `PayloadOptions.RequireFrame`, a replay scope and `IPayloadServerPolicy.RequiresUniqueSequence`, so that
     the server refuses the second run. Without them an ordinary call can be run twice as well. Turning them on is the
     deployment's choice, as for ordinary calls; streaming methods do not require it.
6. **Effect on ADR-003, decision 5.** The final result of a stream is bound to its request, so the swap of results of
   the same method that decision accepts is closed for streamed calls. Ordinary calls are unchanged; binding their
   results the same way would be a separate change of the wire format.

Fixed vectors for other implementations, polhem-connector-js among them, are added to `PayloadWireVectorTests` with the
implementation.

The API that carries this:

- **Payload:** `PayloadProcessor.CreateStreamSealer` and `CreateStreamOpener` take the request envelope and the key.
  They return a `PayloadStreamSealer` for the server and a `PayloadStreamOpener` for the client; each keeps the count
  of one call. The opener charges the items and the result to one decompression budget (decision 8).
- **Server:** a filter learns that the caller can receive a stream from `JsonRpcRequestContext.AcceptsStream`. It
  replaces how items are serialized with `JsonRpcRequestContext.StreamItemSerializer`, which the dispatcher calls for
  one item at a time, in the order the items are sent. `PayloadFilter` uses both.

> Amended (2026-12-02): the package ranges let `Polhem.JsonRpc.Payload.Server` 1.1 or 1.2 run under
> `Polhem.JsonRpc.Server` 1.3. Its `PayloadFilter` sets no `StreamItemSerializer`, so every item of an encrypted call
> went out unencrypted. The dispatcher now refuses streaming methods, with `-32603` and before they run, while that
> package before 1.3 is loaded in any context of the process, one in a collectible context until it unloads, or its
> filter is in the pipeline; other methods are not affected. It checks before the filters and again right before the
> method runs, by which time a host's filter that wraps the payload filter has loaded the package; on a cold start that
> first call has already been decrypted by the old filter, but nothing has been written
> (`DispatchStreamingAsync_PayloadFilterBefore13_RefusesStreamingMethod`,
> `DispatchStreamingAsync_PayloadServerLoadedByFilter_RefusesBeforeMethodRuns`,
> `OutdatedPayloadServerProcessTests.DispatchStreamingAsync_PackageLoadedInCollectibleContext_RefusesUntilUnloaded`).

Rejected identities for the stream:

- **The request `id`.** Chosen by the client and repeated across sessions, since by default each `JsonRpcConnector`
  counts from 1; ADR-003 left it unbound so that clients need not track it.
- **The sequence number of the request frame.** Unique once the server has checked it, but there is none when
  `PayloadOptions.RequireFrame` is off.
- **A random value chosen by the server and sent with the first item.** It tells streams apart, but the client cannot
  tell whether it belongs to its own request, so a whole earlier stream of the same method could be replayed to it.

### 8. Limits on the client

A stream is the first case where the client reads data that keeps coming. The server sets no limit on the items it
writes, because its own code writes them; the number of long connections is a matter for the host (Kestrel connection
limits, rate limiting).

| Limit | Where | Default |
|-------|-------|---------|
| Size of one event, items and final response alike; the reader stops before the end of a line it would not keep | `HttpTransport` | 4 MiB, the same as `JsonRpcHttpOptions.MaxRequestBodySize` |
| Total bytes of one stream | `HttpTransport` | 64 MiB; `null` for none |
| Bytes decompressed for one stream, shared by all its items and its result | `PayloadConnector` | `PayloadOptions.MaxDecompressedBytesPerMessage`, as the server shares it across a batch |
| Time without any data, comments included, after which the connection counts as lost | `HttpTransport` | 60 seconds |
| Time for the whole call | `JsonRpcClientOptions.Timeout` | Unchanged; `HttpClient.Timeout` ends when the headers arrive, because the stream is read with `HttpCompletionOption.ResponseHeadersRead` |

When a limit is reached the client aborts the request, which cancels the server, and throws an exception that names
the limit. `InProcessTransport` has no wire and applies none of the byte limits on the wire.

> Amended (2026-12-02): a server may answer a streamed call with JSON instead of a stream. 1.3.0 read that answer whole,
> bounded only by `JsonRpcClientOptions.Timeout`, because a body read with `ResponseHeadersRead` is neither buffered
> nor timed by `HttpClient`. The answer is now held to the limits of a stream that holds one event: its size to the
> smaller of the event and stream limits, and the time without data to the idle limit.

## Consequences

- The HTTP handler writes either a JSON body or an event stream, and the dispatcher learns whether the caller accepts a
  stream from the entry point the transport calls (decision 5). The README's "Design choices and when not to use it" changes: still no duplex
  connection, but a call can stream its response.
- Deployments behind a proxy have to let the event stream through unbuffered. The response headers ask nginx for that;
  other proxies and response compression are configured by the host, and the README says how.
- Each encrypted item pays the cost of a whole payload: compression, an IV, padding, an HMAC and Base64. A few bytes of
  text become roughly 150 to 200. The protocol does not try to avoid that; an application that streams small pieces
  should merge them, for example every 30 to 50 milliseconds.

  > Amended (2026-12-02): since 1.3.0 an item shorter than `GzipPayloadCompressor.MinBytesToCompress` is not
  > compressed ([ADR-002](adr-002-payload-packages.md), decision 2, amended for 1.3.0); it still pays for the IV,
  > padding, HMAC and Base64. Merging items has a second reason: each encrypted item is sent on its own, so its length
  > is visible in steps of the 16-byte AES block, and TLS shows the length of each event as well. A stream of short
  > pieces, such as a model writing a reply, shows the length of each piece; see the
  > [known limits](../../docs/security.md#known-limits) of the security document.

- polhem-connector-js cannot call a streaming method until it implements this ADR. Browsers' `EventSource` only sends
  GET, so it reads the stream with `fetch` and a stream reader.
- The Polhem framework implements `IJsonRpcStreamingTransport` on its own transport wrappers before its assistant can
  stream. Methods it exposes today are unaffected.
- Not decided here: a size limit on ordinary responses read by the client, which have none today. That is a separate
  change.
