# How a call is processed

**English** | [繁體中文](request-flow.zh-TW.md)

What happens to one ordinary call, from the caller's `InvokeAsync` to the value it gets back, over HTTP. Streamed calls
build on this path and are described in [streaming.md](streaming.md). The reasons behind each step are in the design
records linked from each section; settings and their defaults are documented on the options that hold them.

## Overview

A call passes three layers. The client (`Polhem.JsonRpc.Client`) builds the request and reads the response; the HTTP
endpoint (`Polhem.JsonRpc.AspNetCore`) receives and answers the HTTP request; the dispatcher (`Polhem.JsonRpc.Server`)
finds the method, runs the filters and calls the method.

The payload packages are optional. They hook in at one point on each side and carry `params` and `result` in an
envelope. Without them, both sides exchange ordinary JSON.

```mermaid
sequenceDiagram
    participant App as Caller
    participant Cli as Client<br/>(connector + transport)
    participant H as HTTP endpoint
    participant D as Dispatcher
    participant Obj as Target object

    App->>Cli: InvokeAsync(method, params)
    Cli->>H: HTTP POST (JSON-RPC request)
    H->>D: DispatchMessageAsync
    D->>Obj: Call ProgId.Action
    Obj-->>D: Return value
    D-->>H: JSON-RPC response
    H-->>Cli: HTTP 200 or 204
    Cli-->>App: Result or exception
```

The transport is replaceable. `InProcessTransport` hands the request straight to the dispatcher in the same process,
so the HTTP endpoint drops out and the rest of the path is the same.

## Client

`JsonRpcConnector` owns the JSON-RPC side of a call: it assigns the `id`, applies the timeout, runs the interceptors,
checks that the response answers this request, and turns an `error` into an exception. `HttpTransport` only sends the
bytes and reads the answer.

With the payload packages, the caller uses `PayloadConnector` instead. It wraps `JsonRpcConnector`: it seals the
parameters into an envelope before the call and opens the result after it.

```mermaid
sequenceDiagram
    participant App as Caller
    participant PC as PayloadConnector<br/>(optional)
    participant Con as JsonRpcConnector
    participant Tr as HttpTransport

    App->>PC: InvokeAsync(method, params, format)
    PC->>PC: WrapRequest into an envelope
    PC->>Con: InvokeAsync(method, envelope)
    Con->>Con: Assign the id and start the timeout<br/>Interceptors.OnRequestAsync
    Con->>Tr: SendAsync(request)
    Tr->>Tr: Serialize and POST<br/>Accept: application/json
    Tr-->>Con: JsonRpcResponse
    Con->>Con: Interceptors.OnResponseAsync<br/>Check the id, throw on an error
    Con-->>PC: result as a JsonElement
    PC->>PC: UnwrapResult
    PC-->>App: Typed result
```

- A response must carry the request's `id` or a null `id`. A server answers a request it could not read with a null
  `id`; the `id` of another request is refused.
- An `error` becomes the exception that `JsonRpcClientOptions.ErrorMapper` returns, or a `JsonRpcErrorException`.
- `HttpTransport` names `application/json` on an ordinary call and never `text/event-stream`. A server that sees
  `text/event-stream` treats the caller as one that reads a stream ([streaming.md](streaming.md)).
- A batch (`JsonRpcConnector.CreateBatch`) goes through `SendBatchAsync`: one POST, one JSON array back.

## Server

`JsonRpcHttpHandler` deals with HTTP only. It checks the content type and the body size, collects the headers and the
remote address for the dispatcher, and picks the status code. `JsonRpcDispatcher` handles each request of the message
in turn: it resolves the method and creates the object, runs the filter pipeline, and releases the object. A failure
becomes the error response of that one request; it does not end the batch or the HTTP request.

```mermaid
sequenceDiagram
    participant Tr as HttpTransport
    participant H as JsonRpcHttpHandler
    participant D as JsonRpcDispatcher
    participant F as Filters
    participant Obj as Target object

    Tr->>H: POST
    H->>H: Wrong content type → 415<br/>Body too large → 413
    H->>D: DispatchMessageAsync(body, transport info)
    loop Each request of the message
        D->>Obj: ObjectFactory.CreateObject
        D->>D: Find the action (none → -32601)
        D->>F: Run the filters in order
        F->>Obj: Bind the parameter and call the action
        Obj-->>F: Return value
        F-->>D: context.Result
        D->>Obj: ObjectFactory.ReleaseObjectAsync
    end
    D-->>H: Responses (none for a notification)
    H-->>Tr: 200 with JSON, or 204 when nothing is answered
```

- **Finding the method.** The name is split into `ProgId.Action`. `IJsonRpcObjectFactory` creates the object for the
  ProgId, and the action is looked up among the methods that `IJsonRpcMethodPolicy` admits. A method the policy refuses
  is answered like one that does not exist. The rules are in the README's
  [How a method is found](../README.md#how-a-method-is-found).
- **Filters run after the method is found**, so a filter placed before the payload filter, such as an access check,
  decides before anything is decrypted ([ADR-001](../maintainers/adr/adr-001-package-split-and-design.md),
  decision 2).
- **The object is released whether the call succeeded or failed.** A call that succeeded but whose release failed is
  answered with the release's error.
- **Status codes.** A single request is answered with `200` unless `JsonRpcHttpOptions.StatusCodeSelector` picks
  another; a batch always with `200`.

## The payload envelope

Sealing and opening do not touch the network, so they are drawn as a pipeline. Requests and results go through the
same steps; opening runs them in reverse. The client seals the request and opens the result (`PayloadConnector`); the
server opens the request and seals the result (`PayloadFilter`, inside the filter pipeline above).

```mermaid
flowchart LR
    subgraph Seal
        A["Value"] --> B["Codec serializes"] --> C["gzip"] --> D["Frame<br/>version, time, sequence"] --> E["AES-CBC + HMAC"] --> F["Envelope<br/>format, value, type, codec"]
    end
    subgraph Open
        G["Envelope"] --> H["Check HMAC, decrypt"] --> I["Remove frame<br/>check time and sequence"] --> J["gunzip<br/>within the budget"] --> K["Decode as the expected type"]
    end
```

- **`format` decides how far the pipeline goes.** Plain (`0`) carries the value as ordinary JSON. Encoded (`1`)
  serializes and compresses, and adds the frame when frames are required. Encrypted (`2`) runs every step.
- **Small bodies are not compressed.** `GzipPayloadCompressor` leaves a body below its threshold uncompressed; a reader
  decompresses only a body that starts with the gzip header.
- **The HMAC is bound to the call.** It covers the direction (parameters or result) and the JSON-RPC `method`, so an
  encrypted payload cannot be moved to another method or sent back the other way
  ([ADR-003](../maintainers/adr/adr-003-bind-method-into-payload-hmac.md)).
- **A result answers in the format of its request**, so a client that sent an encrypted call accepts nothing less.
- **On the server, the application decides.** `IPayloadServerPolicy` supplies the key, the lowest format a method
  accepts, whether a method refuses a repeated sequence number, and the type the parameters decode into. Where the
  key comes from is outside these packages.

The byte layout, for clients in other languages, is in
[ADR-002](../maintainers/adr/adr-002-payload-packages.md); what the packages protect against is in
[security.md](security.md).
