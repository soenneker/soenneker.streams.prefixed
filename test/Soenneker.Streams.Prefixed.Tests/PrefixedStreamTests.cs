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
}
