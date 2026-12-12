using System.Buffers;
using System.Threading.Tasks.Sources;

namespace LiteAPI.Native;

/// <summary>
/// Bytes that arrive from the listener while the app runs (<c>on_data</c>),
/// read as a <see cref="Stream"/>. The I/O thread appends; the reader takes,
/// and every byte it takes goes back to the listener as credit through
/// <c>giveCredit</c>. Never more than the listener's window is buffered.
/// </summary>
internal sealed class InboundBuffer(Action<long> giveCredit) : Stream, IValueTaskSource<bool>
{
    private readonly object _sync = new();
    private readonly Queue<(byte[] Array, int Length)> _chunks = new();
    private int _headOffset;
    private bool _ended;
    private Exception? _error;
    private bool _waiting;
    private ManualResetValueTaskSourceCore<bool> _signal = new() { RunContinuationsAsynchronously = true };

    /// <summary>From the I/O thread.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        var array = ArrayPool<byte>.Shared.Rent(data.Length);
        data.CopyTo(array);
        lock (_sync)
        {
            if (_ended)
            {
                ArrayPool<byte>.Shared.Return(array);
                return;
            }
            _chunks.Enqueue((array, data.Length));
            WakeLocked();
        }
    }

    /// <summary>The stream ended (<paramref name="error"/>: it broke off).</summary>
    public void Complete(Exception? error = null)
    {
        lock (_sync)
        {
            if (_ended) return;
            _ended = true;
            _error = error;
            WakeLocked();
        }
    }

    private void WakeLocked()
    {
        if (!_waiting) return;
        _waiting = false;
        _signal.SetResult(true);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        while (true)
        {
            var taken = TryTake(buffer.Span, out var wait);
            if (taken > 0)
            {
                // Outside the lock: giving credit takes the owner's lock, which
                // the I/O thread holds while it appends here.
                giveCredit(taken);
                return taken;
            }
            if (taken == 0) return 0;
            using (cancellationToken.Register(static s => ((InboundBuffer)s!).Complete(new OperationCanceledException()), this))
                await wait.ConfigureAwait(false);
        }
    }

    /// <summary>Bytes taken; 0 at the end of the stream; -1 with <paramref name="wait"/> to await.</summary>
    private int TryTake(Span<byte> destination, out ValueTask<bool> wait)
    {
        wait = default;
        lock (_sync)
        {
            if (TryTakeLocked(destination, out var taken)) return taken;
            if (_ended)
            {
                if (_error is not null) throw _error;
                return 0;
            }
            _signal.Reset();
            _waiting = true;
            wait = new ValueTask<bool>(this, _signal.Version);
            return -1;
        }
    }

    private bool TryTakeLocked(Span<byte> destination, out int taken)
    {
        taken = 0;
        while (taken < destination.Length && _chunks.Count > 0)
        {
            var (array, length) = _chunks.Peek();
            var n = Math.Min(length - _headOffset, destination.Length - taken);
            array.AsSpan(_headOffset, n).CopyTo(destination[taken..]);
            taken += n;
            _headOffset += n;
            if (_headOffset == length)
            {
                _chunks.Dequeue();
                _headOffset = 0;
                ArrayPool<byte>.Shared.Return(array);
            }
        }
        return taken > 0;
    }

    bool IValueTaskSource<bool>.GetResult(short token) => _signal.GetResult(token);
    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _signal.GetStatus(token);
    void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _signal.OnCompleted(continuation, state, token, flags);

    protected override void Dispose(bool disposing)
    {
        lock (_sync)
        {
            while (_chunks.Count > 0) ArrayPool<byte>.Shared.Return(_chunks.Dequeue().Array);
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Objects by the context number handed to the listener and passed back in
/// its callbacks. A slot can be reused once freed; a late callback for the
/// old owner must fail the owner's own request-id check.
/// </summary>
internal sealed class ContextSlots<T> where T : class
{
    private readonly object _lock = new();
    private readonly Stack<int> _free = new();
    private T?[] _slots = new T?[256];
    private int _next;

    public nuint Add(T item)
    {
        lock (_lock)
        {
            var i = _free.Count > 0 ? _free.Pop() : _next++;
            if (i >= _slots.Length)
            {
                var grown = new T?[_slots.Length * 2];
                Array.Copy(_slots, grown, _slots.Length);
                Volatile.Write(ref _slots, grown);
            }
            Volatile.Write(ref _slots[i], item);
            return (nuint)(i + 1);
        }
    }

    public void Remove(nuint context)
    {
        lock (_lock)
        {
            var i = (int)context - 1;
            Volatile.Write(ref _slots[i], null);
            _free.Push(i);
        }
    }

    public T? Get(nuint context)
    {
        var slots = Volatile.Read(ref _slots);
        var i = (long)context - 1;
        return (ulong)i < (ulong)slots.Length ? Volatile.Read(ref slots[i]) : null;
    }
}
