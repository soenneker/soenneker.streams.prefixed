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
