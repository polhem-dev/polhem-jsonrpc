# ADR-002: Optional payload packages for encoding, encryption and replay protection

## Status

**Accepted (2026-10-03)**

Amends decision 5 of [ADR-001](adr-001-package-split-and-design.md): compression and encryption are still not part of
the four core packages, but they are offered as two optional packages.

## Context

ADR-001 left compression, encryption and replay protection to the application, to be written as server filters and
client interceptors. The Polhem framework did exactly that when it moved onto these packages: it wraps every `params`
and `result` in its own payload envelope, and the code that reads and writes that envelope sits in Polhem.

That code is not specific to Polhem. The envelope, its compression and encryption, and the frame that guards against
replay are a protocol of their own, and an application that wants an encrypted JSON-RPC API needs all of it. Two
clients already speak it: the Polhem framework's .NET client and the TypeScript client `polhem-connector-js`. Writing it
again for each application, from the specification of the bytes, is the error-prone part.

> Corrected (2026-10-03): `polhem-connector-js` speaks the envelope, gzip and the encryption, but not the frame, and
> reads only the `json` codec. A server that sets `RequireFrame` cannot serve it until it writes frames.

What is specific to Polhem is the policy around it: where the session key comes from, which methods must be encrypted,
which methods reject a repeated sequence number, which types a `type` member may name, and MessagePack with Polhem's own
formatters as the default codec.

The payload code is extracted as it is, not designed anew. Polhem's wire format is the specification, and the extraction
must leave it byte for byte unchanged.

## Decision

### 1. Two packages

| Package | Contents | References |
|---------|----------|------------|
| `Polhem.JsonRpc.Payload` | The envelope and its JSON reading and writing; the frame; the codec, compressor and encryptor interfaces and their built-in implementations; the wrap and unwrap API; `PayloadOptions` | `Polhem.JsonRpc` |
| `Polhem.JsonRpc.Payload.Server` | The server filter, the hand-over of the decoded value to the parameter binder, the replay window and its store | `Polhem.JsonRpc.Payload`, `Polhem.JsonRpc.Server` |

The split follows the core packages. A mobile client references `Polhem.JsonRpc.Payload` only and is not handed the
reflection-based dispatcher of `Polhem.JsonRpc.Server`. `Polhem.JsonRpc.Payload` is marked `IsAotCompatible` and is
covered by `tests/Polhem.JsonRpc.AotSmoke`; `Polhem.JsonRpc.Payload.Server` makes no AOT claim, as `.Server` makes none
(ADR-001 decision 7).

Neither package is needed for plain JSON-RPC. The core packages do not reference them.

### 2. The wire format is Polhem's, unchanged

- **The envelope** is a JSON object with `format`, `value`, `type` and `codec`. `format` is a number: 0 for plain, 1 for
  encoded, 2 for encrypted. A plain `value` is ordinary JSON. An encoded or encrypted `value` is a Base64 string of the
  body bytes, and `type` names the type the body decodes into. `codec` names the codec of the body and is left out when
  blank, so that a payload on the default codec is written exactly as before codecs could be negotiated.
- **Encoding** runs serialize, compress, frame, encrypt, in that order; decoding runs the reverse. No step is skipped or
  reordered.
- **The frame** is 17 bytes put in front of the encoded body: a version byte (1), the timestamp in Unix milliseconds and
  a sequence number, both as big-endian 64-bit integers. It is put in front before encryption, so the HMAC covers it,
  and it never appears in the JSON, where it could be rewritten.
- **Encryption** is AES-256-CBC with PKCS#7 padding and HMAC-SHA256 (encrypt-then-MAC). The 64-byte key is the AES key
  followed by the HMAC key. The ciphertext is laid out as the IV length (32-bit little-endian), a random 16-byte IV, the
  ciphertext length (32-bit little-endian), the ciphertext, and the HMAC of everything before it. The HMAC is compared in
  constant time before anything is decrypted.
  Amended by [ADR-003](adr-003-bind-method-into-payload-hmac.md) for 1.1.0: the HMAC also covers the direction and the
  JSON-RPC method of the call, which the payload does not carry; and a result answers in the format of its request, a
  null result sealed with an empty `type` and an empty body (decision 6).
- **Compression** is gzip, with a limit on the decompressed size, because a small compressed body can expand without
  bound.

> Amended for 1.1.0 (2026-10-03): a reader takes a body that does not start with the gzip header (`1F 8B`) as
> uncompressed. A body written by the built-in JSON codec, or by MessagePack, never starts with those bytes; a custom
> codec may, so a writer that leaves a body uncompressed must still compress one that starts with them. Compressing a
> small body costs more than it saves, so writers will leave small bodies uncompressed, but only in a later version,
> once every reader (this package, the Polhem framework, polhem-connector-js) accepts them
> (`PayloadProcessorTests.OpenRequest_UncompressedEncodedBody_Opens`); until then every writer still compresses, as
> `PayloadWireVectorTests.Wrap_Encoded_WritesPolhemEnvelopeAndBody` pins.

> Amended for 1.1.0 (2026-10-04): a server also bounds what one message decompresses in total, the call alone or all
> the calls of a batch (`PayloadOptions.MaxDecompressedBytesPerMessage`, 50 MiB by default), because an encoded body is
> decompressed before any key is asked for, and a batch could otherwise multiply the per-body limit. The calls draw on
> the budget in order; a body that fails to decompress uses up the rest of it
> (`PayloadServerTests.Batch_DecompressionThrowsOtherException_ExhaustsTheBudget`). Neither limit raises the other. A
> body sent uncompressed is not refused by either, but its length is taken from the budget. This is a server setting, not part of the wire format: the bytes are unchanged.

> Amended for 1.3.0 (2026-11-28): writers now leave small bodies uncompressed, as the amendment of 2026-10-03
> announced. `GzipPayloadCompressor` compresses a body only when it is at least `MinBytesToCompress` long, 256 bytes by
> default, or when it starts with the gzip header whatever its length; a threshold of 0 compresses every body, as
> before. No reader changes: every reader since 1.1.0 already takes a body without the header as uncompressed.
>
> - **Why 256 bytes.** Measured on .NET 10 with JSON shaped like the framework's requests and results, gzip at
>   `CompressionLevel.Fastest`, the level already in use, makes a 64-byte body 7 bytes larger and saves 12% of a
>   256-byte one, while each body costs about 2 to 3 µs and 5 to 6 KB of allocation to compress and decompress. From
>   1 KB it saves 40% or more. A faster level would not help: what a small body pays is the fixed cost of the gzip stream,
>   not the work of compressing.
> - **The reader decides by the header and nothing else.** A body that starts with `1F 8B` is decompressed, under the
>   per-body limit and the message's budget where one is drawn on; any other is passed to the codec as it is. The reader does not try to decompress a body without the header,
>   and does not fall back to reading a body with it as uncompressed when decompression fails. The writer is what keeps
>   this unambiguous: it never sends a body that starts with the header uncompressed. The built-in JSON codec and
>   MessagePack never produce such a body; a custom codec might, and the compressor then compresses it regardless of
>   the threshold.
> - **No marker of its own.** A leading byte saying "raw" or "gzip", or a flag in the envelope or the frame, was
>   considered and rejected. The gzip header already is such a marker, every reader already acts on it, and a new one
>   would be a format no existing reader understands: an old reader would hand the marker byte to the codec and fail.
>   An envelope or frame flag would also need a version negotiation the protocol does not have. This is also why the
>   streaming design (ADR-005) added no "uncompressed" flag for small items: none was needed, and small stream items now
>   skip compression like any other body, though each encrypted item still pays for its IV, padding, HMAC and Base64.
> - **An encoded body has no integrity.** Anyone on the path can add or remove the gzip header of an encoded body, or
>   replace the body. That gains nothing: a body with the header is decompressed under the per-body limit and,
>   where one is drawn on, the message's budget, whatever its length, so a short gzip bomb is stopped as before
>   (`PayloadPrimitiveTests.GzipDecompress_ShortGzipBombUnderThreshold_StopsAtLimit`,
>   `PayloadProcessorTests.OpenRequest_TamperedEncodedBodyWithGzipHeader_StopsAtBudget`); a body without it is not
>   decompressed at all, and its length is still taken from the budget, which never refuses it. Only compressed bodies
>   can exhaust a budget, so a stream or batch of short uncompressed bodies is bounded by the transport's own limits
>   (`PayloadStreamingTests.InvokeStreamingAsync_UncompressedItemsPastBudget_Open`). A deployment that needs integrity requires
>   encrypted calls, whose HMAC covers the body after compression, header included.
> - **Compatibility.** A reader from 1.0.0 cannot read a body without the header, and neither can the Polhem framework
>   up to 1.2.x, which reads with 1.0.0 (1.2.x) or its own gzip code (1.0.x and 1.1.x). Encrypted payloads from those
>   versions are already unreadable since ADR-003, but an encoded one is not: a short encoded result from a new writer
>   fails there. A deployment that still has such a reader sets the threshold to 0 on its writers, for instance
>   `PayloadOptions.Compressor = new GzipPayloadCompressor(GzipPayloadCompressor.DefaultMaxDecompressedBytes, 0)`; the
>   Polhem framework keeps a `GzipPayloadCompressor` already set when it applies its settings. Writers in polhem-connector-js may adopt the same threshold; they do not have to, since readers accept both.
> - **Vectors.** For polhem-connector-js to reproduce: the encoded envelope
>   `{"format":1,"value":"eyJjbGllbnROYW1lIjoidmVjdG9yIiwidHJhY2VJZCI6InQtMSIsInBhcmFtZXRlcnMiOltdfQ==","type":"Polhem.Api.Core.Messages.System.PingRequest, Polhem.Api.Core","codec":"json"}`,
>   whose body is the 55-byte JSON of the ping left uncompressed, is what a writer with the default threshold produces
>   and what a reader opens (`PayloadWireVectorTests.Wrap_EncodedShortBody_WritesUncompressedVector`,
>   `Unwrap_UncompressedEncodedVector_Opens`). A 256-byte body is written compressed and a 255-byte one is not
>   (`PayloadPrimitiveTests.GzipCompress_AroundDefaultThreshold_CompressesFromIt`), and a shorter body that starts with
>   `1F 8B` is written compressed (`GzipCompress_ShortBodyStartingWithGzipHeader_IsCompressed`). The writer vector the
>   amendment of 2026-10-03 named, `Wrap_Encoded_WritesPolhemEnvelopeAndBody`, now pins the gzip body with a threshold
>   of 0, as `Wrap_EncodedCompressingEveryBody_WritesPolhemEnvelopeAndGzipBody`.

Each of these is pinned by vectors that the Polhem implementation produced before the extraction
(`tests/Polhem.JsonRpc.UnitTests/Payload/PayloadWireVectorTests.cs`); a vector that has to change means the wire changed.

> Corrected (2026-10-03): the vectors pin what a reader accepts, because each is decoded from Polhem's bytes. What a
> writer produces is not compared with them, so a writer that drifts, a JSON codec writing other member names for
> instance, still passes them. Since then, two writer vectors take apart what this package writes with code of their
> own and compare its JSON body with the body inside Polhem's vector; the compressed and encrypted bytes themselves
> cannot be compared, because gzip output may vary and the IV is random.
>
> Corrected (2026-10-05): the vectors do not pin the order of the checks. That the HMAC is compared over all 32 bytes
> before anything is decrypted is held by `PayloadPrimitiveTests.AesCbcHmac_TamperedTagEnd_FailsAuthentication` and
> `PayloadPrimitiveTests.AesCbcHmac_TamperedLastBlock_RefusedByHmacFirst`. For other client implementations: the
> built-in `MemoryPayloadReplayStore` accepts a sequence number that is not negative, that it has not seen in the
> scope, and that is at most 1,000,000 ahead of the highest it has seen there and fewer than 64 behind it
> (`ReplayWindow`); the first number of a scope is accepted as it is. Another `IPayloadReplayStore` may differ. A client should count up from 1 and never reuse a number within a scope.
>
> Corrected (2026-10-05): not every vector comes from Polhem. The two vectors bound to a method and a
> direction (`PayloadWireVectorTests.AesCbcHmacDecrypt_BoundVector_OpensWithItsBindingOnly`, ADR-003) were produced by
> this package for 1.1.0, then checked with an HMAC computed apart from it and decrypted by polhem-connector-js. They
> are not regenerated either.
>
> Amended (2026-12-02): the vectors added for 1.3.0 were produced by this package as well. The encrypted item and
> result vectors of [ADR-005](adr-005-streaming-responses.md), decision 7
> (`PayloadWireVectorTests.AesCbcHmacDecrypt_StreamVector_OpensWithItsBindingOnly`), are opened with a binding the test
> lays out byte by byte instead of with the package's binding code. The uncompressed encoded envelope of the 1.3.0
> amendment above (`UncompressedEncodedVector`) carries the JSON inside Polhem's encoded vector, uncompressed, in
> Base64, so it can be read as it is. These are not regenerated either.

### 3. The client wraps and unwraps; there is no interceptor

The format of a call (plain, encoded or encrypted), its codec, its key and its sequence number are chosen per call.
`IJsonRpcClientInterceptor` receives a request with no per-call state, so an interceptor cannot know them without a new
extension point in `Polhem.JsonRpc.Client`.

Instead the package offers a wrap and unwrap API: the caller turns its value into the `params` element before
`JsonRpcConnector.InvokeAsync` and turns the `result` element back into a value after it, passing the per-call choices
explicitly. This is the place the Polhem client already does it. `Polhem.JsonRpc.Client` does not change, and does not
reference the payload package.

A ready-made connector that does both can be added later on top of the same API without changing the core.

> Amended (2026-10-05): [ADR-004](adr-004-payload-client-package.md) adds that connector, `PayloadConnector`, in a
> third package, `Polhem.JsonRpc.Payload.Client`. The wrap and unwrap API stays, and the core is unchanged.

### 4. The server does it in a filter, and the application supplies the policy

The payload filter runs after the method policy and any access filter the application places before it (ADR-001
decision 2, step 5), so a body is only decrypted for a call that is allowed to happen. It reads the envelope, decrypts,
removes and checks the frame, decodes the body, and leaves the decoded value in the request items for the parameter
binder. After the call it writes the result back in the format and codec the request used.

What the filter cannot decide is asked of the application through interfaces:

- **the key** of the call, and the scope a sequence number is unique in (Polhem: the access token and its session key);
- **whether the method rejects a repeated sequence number** (Polhem: `ApiReplayProtection.UniqueSequence`);
  amended for 1.1.0: where sequence numbers are checked (frames required, and a scope for the caller), such a method
  refuses plain and encoded calls, because only an encrypted frame is covered by the HMAC and so only it can prove its
  sequence number new (`PayloadServerTests.Call_UniqueSequenceRequiredButNotEncrypted_IsRefused`). Without frames or a
  scope nothing is checked for any format, so nothing is refused, as in 1.0
  (`PayloadServerTests.Call_UniqueSequenceWithoutFramesOrScope_IsAccepted`);
- **the type to decode into.** The server decides it, from what the method takes; the `type` member of a request is only
  checked against it. A type is never loaded from a name the client sent.

The package exposes how it reads `format`, so an access filter that runs before it can apply its own rules (Polhem: a
method that requires encryption rejects a plain call) without parsing the envelope again.

> Amended (2026-10-03): the policy can also answer this itself. `IPayloadServerPolicy.GetMinimumFormat` names the
> lowest format a method accepts, and the filter refuses a lower one before it asks for a key. Its default accepts every
> format, so an application with its own access filter is unaffected. Only `Encrypted` binds a caller to the frame: a
> plain call carries none, and anybody can write the frame of an encoded one.

### 5. The `type` member goes through an allow-list the application owns

Resolving a type from a name received over the network is the classic deserialization gadget, so the package resolves
names only through an interface the application implements, and its built-in implementation resolves only the types
registered with it by name. An allow-list screens the whole assembly-qualified name, generic arguments included, not
the part before the first comma.

A name is resolved only where nothing else decides the type: a client that unwraps a result without saying what it
expects. Where the reader has decided the type itself, the server from the method's parameter (decision 4) and a client
through `Unwrap<T>`, the name is only compared with that type's name, and the built-in implementation accepts the name
of any type without registration. The methods the server exposes are then the allow-list, and an application does not
register its contract types a second time. Comparing a name never loads a type, so this stays safe under trimming and
Native AOT.

Polhem implements the interface with its existing allow-list and assembly-qualified names, so the names on the wire do
not change.

### 6. The package carries its own AES-CBC-HMAC

The encryption is part of the wire format, and the package is where that format is defined, so the package carries its
own implementation of it. It does not reference Polhem; Polhem keeps the implementation it uses for its own settings
files. Polhem's test suite encrypts with each implementation and decrypts with the other, so a change that makes them
disagree turns its build red.

### 7. Configuration is an options instance

`PayloadOptions` holds the codecs and the default codec, the compressor, the encryptor, whether a frame is required,
the timestamp tolerance, and whether the unencrypted encryptor may be used (off by default; meant for development). On
the server it is passed to `JsonRpcServerOptions.UsePayload`, which adds the filter and the parameter binder:
`Polhem.JsonRpc.Server` depends on nothing but .NET, so the package does not register itself in a service collection.
On the client the caller holds an instance.

- **The default codec is a setting.** The package defaults to JSON. Polhem sets MessagePack, its compatibility constant
  for every client that predates codec negotiation.
- **Codec names** are lower-case letters, digits and hyphens, at most 32 characters. A built-in codec cannot be
  replaced by registering another under its name.
- **Whether a frame is required** is a deployment setting, never read from a request: a request able to declare "I carry
  no frame" would be a downgrade attack.

## Consequences

- An application can encrypt its JSON-RPC payloads with two package references and an implementation of the key
  interface, and talk to clients that already speak the format.
- The format is now defined in this repository. A change to it reaches the Polhem framework and `polhem-connector-js`,
  and is a breaking change of the protocol, not only of the package.
- With encryption on, `params` and `result` are no longer ordinary JSON-RPC parameters. A client in another language has
  to implement the envelope, the frame and the encryption described in decision 2.
- Polhem removes its own copy of this code and its static configuration (`ApiServiceOptions`) in its release 1.2.0; that
  decision and the migration of its hosts are recorded in Polhem's ADR-049.
- Two implementations of AES-CBC-HMAC exist, one here and one in Polhem. Only the cross test in Polhem keeps them in
  agreement.

## Alternatives considered

- **One package.** Rejected: a client would reference the reflection-based dispatcher.
- **A separate client package (`Polhem.JsonRpc.Payload.Client`).** Not needed while the client half is the wrap and
  unwrap API, which has no dependency beyond `Polhem.JsonRpc`.
- **An interceptor on the client.** Rejected for decision 3: it needs per-call state the core client does not carry,
  and adding it would change `Polhem.JsonRpc.Client` before 1.0.
- **Interfaces only, no built-in encryption.** Rejected: every application would write its own cryptography, which is
  what an optional package is meant to spare it.
- **Keep the payload code in Polhem.** No new packages. Rejected: an application that wants an encrypted API without
  Polhem would have to reimplement a format two clients already speak.
