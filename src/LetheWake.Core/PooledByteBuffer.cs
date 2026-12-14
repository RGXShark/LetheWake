using System.Buffers;

namespace LetheWake.Core;

/// <summary>
/// Owned slice of an <see cref="ArrayPool{T}"/> rented byte buffer that returns its backing array
/// exactly once on <see cref="Dispose"/> to avoid Large Object Heap (LOH) churn on multi-megabyte batches.
/// </summary>
public sealed class PooledByteBuffer : IDisposable, LetheWake.Contracts.Plugins.V1.IEncodedBatch
{
    private byte[]? _array;
    private readonly int _length;
    private readonly bool _returnToPool;

    internal PooledByteBuffer(byte[] array, int length, bool returnToPool = true)
    {
        _array = array;
        _length = length;
        _returnToPool = returnToPool;
    }

    public static PooledByteBuffer Empty { get; } = new([], 0, returnToPool: false);

    public int Length => _length;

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

    public void Dispose()
    {
        var arr = Interlocked.Exchange(ref _array, null);
        if (arr is not null && _returnToPool)
        {
            ArrayPool<byte>.Shared.Return(arr);
        }
    }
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
