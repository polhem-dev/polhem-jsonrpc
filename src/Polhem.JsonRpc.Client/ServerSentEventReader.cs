using System.Buffers;

namespace Polhem.JsonRpc.Client;

/// <summary>
/// Reads the <c>data</c> of server-sent events from a stream, within a limit on the size of one event and on the bytes
/// of the whole stream.
/// </summary>
/// <remarks>
/// It follows the parsing rules of the SSE specification that matter for data: lines end with CRLF, LF or CR; a line
/// that starts with a colon is a comment; one space after the colon of a field is dropped; several <c>data</c> lines
/// of one event are joined with a line feed; an event with no data is not dispatched; and an event the stream ends in
/// the middle of is dropped. The fields <c>event</c>, <c>id</c> and <c>retry</c> are ignored (ADR-005, decision 2).
/// </remarks>
internal sealed class ServerSentEventReader
{
    private const int ChunkSize = 16 * 1024;

    // A line may be longer than the event it adds to by the field name that a kept line starts with.
    private static readonly int s_dataFieldLength = "data: "u8.Length;

    private readonly Stream _stream;
    private readonly int _maxEventSize;
    private readonly long? _maxStreamSize;
    private readonly Action? _onData;
    private readonly byte[] _chunk = new byte[ChunkSize];
    private readonly ArrayBufferWriter<byte> _line = new();
    private readonly ArrayBufferWriter<byte> _data = new();
    private int _position;
    private int _end;
    private long _total;
    // The bytes of a byte order mark matched at the start of the stream so far, or -1 once the start is behind.
    private int _byteOrderMarkRead;
    private bool _skipLineFeed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ServerSentEventReader"/> class.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="maxEventSize">The largest event in bytes. A line may be longer by the length of <c>data: </c>.</param>
    /// <param name="maxStreamSize">The most bytes the whole stream may hold, or <c>null</c> for no limit.</param>
    /// <param name="onData">Called whenever bytes arrive, comments included.</param>
    public ServerSentEventReader(Stream stream, int maxEventSize, long? maxStreamSize, Action? onData = null)
    {
        _stream = stream;
        _maxEventSize = maxEventSize;
        _maxStreamSize = maxStreamSize;
        _onData = onData;
    }

    /// <summary>
    /// Reads the next event.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The data of the event, or <c>null</c> when the stream has ended.</returns>
    /// <exception cref="InvalidDataException">An event or the stream is larger than its limit.</exception>
    public async ValueTask<byte[]?> ReadEventAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            while (_position < _end)
            {
                if (ReadLine() && Dispatch() is { } data) { return data; }
            }

            var read = await _stream.ReadAsync(_chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) { return null; }
            _total += read;
            if (_total > _maxStreamSize)
            {
                throw new InvalidDataException($"The event stream is larger than HttpTransport.MaxStreamSize ({_maxStreamSize} bytes).");
            }
            _onData?.Invoke();
            _position = 0;
            _end = read;
            if (_byteOrderMarkRead >= 0) { SkipByteOrderMark(); }
        }
    }

    // A read may return fewer bytes than the mark has, so the mark is matched a byte at a time across reads.
    private void SkipByteOrderMark()
    {
        ReadOnlySpan<byte> mark = [0xEF, 0xBB, 0xBF];
        while (_position < _end && _byteOrderMarkRead < mark.Length)
        {
            if (_chunk[_position] != mark[_byteOrderMarkRead])
            {
                // Not a byte order mark: the bytes matched so far start the first line.
                _line.Write(mark[.._byteOrderMarkRead]);
                _byteOrderMarkRead = -1;
                return;
            }
            _byteOrderMarkRead++;
            _position++;
        }

        if (_byteOrderMarkRead == mark.Length) { _byteOrderMarkRead = -1; }
    }

    // Moves the bytes of the current line out of the chunk. Returns true once the line is complete.
    private bool ReadLine()
    {
        var span = _chunk.AsSpan(_position, _end - _position);
        if (_skipLineFeed)
        {
            _skipLineFeed = false;
            if (span[0] == (byte)'\n')
            {
                _position++;
                return false;
            }
        }

        var index = span.IndexOfAny((byte)'\r', (byte)'\n');
        var content = index < 0 ? span : span[..index];
        // The line is refused before its end arrives, so that a server cannot make the reader hold more than the limit.
        if (_line.WrittenCount + content.Length > _maxEventSize + s_dataFieldLength) { throw EventTooLarge(); }
        _line.Write(content);
        if (index < 0)
        {
            _position = _end;
            return false;
        }

        _skipLineFeed = span[index] == (byte)'\r';
        _position += index + 1;
        return true;
    }

    // Handles a complete line. Returns the data of an event that the line ends, or null.
    private byte[]? Dispatch()
    {
        var line = _line.WrittenSpan;
        try
        {
            if (line.IsEmpty)
            {
                if (_data.WrittenCount == 0) { return null; }
                // Every data line was followed by a line feed; the last one is not part of the data.
                var data = _data.WrittenSpan[..^1].ToArray();
                _data.ResetWrittenCount();
                return data;
            }

            if (line[0] == (byte)':') { return null; }

            var colon = line.IndexOf((byte)':');
            var name = colon < 0 ? line : line[..colon];
            if (!name.SequenceEqual("data"u8)) { return null; }

            var value = colon < 0 ? [] : line[(colon + 1)..];
            if (!value.IsEmpty && value[0] == (byte)' ') { value = value[1..]; }
            if (_data.WrittenCount + value.Length > _maxEventSize) { throw EventTooLarge(); }
            _data.Write(value);
            _data.Write("\n"u8);
            return null;
        }
        finally
        {
            _line.ResetWrittenCount();
        }
    }

    private InvalidDataException EventTooLarge() =>
        new($"An event of the stream is larger than HttpTransport.MaxStreamEventSize ({_maxEventSize} bytes).");
}
