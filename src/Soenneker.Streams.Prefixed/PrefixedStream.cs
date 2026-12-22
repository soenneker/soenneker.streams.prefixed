using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;

namespace Soenneker.Streams.Prefixed;

/// <summary>
/// Stream wrapper that replays a prefetched head buffer first, then continues with the underlying stream.
/// Owns the head buffer (returns it to ArrayPool on Dispose).
/// </summary>
public sealed class PrefixedStream : Stream
{
    private readonly Stream _inner;
    private byte[]? _prefix;
    private readonly int _prefixLength;
    private int _prefixPos;

    // Reuse only completed results, retaining at most one task per reader thread.
    [ThreadStatic]
    private static Task<int>? _lastRead;

    /// <summary>
    /// Creates a stream that returns a previously read prefix before continuing with the inner stream.
    /// </summary>
    /// <param name="inner">The stream positioned immediately after the prefetched bytes.</param>
    /// <param name="prefix">A buffer rented from <c>ArrayPool&lt;byte&gt;.Shared</c> whose ownership is transferred to this stream.</param>
    /// <param name="prefixLength">The number of valid bytes at the beginning of <paramref name="prefix"/>.</param>
    public PrefixedStream(Stream inner, byte[] prefix, int prefixLength)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentOutOfRangeException.ThrowIfNegative(prefixLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(prefixLength, prefix.Length);

        _inner = inner;
        _prefix = prefix;
        _prefixLength = prefixLength;
    }

    /// <summary>
    /// Gets or sets a value indicating whether read is allowed.
    /// </summary>
    public override bool CanRead => true;
    /// <summary>
    /// Gets or sets a value indicating whether seek is allowed.
    /// </summary>
    public override bool CanSeek => false;
    /// <summary>
    /// Gets or sets a value indicating whether write is allowed.
    /// </summary>
    public override bool CanWrite => false;
    /// <summary>
    /// Gets or sets length.
    /// </summary>
    public override long Length => throw new NotSupportedException();

    /// <summary>
    /// Gets or sets position.
    /// </summary>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>
    /// Executes the read operation.
    /// </summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="offset">The offset.</param>
    /// <param name="count">The count.</param>
    /// <returns>The result of the operation.</returns>
    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);

        if (_prefix is not null)
        {
            int remaining = _prefixLength - _prefixPos;
            if (remaining > 0)
            {
                int take = Math.Min(count, remaining);
                Buffer.BlockCopy(_prefix, _prefixPos, buffer, offset, take);
                _prefixPos += take;
                return take;
            }

            ReturnPrefix();
        }

        return _inner.Read(buffer, offset, count);
    }

    public override int Read(Span<byte> buffer)
    {
        if (_prefix is not null)
        {
            int remaining = _prefixLength - _prefixPos;
            if (remaining > 0)
            {
                int take = Math.Min(buffer.Length, remaining);
                _prefix.AsSpan(_prefixPos, take).CopyTo(buffer);
                _prefixPos += take;
                return take;
            }
            ReturnPrefix();
        }
        return _inner.Read(buffer);
    }

    public override int ReadByte()
    {
        if (_prefix is not null)
        {
            if (_prefixPos < _prefixLength)
                return _prefix[_prefixPos++];
            ReturnPrefix();
        }
        return _inner.ReadByte();
    }

    /// <summary>
    /// Reads async.
    /// </summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task containing the result of the operation.</returns>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);

        try
        {
            if (_prefix is not null)
            {
                int remaining = _prefixLength - _prefixPos;
                if (remaining > 0)
                {
                    int take = Math.Min(buffer.Length, remaining);
                    _prefix.AsSpan(_prefixPos, take).CopyTo(buffer.Span);
                    _prefixPos += take;
                    return new ValueTask<int>(take);
                }

                ReturnPrefix();
            }

            return _inner.ReadAsync(buffer, cancellationToken);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<int>(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<int>(ex);
        }
    }

    /// <summary>
    /// Reads async.
    /// </summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="offset">The offset.</param>
    /// <param name="count">The count.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task containing the result of the operation.</returns>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<int>(cancellationToken);

        if (_prefix is not null && _prefixPos < _prefixLength)
        {
            int take = Math.Min(count, _prefixLength - _prefixPos);
            Buffer.BlockCopy(_prefix, _prefixPos, buffer, offset, take);
            _prefixPos += take;
            return CompletedRead(take);
        }

        ValueTask<int> pending = ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
        // Task.FromResult already caches small counts. Only reuse larger inline results.
        if (count > 8 && pending.Equals(new ValueTask<int>(count)))
            return CompletedRead(count);

        return pending.AsTask();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Task<int> CompletedRead(int read)
    {
        Task<int>? cached = _lastRead;
        if (cached is not null && cached.Result == read)
            return cached;

        return _lastRead = Task.FromResult(read);
    }

    /// <summary>Copies the remaining prefix followed by the inner stream.</summary>
    public override void CopyTo(Stream destination, int bufferSize)
    {
        int remaining = _prefix is null ? 0 : _prefixLength - _prefixPos;
        if (remaining > bufferSize)
        {
            base.CopyTo(destination, bufferSize);
            return;
        }

        ValidateCopyToArguments(destination, bufferSize);
        byte[]? prefix = Interlocked.Exchange(ref _prefix, null);
        if (prefix is not null)
        {
            try
            {
                if (remaining > 0)
                    destination.Write(prefix, _prefixPos, remaining);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(prefix);
            }
        }

        _inner.CopyTo(destination, bufferSize);
    }

    /// <summary>Asynchronously copies the remaining prefix followed by the inner stream.</summary>
    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        int remaining = _prefix is null ? 0 : _prefixLength - _prefixPos;
        if (remaining > bufferSize)
            return base.CopyToAsync(destination, bufferSize, cancellationToken);

        ValidateCopyToArguments(destination, bufferSize);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        return CopyRemainingAsync(destination, bufferSize, remaining, cancellationToken);
    }

    private async Task CopyRemainingAsync(Stream destination, int bufferSize, int remaining, CancellationToken cancellationToken)
    {
        // Detach before handing the array to user code. Disposal must not return it during a pending write.
        byte[]? prefix = Interlocked.Exchange(ref _prefix, null);
        if (prefix is not null)
        {
            try
            {
                if (remaining > 0)
                    await destination.WriteAsync(prefix.AsMemory(_prefixPos, remaining), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(prefix);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        await _inner.CopyToAsync(destination, bufferSize, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ReturnPrefix();
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Asynchronously releases resources used by the current instance.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public override async ValueTask DisposeAsync()
    {
        ReturnPrefix();
        await _inner.DisposeAsync()
                    .NoSync();
    }

    private void ReturnPrefix()
    {
        if (_prefix is not null && Interlocked.Exchange(ref _prefix, null) is { } prefix)
            ArrayPool<byte>.Shared.Return(prefix);
    }

    /// <summary>
    /// Executes the flush operation.
    /// </summary>
    public override void Flush() => throw new NotSupportedException();
    /// <summary>
    /// Executes the seek operation.
    /// </summary>
    /// <param name="offset">The offset.</param>
    /// <param name="origin">The origin.</param>
    /// <returns>The result of the operation.</returns>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    /// <summary>
    /// Sets length.
    /// </summary>
    /// <param name="value">The value.</param>
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <summary>
    /// Executes the write operation.
    /// </summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="offset">The offset.</param>
    /// <param name="count">The count.</param>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
