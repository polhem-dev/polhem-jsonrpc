using System.IO.Compression;

namespace Polhem.JsonRpc.Payload;

/// <summary>
/// Compresses payload bodies with gzip, and refuses to decompress beyond a size limit.
/// </summary>
/// <remarks>
/// The limit guards against a small body that expands without bound. It applies to each body. A server also bounds what
/// one message decompresses in total, the call alone or all the calls of a batch, with
/// <see cref="PayloadOptions.MaxDecompressedBytesPerMessage"/>; a compressed body stops at whichever of the two it
/// reaches first. A body sent uncompressed is returned as it is, whatever either limit says.
/// An encoded body is decompressed without a key, so a deployment that cares requires encrypted calls
/// (<c>IPayloadServerPolicy.GetMinimumFormat</c>).
/// <para>
/// A body shorter than <see cref="MinBytesToCompress"/> is written uncompressed, because gzip costs more than it saves on
/// it. A reader tells the two apart by the gzip header (<c>1F 8B</c>) alone: a body that starts with it is decompressed,
/// under this compressor's limit and the message's budget where one is drawn on, and any other is read as it is. A body that starts with the header is therefore always written
/// compressed, whatever its length. A body written by the built-in JSON codec, or by MessagePack, never starts with
/// those bytes; a custom codec may (ADR-002, decision 2, amended for 1.3.0).
/// </para>
/// <para>
/// A reader before 1.1.0 cannot read an uncompressed body. A writer that still talks to one sets
/// <see cref="MinBytesToCompress"/> to 0, which compresses every body.
/// </para>
/// </remarks>
public sealed class GzipPayloadCompressor : IPayloadCompressor
{
    /// <summary>The default limit on the decompressed size: 50 MiB.</summary>
    public const long DefaultMaxDecompressedBytes = 50L * 1024 * 1024;

    /// <summary>The default length from which a body is compressed: 256 bytes.</summary>
    public const int DefaultMinBytesToCompress = 256;

    /// <summary>Initializes a new instance with the default size limit and threshold.</summary>
    public GzipPayloadCompressor() : this(DefaultMaxDecompressedBytes) { }

    /// <summary>Initializes a new instance with the default threshold.</summary>
    /// <param name="maxDecompressedBytes">The largest decompressed size accepted, in bytes.</param>
    public GzipPayloadCompressor(long maxDecompressedBytes) : this(maxDecompressedBytes, DefaultMinBytesToCompress) { }

    /// <summary>Initializes a new instance.</summary>
    /// <param name="maxDecompressedBytes">The largest decompressed size accepted, in bytes.</param>
    /// <param name="minBytesToCompress">
    /// The length from which a body is compressed, in bytes; 0 compresses every body.
    /// </param>
    public GzipPayloadCompressor(long maxDecompressedBytes, int minBytesToCompress)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDecompressedBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(minBytesToCompress);
        MaxDecompressedBytes = maxDecompressedBytes;
        MinBytesToCompress = minBytesToCompress;
    }

    /// <summary>Gets the largest decompressed size accepted, in bytes.</summary>
    public long MaxDecompressedBytes { get; }

    /// <summary>Gets the length from which a body is compressed, in bytes.</summary>
    /// <remarks>A shorter body is written as it is, unless it starts with the gzip header.</remarks>
    public int MinBytesToCompress { get; }

    /// <inheritdoc/>
    public string Name => "gzip";

    // The two bytes every gzip member starts with (RFC 1952).
    private static ReadOnlySpan<byte> GzipHeader => [0x1F, 0x8B];

    /// <inheritdoc/>
    public byte[] Compress(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        // IMPORTANT: a body left uncompressed must not start with the gzip header, or a reader would decompress it.
        if (bytes.Length < MinBytesToCompress && !bytes.AsSpan().StartsWith(GzipHeader)) { return bytes; }

        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(bytes);
        }
        return output.ToArray();
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidDataException">The data is not gzip, or decompresses beyond the size limit.</exception>
    public byte[] Decompress(byte[] bytes) => Decompress(bytes, MaxDecompressedBytes);

    /// <inheritdoc/>
    /// <exception cref="InvalidDataException">
    /// The data is not gzip, or decompresses beyond the smaller of <paramref name="maxDecompressedBytes"/> and
    /// <see cref="MaxDecompressedBytes"/>.
    /// </exception>
    public byte[] Decompress(byte[] bytes, long maxDecompressedBytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        long limit = Math.Min(maxDecompressedBytes, MaxDecompressedBytes);
        if (!bytes.AsSpan().StartsWith(GzipHeader)) { return bytes; }

        using var input = new MemoryStream(bytes);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        long total = 0;
        int count;
        while ((count = gzip.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += count;
            if (total > limit)
            {
                throw new InvalidDataException($"The decompressed payload exceeds the limit of {limit} bytes.");
            }
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
