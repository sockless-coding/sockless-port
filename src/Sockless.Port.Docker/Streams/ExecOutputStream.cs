using System.Buffers.Binary;
using System.Text;

namespace Sockless.Port.Docker.Streams;

/// <summary>
/// The standard output of a command run without a TTY (<see cref="DockerClient.StreamExecAsync"/>),
/// read from the engine's multiplexed frames as they arrive. Standard error is kept, up to
/// <see cref="MaxStderr"/> bytes, for saying why it failed. Forward-only; disposing it releases the connection.
/// </summary>
public sealed class ExecOutputStream : Stream
{
    public const int MaxStderr = 64 * 1024;
    private const int HeaderLength = 8;

    private readonly DockerClient _client;
    private readonly Stream _inner;
    private readonly HttpResponseMessage _response;
    private readonly byte[] _header = new byte[HeaderLength];
    private readonly MemoryStream _stderr = new();
    private int _remaining;
    private bool _ended;

    internal ExecOutputStream(DockerClient client, string execId, Stream inner, HttpResponseMessage response)
    {
        _client = client;
        ExecId = execId;
        _inner = inner;
        _response = response;
    }

    public string ExecId { get; }

    /// <summary>What the command wrote to standard error so far (at most <see cref="MaxStderr"/> bytes).</summary>
    public string Stderr => Encoding.UTF8.GetString(_stderr.GetBuffer(), 0, (int)_stderr.Length);

    /// <summary>The command's exit code, once its output was read to the end; null when the engine didn't record one in time.</summary>
    /// <exception cref="InvalidOperationException">The output wasn't read to the end.</exception>
    public Task<int?> ExitCodeAsync(CancellationToken cancellationToken = default) => _ended
        ? _client.WaitForExitCodeAsync(ExecId, cancellationToken)
        : throw new InvalidOperationException("Read the command's output to the end first.");

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
            return 0;
        while (!_ended)
        {
            if (_remaining > 0)
            {
                var read = await _inner.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining)], cancellationToken);
                if (read == 0)
                    throw new EndOfStreamException("The command's output ended inside a frame.");
                _remaining -= read;
                return read;
            }

            var headerRead = await _inner.ReadAtLeastAsync(_header, HeaderLength, throwOnEndOfStream: false, cancellationToken);
            if (headerRead == 0)
            {
                _ended = true;
                break;
            }
            if (headerRead < HeaderLength)
                throw new EndOfStreamException("The stream ended inside a frame header.");
            if (_header[0] > (byte)StreamKind.System || _header[1] != 0 || _header[2] != 0 || _header[3] != 0)
                throw new InvalidDataException("Invalid frame header; the stream is probably not multiplexed.");
            var length = BinaryPrimitives.ReadUInt32BigEndian(_header.AsSpan(4));
            if (length > MultiplexedStream.MaxFrameLength)
                throw new InvalidDataException($"Frame of {length} bytes exceeds the {MultiplexedStream.MaxFrameLength}-byte limit.");

            if ((StreamKind)_header[0] == StreamKind.Stdout)
            {
                _remaining = (int)length;
                continue;
            }
            var payload = new byte[length];
            await _inner.ReadExactlyAsync(payload, cancellationToken);
            if ((StreamKind)_header[0] == StreamKind.Stderr)
                _stderr.Write(payload.AsSpan(0, (int)Math.Min(length, MaxStderr - _stderr.Length)));
        }
        return 0;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
            _response.Dispose();
            _stderr.Dispose();
        }
        base.Dispose(disposing);
    }
}
