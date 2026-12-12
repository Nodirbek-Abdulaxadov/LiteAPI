using System.Buffers;
using System.IO.Pipelines;

namespace LiteAPI.AspNetCore;

/// <summary>The copied request body, read either as a Stream or as a PipeReader (one shared position).</summary>
internal sealed class RequestBody
{
    private byte[] _buffer = [];
    private int _position;

    public RequestBody()
    {
        Stream = new BodyStream(this);
        Reader = new BodyReader(this);
    }

    public int Length { get; private set; }
    public Stream Stream { get; }
    public PipeReader Reader { get; }

    public void Load(ReadOnlySpan<byte> body)
    {
        if (_buffer.Length < body.Length) _buffer = new byte[Math.Max(body.Length, 1024)];
        body.CopyTo(_buffer);
        Length = body.Length;
        _position = 0;
    }

    public void Clear()
    {
        Length = 0;
        _position = 0;
        if (_buffer.Length > 64 * 1024) _buffer = [];
    }

    private sealed class BodyStream(RequestBody body) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> destination)
        {
            var n = Math.Min(destination.Length, body.Length - body._position);
            body._buffer.AsSpan(body._position, n).CopyTo(destination);
            body._position += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Read(buffer.Span));
    }

    private sealed class BodyReader(RequestBody body) : PipeReader
    {
        private ReadResult Current => new(
            new ReadOnlySequence<byte>(body._buffer, body._position, body.Length - body._position),
            isCanceled: false, isCompleted: true);

        public override bool TryRead(out ReadResult result)
        {
            result = Current;
            return true;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) => new(Current);

        // Positions of an array-backed sequence are indices into that array.
        public override void AdvanceTo(SequencePosition consumed) => body._position = consumed.GetInteger();
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => AdvanceTo(consumed);
        public override void CancelPendingRead() { }
        public override void Complete(Exception? exception = null) { }
    }
}

/// <summary>
/// The response body as the app writes it (pooled array, kept between requests
/// while small). Flushes go to the request, which sends them once it streams.
/// </summary>
internal sealed class ResponseBodyWriter(RustRequest owner) : PipeWriter
{
    private byte[] _buffer = [];
    private int _written;
    private int _flushed;

    public int WrittenCount => _written;
    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    public void Reset()
    {
        _written = 0;
        _flushed = 0;
        if (_buffer.Length > 64 * 1024)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }
    }

    public override void Advance(int bytes) => _written += bytes;

    public override Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public override Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsSpan(_written);
    }

    private void Ensure(int sizeHint)
    {
        if (_buffer.Length - _written >= Math.Max(sizeHint, 1)) return;
        var next = ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, _written + Math.Max(sizeHint, 4096)));
        _buffer.AsSpan(0, _written).CopyTo(next);
        if (_buffer.Length > 0) ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = next;
    }

    public override bool CanGetUnflushedBytes => true;
    public override long UnflushedBytes => _written - _flushed;

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        _flushed = _written;
        return owner.FlushResponseAsync(cancellationToken);
    }

    public override void CancelPendingFlush() { }
    public override void Complete(Exception? exception = null) { }
}

internal sealed class ResponseBodyStream(ResponseBodyWriter writer, RustRequest owner) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => writer.Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) => writer.Write(buffer);

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        var flush = owner.FlushResponseAsync(cancellationToken);
        return flush.IsCompletedSuccessfully ? Task.CompletedTask : flush.AsTask();
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        writer.Write(buffer.AsSpan(offset, count));
        var done = owner.StreamWriteDoneAsync(cancellationToken);
        return done.IsCompletedSuccessfully ? Task.CompletedTask : done.AsTask();
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        writer.Write(buffer.Span);
        return owner.StreamWriteDoneAsync(cancellationToken);
    }
}

/// <summary>
/// Input that arrives while the app runs: a streamed request body, or the
/// client's side of an upgraded connection. The listener writes into a pipe
/// from its I/O thread (never more than its window: the pipe never pauses);
/// the app reads it, and every byte it consumes goes back to the listener
/// as credit.
/// </summary>
internal sealed class Inbound
{
    private readonly Pipe _pipe = new(new PipeOptions(
        readerScheduler: PipeScheduler.ThreadPool,
        writerScheduler: PipeScheduler.Inline,
        pauseWriterThreshold: 0,
        resumeWriterThreshold: 0,
        useSynchronizationContext: false));

    /// <summary>Inbound streams created (for tests).</summary>
    internal static long Created;

    public Inbound(RustRequest owner)
    {
        Interlocked.Increment(ref Created);
        Reader = new CreditReader(_pipe.Reader, owner);
        Stream = Reader.AsStream(leaveOpen: true);
    }

    public PipeReader Reader { get; }
    public Stream Stream { get; }

    /// <summary>From the I/O thread (under the request's lock).</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        _pipe.Writer.Write(data);
        // Never pauses (no threshold), so this completes at once.
        _ = _pipe.Writer.FlushAsync();
    }

    public void Complete(Exception? error = null) => _pipe.Writer.Complete(error);

    private sealed class CreditReader(PipeReader inner, RustRequest owner) : PipeReader
    {
        private ReadOnlySequence<byte> _last;

        public override bool TryRead(out ReadResult result)
        {
            if (!inner.TryRead(out result)) return false;
            _last = result.Buffer;
            return true;
        }

        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            var result = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            _last = result.Buffer;
            return result;
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            var taken = _last.Slice(0, consumed).Length;
            _last = default;
            inner.AdvanceTo(consumed, examined);
            owner.GiveCredit(taken);
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
    }
}

/// <summary>What <c>IHttpUpgradeFeature.UpgradeAsync</c> returns: reads the client, writes to it.</summary>
internal sealed class UpgradedStream(RustRequest owner, Inbound input) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => input.Stream.Read(buffer, offset, count);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => input.Stream.ReadAsync(buffer, offset, count, cancellationToken);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => input.Stream.ReadAsync(buffer, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count)
        => owner.WriteUpgradedAsync(buffer.AsMemory(offset, count), default).AsTask().GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => owner.WriteUpgradedAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => owner.WriteUpgradedAsync(buffer, cancellationToken);
}
