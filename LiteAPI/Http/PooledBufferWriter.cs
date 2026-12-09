using System.Buffers;

namespace LiteAPI.Http;

/// <summary>
/// A growable <see cref="IBufferWriter{T}"/> over <see cref="ArrayPool{T}"/>
/// arrays. The hosts keep one or two per thread and reuse them for every
/// response, so writing a body costs no allocation once warm.
/// </summary>
internal sealed class PooledBufferWriter : IBufferWriter<byte>
{
    private const int DefaultCapacity = 4096;
    // A buffer that grew past this for one large response goes back to the
    // pool instead of staying pinned to the thread.
    private const int RetainLimit = 256 * 1024;

    private byte[] _buffer;
    private int _written;

    public PooledBufferWriter(int initialCapacity = DefaultCapacity)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initialCapacity, 256));
    }

    public int WrittenCount => _written;

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

    public void Advance(int count)
    {
        if (count < 0 || _written > _buffer.Length - count)
            throw new ArgumentOutOfRangeException(nameof(count));
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsSpan(_written);
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        Ensure(data.Length);
        data.CopyTo(_buffer.AsSpan(_written));
        _written += data.Length;
    }

    public void Reset()
    {
        _written = 0;
        if (_buffer.Length > RetainLimit)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = ArrayPool<byte>.Shared.Rent(DefaultCapacity);
        }
    }

    private void Ensure(int sizeHint)
    {
        if (sizeHint < 1) sizeHint = 1;
        if (_buffer.Length - _written >= sizeHint) return;

        var newSize = Math.Max(_buffer.Length * 2, _written + sizeHint);
        var next = ArrayPool<byte>.Shared.Rent(newSize);
        _buffer.AsSpan(0, _written).CopyTo(next);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = next;
    }

    [ThreadStatic] private static PooledBufferWriter? t_first;
    [ThreadStatic] private static PooledBufferWriter? t_second;

    /// <summary>Takes this thread's cached writer (or a new one). Hand it back with <see cref="Return"/>.</summary>
    public static PooledBufferWriter Rent()
    {
        var w = t_first;
        if (w is not null) { t_first = null; return w; }
        w = t_second;
        if (w is not null) { t_second = null; return w; }
        return new PooledBufferWriter();
    }

    public static void Return(PooledBufferWriter writer)
    {
        writer.Reset();
        if (t_first is null) t_first = writer;
        else if (t_second is null) t_second = writer;
    }
}
