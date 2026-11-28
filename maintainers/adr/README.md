# Architecture decision records (ADR)

← Back to the [maintainer documents](../README.md)

An ADR records **the context and the reasons at the time a decision was made**. It is not rewritten as the
implementation evolves: when a decision is overturned, it is marked "Superseded" and points to the new ADR.

| # | Decision | Status |
|---|----------|--------|
| [001](adr-001-package-split-and-design.md) | Package split and core design of Polhem.JsonRpc | ✅ Accepted |
| [002](adr-002-payload-packages.md) | Optional payload packages for encoding, encryption and replay protection | ✅ Accepted |
| [003](adr-003-bind-method-into-payload-hmac.md) | Bind the method and the direction into the payload HMAC | ✅ Accepted |
| [004](adr-004-payload-client-package.md) | A client package that seals and opens every call | ✅ Accepted |
| [005](adr-005-streaming-responses.md) | Streamed responses: notifications before the final response | 📝 Proposed |
