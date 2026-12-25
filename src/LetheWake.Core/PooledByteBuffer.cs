using System.Buffers;
using LetheWake.Core.Pipeline;

namespace LetheWake.Core;

/// <summary>
/// Owned slice of an <see cref="ArrayPool{T}"/> rented byte buffer that returns its backing array
/// exactly once on <see cref="Dispose"/> to avoid Large Object Heap (LOH) churn on multi-megabyte batches.
/// </summary>
/// <remarks>
/// Ownership is reference counted. The buffer starts with one reference owned by the creator; a consumer that
/// keeps the memory beyond the immediate call scope (for example an in-flight send) takes an explicit
/// reference via <see cref="AcquireReference"/> and releases it after it has definitively stopped reading.
/// The backing array is returned to the pool only when the last reference is released, so an early
/// <see cref="Dispose"/> of the creator's reference can never recycle memory that is still being read.
/// </remarks>
public sealed class PooledByteBuffer : IDisposable, LetheWake.Contracts.Plugins.V1.IEncodedBatch
{
    private byte[]? _array;
    private readonly int _length;
    private readonly bool _returnToPool;
    private readonly TransferRunDiagnostics? _trace;
    private readonly long _bufferId;
    private int _references = 1;
    private int _rootReleased;

    internal PooledByteBuffer(byte[] array, int length, bool returnToPool = true)
    {
        _array = array;
        _length = length;
        _returnToPool = returnToPool;
        if (returnToPool && length > 0 && PooledBufferScope.Current is { } trace)
        {
            _trace = trace;
            _bufferId = trace.RegisterRented(length);
        }
    }

    /// <summary>An empty buffer. Each access returns a distinct untracked handle so one disposal never poisons another caller.</summary>
    public static PooledByteBuffer Empty => new([], 0, returnToPool: false);

    public int Length => _length;

    /// <summary>Number of live ownership references (creator plus explicit <see cref="AcquireReference"/> holders).</summary>
    public int ReferenceCount => Volatile.Read(ref _references);

    public ReadOnlyMemory<byte> Memory
    {
        get
        {
            var arr = _array ?? throw new ObjectDisposedException(nameof(PooledByteBuffer));
            return new ReadOnlyMemory<byte>(arr, 0, _length);
        }
    }

    public ReadOnlySpan<byte> Span
    {
        get
        {
            var arr = _array ?? throw new ObjectDisposedException(nameof(PooledByteBuffer));
            return new ReadOnlySpan<byte>(arr, 0, _length);
        }
    }

    /// <summary>
    /// Take an additional ownership reference. The returned lease must be disposed after the consumer has
    /// stopped reading; disposing it does not return the array while other references are still held.
    /// </summary>
    public IDisposable AcquireReference()
    {
        while (true)
        {
            var current = Volatile.Read(ref _references);
            if (current <= 0) throw new ObjectDisposedException(nameof(PooledByteBuffer));
            if (Interlocked.CompareExchange(ref _references, current + 1, current) == current)
            {
                _trace?.RegisterReferenceAcquired(_bufferId, _length);
                return new ReferenceLease(this);
            }
        }
    }

    public void Dispose()
    {
        // The creator's reference is released at most once; repeated Dispose calls are harmless.
        if (Interlocked.Exchange(ref _rootReleased, 1) != 0) return;
        ReleaseReference();
    }

    private void ReleaseReference()
    {
        var remaining = Interlocked.Decrement(ref _references);
        if (remaining < 0) throw new InvalidOperationException("pooled_buffer_reference_underflow");
        _trace?.RegisterReferenceReleased(_bufferId, _length);
        if (remaining != 0) return;
        var arr = Interlocked.Exchange(ref _array, null);
        if (arr is null) return;
        _trace?.RegisterReturned(_bufferId, _length);
        if (_returnToPool) ArrayPool<byte>.Shared.Return(arr);
    }

    private sealed class ReferenceLease(PooledByteBuffer owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) owner.ReleaseReference();
        }
    }
}

/// <summary>
/// Ambient diagnostics ledger for buffers created inside a <see cref="TransferRunOptions.Use"/> scope.
/// The value flows with the async execution context so concurrent test runs stay isolated.
/// </summary>
internal static class PooledBufferScope
{
    private static readonly AsyncLocal<TransferRunDiagnostics?> s_current = new();

    public static TransferRunDiagnostics? Current => s_current.Value;

    public static void Set(TransferRunDiagnostics? diagnostics) => s_current.Value = diagnostics;
}

/// <summary>
/// Write-only stream backed by <see cref="ArrayPool{T}"/> that transfers ownership of its backing array
/// to a <see cref="PooledByteBuffer"/> with zero final <c>ToArray()</c> copy.
/// </summary>
internal sealed class PooledBufferStream : Stream
{
    private byte[]? _buffer;
    private int _position;

    public PooledBufferStream(int initialCapacity = 4096)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(256, initialCapacity));
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _position;
    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        EnsureCapacity(_position + buffer.Length);
        buffer.CopyTo(_buffer!.AsSpan(_position));
        _position += buffer.Length;
    }

    public override void WriteByte(byte value)
    {
        EnsureCapacity(_position + 1);
        _buffer![_position++] = value;
    }

    public PooledByteBuffer DetachBuffer()
    {
        var arr = Interlocked.Exchange(ref _buffer, null);
        var len = _position;
        _position = 0;

        if (arr is null || len == 0)
        {
            if (arr is not null)
            {
                ArrayPool<byte>.Shared.Return(arr);
            }

            return PooledByteBuffer.Empty;
        }

        return new PooledByteBuffer(arr, len);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            var arr = Interlocked.Exchange(ref _buffer, null);
            if (arr is not null)
            {
                ArrayPool<byte>.Shared.Return(arr);
            }
        }

        base.Dispose(disposing);
    }

    private void EnsureCapacity(int required)
    {
        var current = _buffer ?? throw new ObjectDisposedException(nameof(PooledBufferStream));
        if (required <= current.Length)
        {
            return;
        }

        var nextSize = (int)Math.Min(Array.MaxLength, Math.Max((long)current.Length * 2, required));
        if (nextSize < required)
        {
            throw new InvalidOperationException($"Buffer size {required} exceeds maximum array length.");
        }

        var resized = ArrayPool<byte>.Shared.Rent(nextSize);
        current.AsSpan(0, _position).CopyTo(resized);
        ArrayPool<byte>.Shared.Return(current);
        _buffer = resized;
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}