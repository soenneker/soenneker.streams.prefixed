using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Streams.Prefixed.Tests;

internal sealed class PendingWriteStream : MemoryStream
{
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Release.Task.WaitAsync(cancellationToken);
        Write(buffer.Span);
    }
}
