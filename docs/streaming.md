# How a streamed call is processed

**English** | [繁體中文](streaming.zh-TW.md)

What happens to a streamed call, over HTTP. A streamed call is an ordinary call whose method sends items before its
response, so this document describes only what differs from [request-flow.md](request-flow.md): read that first. How
to write a streaming method and call it is in the README's [Streamed responses](../README.md#streamed-responses); the
wire format and the reasons behind it are in [ADR-005](../maintainers/adr/adr-005-streaming-responses.md).

## Overview

The client asks for `text/event-stream`. The server answers a streaming method with server-sent events: one `rpc.item`
notification for each item the method writes, then the response as the last event. The call is still one HTTP request,
and the server keeps nothing about it afterwards.

```mermaid
sequenceDiagram
    participant App as Caller
    participant Cli as Client<br/>(connector + transport)
    participant H as HTTP endpoint
    participant D as Dispatcher
    participant M as Streaming method

    App->>Cli: InvokeStreamingAsync(method, params, onItem)
    Cli->>H: POST, Accept: application/json, text/event-stream
    H->>D: DispatchStreamingAsync(request, sink)
    D->>H: Start the stream (200, text/event-stream)
    D->>M: Call with the request and a stream writer
    loop Each item
        M->>D: stream.WriteAsync(item)
        D->>H: rpc.item notification
        H-->>Cli: data: event
        Cli->>App: onItem(item)
    end
    M-->>D: Response
    D-->>H: Final response
    H-->>Cli: data: event (last)
    Cli-->>App: Typed result
```

## Server

`JsonRpcHttpHandler` takes the streaming path only when the `Accept` header names `text/event-stream` explicitly and the
body holds one valid request; a batch always goes the ordinary way. It hands the dispatcher an event-stream sink in
place of a JSON body.

The dispatcher resolves the method and runs the filters as for any call. Only right before a streaming method runs
does it start the stream, so a call that is refused, that finds no method, or whose method does not stream is still
answered with JSON and the usual status code.

```mermaid
sequenceDiagram
    participant H as JsonRpcHttpHandler
    participant D as JsonRpcDispatcher
    participant F as Filters
    participant M as Streaming method
    participant S as Event-stream sink

    H->>D: DispatchStreamingAsync(request, sink)
    D->>D: Find the method, check it may stream
    D->>F: Run the filters
    F->>F: PayloadFilter sets the item serializer (optional)
    F->>D: Call the method
    D->>S: StartAsync: 200, text/event-stream, flush headers
    S->>S: Start the keep-alive comments
    D->>M: Call(request, stream writer)
    loop Each item
        M->>D: WriteAsync(item)
        D->>D: Serialize the item (sealed by the payload filter, if any)
        D->>S: rpc.item notification
        S->>S: Write one data: event and flush
    end
    M-->>D: Response
    D-->>H: Final response
    H->>S: WriteResponseAsync: stop the keep-alive, write the last event
```

- **Writes are serialized.** `WriteAsync` may be called from several threads; the dispatcher writes one item at a time,
  in one order, and each completes once the event is flushed. A slow reader therefore slows the method down.
- **Keep-alive.** When nothing has been written for `JsonRpcHttpOptions.StreamKeepAliveInterval`, the sink writes an
  SSE comment, so that proxies do not close an idle connection.
- **An error after the stream has started** is sent as a final `error` response in the stream, because the status `200`
  has already been written. `JsonRpcHttpOptions.StatusCodeSelector` does not apply.
- **Writing after the method has returned** throws `InvalidOperationException`.

## Client

`JsonRpcConnector.InvokeStreamingAsync` needs a transport that implements `IJsonRpcStreamingTransport`, as
`HttpTransport` and `InProcessTransport` do. `HttpTransport` reads the answer as it arrives instead of buffering it.

```mermaid
sequenceDiagram
    participant App as Caller
    participant Con as JsonRpcConnector
    participant Tr as HttpTransport
    participant Srv as Server

    App->>Con: InvokeStreamingAsync(method, params, onItem)
    Con->>Con: Assign the id, start the timeout<br/>Interceptors.OnRequestAsync
    Con->>Tr: SendStreamingAsync(request, onNotification)
    Tr->>Srv: POST, read from the headers on
    alt Answered with text/event-stream
        loop Until the final response
            Srv-->>Tr: data: event
            Tr->>Tr: Check the event and stream limits, reset the idle timer
            Tr->>Con: onNotification(rpc.item)
            Con->>App: onItem(item), awaited before the next event
        end
        Srv-->>Tr: data: final response
    else Answered with JSON
        Srv-->>Tr: application/json (a call with no items)
    end
    Tr-->>Con: JsonRpcResponse
    Con->>Con: Interceptors.OnResponseAsync, check the id
    Con-->>App: Typed result, or the error as an exception
```

- **Items arrive one at a time.** The next event is read only after `onItem` has completed.
- **Limits.** `HttpTransport.MaxStreamEventSize`, `MaxStreamSize` and `StreamIdleTimeout` bound one event, the whole
  stream and the time without any data; a JSON answer to a streamed call is held to the same limits.
  `HttpClient.Timeout` stops applying once the headers arrive, so `JsonRpcClientOptions.Timeout` is what limits the
  whole call.
- **Notifications other than `rpc.item`** are skipped. A request from the server in the stream is refused.

## Cancellation and failures

There is no second channel to send a cancellation on: closing the HTTP request is the cancellation, in either direction.

| What happens | Effect |
|--------------|--------|
| The caller cancels, a client limit is reached, or `onItem` throws | The client aborts the HTTP request and throws. The server sees the request aborted and cancels `stream.CancellationToken`. |
| The method throws | The items already written stay written; the final response is an `error`. |
| Writing to the caller fails on the server | The method is cancelled and no final response is written, because nobody is left to read it. |
| The stream ends without a final response | The client throws. |

## Encrypted streams

With `PayloadConnector.InvokeStreamingAsync`, each item travels in the format of the request, sealed with its codec
and key. An encrypted item has no frame of its own; it is bound to its request and to its place in the stream instead.

```mermaid
sequenceDiagram
    participant PC as PayloadConnector
    participant PF as PayloadFilter

    PC->>PC: WrapRequest, then a stream opener<br/>with the digest of the request it sent
    PC->>PF: Encrypted request
    PF->>PF: OpenRequest, then a stream sealer<br/>with the digest of the request it received
    loop Item n = 0, 1, 2 …
        PF->>PC: Item sealed with direction, digest, n and method
        PC->>PC: OpenItem expects exactly n
    end
    PF->>PC: Result sealed with direction, digest, item count and method
    PC->>PC: OpenResult checks the count
```

- **The request digest** is a hash of the encrypted request exactly as sent. Both sides compute it; it is never on the
  wire. It keeps items from one call from being moved into another.
- **Each item's HMAC covers its sequence number**, so an item that is dropped, repeated or reordered fails to open.
- **The final result is bound to the number of items**, and to a direction of its own, so a stream cut short, or ended
  with the result of an ordinary call, fails to open.
- **Which binding the result takes depends on how the call arrived.** A call made through the streaming path is
  answered with a stream result even when its method does not stream, with a count of 0. This is why `HttpTransport`
  never sends `text/event-stream` on an ordinary call.
- **Not covered.** Plain and encoded streams have no HMAC. An `error` response is not authenticated. The same encrypted
  request sent to the server twice gives two streams that can be joined, unless replay protection refuses the second.
  See [security.md](security.md).

## When a call is not streamed

| Case | Answer |
|------|--------|
| A method that does not stream, called with a stream | The ordinary JSON response; the client reads it as a call with no items |
| A streaming method, called without a stream | The method does not run: `-32600` with `data.reason` `streaming-required` |
| A streaming method inside a batch | That call does not run: `-32600` with `data.reason` `streaming-not-allowed-in-batch`; the others run |
| A streaming method called as a notification | The method does not run, and nothing is answered |
