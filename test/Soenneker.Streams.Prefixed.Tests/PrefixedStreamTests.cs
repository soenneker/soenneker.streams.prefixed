using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Tests.Unit;

namespace Soenneker.Streams.Prefixed.Tests;

public sealed class PrefixedStreamTests : UnitTest
{
    [Test]
    public async Task Disposal_during_a_pending_write_keeps_the_prefix_rented(CancellationToken cancellationToken)
    {
        byte[] prefix = ArrayPool<byte>.Shared.Rent(32);
        prefix.AsSpan(0, 32).Fill(42);
        using var stream = new PrefixedStream(Stream.Null, prefix, 32);
        using var destination = new PendingWriteStream();
        Task copy = stream.CopyToAsync(destination, 32, cancellationToken);
        stream.Dispose();

        byte[] probe = ArrayPool<byte>.Shared.Rent(32);
        try
        {
            await Assert.That(copy.IsCompleted).IsFalse();
            await Assert.That(ReferenceEquals(probe, prefix)).IsFalse();
        }
        finally
        {
            destination.Release.TrySetResult();
            ArrayPool<byte>.Shared.Return(probe);
        }

        await copy;
        await Assert.That(destination.Length).IsEqualTo(32L);
        await Assert.That(destination.GetBuffer()[0]).IsEqualTo((byte)42);
    }

    [Test]
    public async Task Cancellation_during_a_prefix_write_leaves_the_inner_stream_unread()
    {
        using var stream = new PrefixedStream(new MemoryStream([7]), ArrayPool<byte>.Shared.Rent(32), 32);
        using var destination = new PendingWriteStream();
        using var cancellation = new CancellationTokenSource();
        Task copy = stream.CopyToAsync(destination, 32, cancellation.Token);
        cancellation.Cancel();
        await Assert.That(async () => await copy).Throws<OperationCanceledException>();
        await Assert.That(stream.ReadByte()).IsEqualTo(7);
    }

    [Test]
    [Arguments(false, 1)]
    [Arguments(false, 64)]
    [Arguments(true, 1)]
    [Arguments(true, 64)]
    public async Task Copy_after_partial_read_preserves_exact_bytes_and_eof(bool asynchronous, int bufferSize)
    {
        byte[] prefix = ArrayPool<byte>.Shared.Rent(32);
        for (int i = 0; i < 32; i++) prefix[i] = (byte)i;
        using var stream = new PrefixedStream(new MemoryStream([32, 33]), prefix, 32);
        using var destination = new MemoryStream();
        await Assert.That(stream.ReadByte()).IsEqualTo(0);

        if (asynchronous)
            await stream.CopyToAsync(destination, bufferSize, CancellationToken.None);
        else
            stream.CopyTo(destination, bufferSize);

        await stream.CopyToAsync(destination, bufferSize, CancellationToken.None);
        await Assert.That(destination.Length).IsEqualTo(33L);
        for (int i = 0; i < 33; i++)
            await Assert.That(destination.GetBuffer()[i]).IsEqualTo((byte)(i + 1));
        await Assert.That(stream.ReadByte()).IsEqualTo(-1);
    }

    [Test]
    public async Task Invalid_or_precanceled_copies_leave_the_prefix_unread()
    {
        byte[] prefix = ArrayPool<byte>.Shared.Rent(1);
        prefix[0] = 42;
        using var stream = new PrefixedStream(new MemoryStream([7]), prefix, 1);
        using var readOnly = new MemoryStream([0], writable: false);
        await Assert.That(() => stream.CopyTo(readOnly, 16)).Throws<NotSupportedException>();
        await Assert.That(() => stream.CopyTo(Stream.Null, 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await stream.CopyToAsync(Stream.Null, 16, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(stream.ReadByte()).IsEqualTo(42);
    }

    [Test]
    public async Task Invalid_and_canceled_reads_do_not_consume_the_prefix()
    {
        byte[] prefix = ArrayPool<byte>.Shared.Rent(1);
        prefix[0] = 42;
        using var stream = new PrefixedStream(new MemoryStream([7]), prefix, 1);
        byte[] buffer = new byte[1];
        await Assert.That(() => stream.Read(buffer, 0, 2)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await stream.ReadAsync(buffer.AsMemory(), new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(stream.ReadByte()).IsEqualTo(42);
        await Assert.That(stream.ReadByte()).IsEqualTo(7);
    }

    [Test]
    public async Task Repeated_reads_stop_at_the_end_of_the_prefix()
    {
        byte[] prefix = ArrayPool<byte>.Shared.Rent(35);
        for (int i = 0; i < 35; i++)
            prefix[i] = (byte)i;

        using var stream = new PrefixedStream(new MemoryStream([99]), prefix, 35);
        byte[] buffer = new byte[16];
        foreach (int offset in new[] { 0, 16, 32 })
        {
            int read = await stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
            if (read != Math.Min(16, 35 - offset) || buffer[0] != offset)
                throw new InvalidOperationException();
        }

        if (stream.ReadByte() != 99)
            throw new InvalidOperationException();
    }

    [Test]
    public async Task Array_reads_preserve_offsets_and_short_counts_after_the_prefix()
    {
        byte[] prefix = ArrayPool<byte>.Shared.Rent(1);
        prefix[0] = 42;
        byte[] data = new byte[35];
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)i;

        using var stream = new PrefixedStream(new MemoryStream(data), prefix, 1);
        byte[] buffer = new byte[18];
        await Assert.That(stream.ReadByte()).IsEqualTo(42);
        foreach (int offset in new[] { 0, 16, 32, 35 })
        {
            int read = await stream.ReadAsync(buffer, 1, 16, CancellationToken.None);
            await Assert.That(read).IsEqualTo(Math.Min(16, data.Length - offset));
            for (int i = 0; i < read; i++)
                await Assert.That(buffer[1 + i]).IsEqualTo(data[offset + i]);
        }
    }
}
