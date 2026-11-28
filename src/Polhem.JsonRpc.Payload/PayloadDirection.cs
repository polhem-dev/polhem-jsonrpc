namespace Polhem.JsonRpc.Payload;

/// <summary>
/// Which way an encrypted payload travels. It is part of what the HMAC binds, so a response cannot be sent back as a
/// request.
/// </summary>
internal enum PayloadDirection
{
    /// <summary>The parameters of a call, from the client to the server.</summary>
    Request = 1,

    /// <summary>The result of a call, from the server to the client.</summary>
    Response = 2,

    /// <summary>An item of a streamed call, from the server to the client (ADR-005, decision 7).</summary>
    StreamItem = 3,

    /// <summary>The result that ends a streamed call, from the server to the client (ADR-005, decision 7).</summary>
    StreamResult = 4,
}
