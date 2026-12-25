using LetheWake.Contracts;
using LetheWake.Core;
using LetheWake.Core.Pipeline;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// Direct tests of the pooled buffer reference/lifetime contract. The backing ArrayPool array may only be
/// returned when the last holder releases its reference; an early Dispose of the creator's reference must keep
/// the memory intact for an explicit consumer reference.
/// </summary>
public sealed class W1C1BufferOwnershipTests
{
    private static PooledByteBuffer CreateBuffer(int rows = 2)
    {
        using var encoder = new DorisRowEncoder();
        var when = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        for (var i = 1; i <= rows; i++)
        {
            encoder.AppendRow(new RowRecord([(long)i, i * 10m, when.Date, when.DateTime]));
        }

        return encoder.DetachPooledRaw();
    }

    [Fact]
    public void AcquireReference_PinsBackingArrayUntilLastRelease()
    {
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions { Trace = trace });
        var buffer = CreateBuffer();
        var expected = buffer.Memory.ToArray();
        Assert.Equal(1, buffer.ReferenceCount);

        var reference = buffer.AcquireReference();
        Assert.Equal(2, buffer.ReferenceCount);

        buffer.Dispose(); // creator reference released early: the consumer's reference still owns the array
        Assert.Equal(1, buffer.ReferenceCount);
        Assert.Equal(expected, buffer.Memory.ToArray());

        reference.Dispose();
        Assert.Equal(0, buffer.ReferenceCount);
        Assert.Throws<ObjectDisposedException>(() => _ = buffer.Memory);

        Assert.Equal(1, trace.BuffersRented);
        Assert.Equal(1, trace.BuffersReturned);
        Assert.Equal(1, trace.ReferencesAcquired);
        Assert.Equal(2, trace.ReferencesReleased);
        Assert.Equal(0, trace.ReferencesOutstanding);
        Assert.Equal(0, trace.BuffersOutstanding);
    }

    [Fact]
    public void DoubleDispose_IsIdempotent_AndReturnsArrayOnlyOnce()
    {
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions { Trace = trace });
        var buffer = CreateBuffer();
        buffer.Dispose();
        buffer.Dispose();
        buffer.Dispose();

        Assert.Equal(0, buffer.ReferenceCount);
        Assert.Equal(1, trace.BuffersRented);
        Assert.Equal(1, trace.BuffersReturned);
        Assert.Equal(0, trace.ReferencesOutstanding);
        Assert.Single(trace.BufferEvents, e => e.Kind == TransferBufferEventKind.Returned);
    }

    [Fact]
    public void AcquireReference_AfterLastRelease_ThrowsObjectDisposedException()
    {
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions { Trace = trace });
        var buffer = CreateBuffer();
        buffer.Dispose();

        Assert.Throws<ObjectDisposedException>(() => buffer.AcquireReference());
        Assert.Equal(1, trace.BuffersReturned);
    }

    [Fact]
    public void ReferenceLease_IsIdempotent_AndDoesNotUnderflowOtherReferences()
    {
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions { Trace = trace });
        var buffer = CreateBuffer();
        var reference = buffer.AcquireReference();
        reference.Dispose();
        reference.Dispose();

        Assert.Equal(1, buffer.ReferenceCount); // creator's reference is untouched
        Assert.Equal(0, trace.BuffersReturned);
        buffer.Dispose();
        Assert.Equal(0, buffer.ReferenceCount);
        Assert.Equal(1, trace.BuffersReturned);
    }

    [Fact]
    public void ArrayPoolPressure_WhileReferenceIsHeld_DoesNotCorruptPayload()
    {
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions { Trace = trace });
        var buffer = CreateBuffer(4);
        var expected = buffer.Memory.ToArray();
        var reference = buffer.AcquireReference();
        buffer.Dispose();
        Assert.Equal(1, trace.BuffersOutstanding);

        W1C1DualWriterBarrierTests.StressPool(expected.Length);

        Assert.Equal(expected, buffer.Memory.ToArray());
        Assert.Equal(1, trace.BuffersOutstanding);
        reference.Dispose();
        Assert.Equal(0, trace.BuffersOutstanding);
        Assert.Equal(0, trace.ReferencesOutstanding);
    }

    [Fact]
    public void EmptyHandles_AreIndependentAndNotTracked()
    {
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions { Trace = trace });
        var first = PooledByteBuffer.Empty;
        Assert.Equal(0, first.Length);
        first.Dispose();
        first.Dispose();

        var second = PooledByteBuffer.Empty;
        Assert.NotSame(first, second);
        Assert.Equal(0, second.Memory.Length);

        Assert.Equal(0, trace.BuffersRented);
        Assert.Equal(0, trace.BuffersReturned);
    }

    [Fact]
    public void BufferEvents_AreTotallyOrdered()
    {
        var trace = new TransferRunDiagnostics();
        using var scope = TransferRunOptions.Use(new TransferRunOptions { Trace = trace });
        var buffer = CreateBuffer();
        var reference = buffer.AcquireReference();
        buffer.Dispose();
        reference.Dispose();

        var events = trace.BufferEvents;
        Assert.NotEmpty(events);
        Assert.True(events.Zip(events.Skip(1), (a, b) => a.Sequence < b.Sequence).All(x => x));
        Assert.Equal([TransferBufferEventKind.Rented, TransferBufferEventKind.ReferenceAcquired,
            TransferBufferEventKind.ReferenceReleased, TransferBufferEventKind.ReferenceReleased,
            TransferBufferEventKind.Returned], events.Select(e => e.Kind).ToArray());
    }
}